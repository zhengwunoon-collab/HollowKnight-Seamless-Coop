using System;
using System.Reflection;
using InControl;
using Hkmp.Networking.Packet.Data;
using Hkmp.Game.Client.Entity;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using UnityEngine;

namespace Hkmp.Game.Client;

internal sealed partial class PlayableHero {
    private EntityManager _entities;
    private ILHook _switchHook;
    private int _lastSwitchFrame = -1;

    // The upstream F5/controller binding and our menu both call PressSwitchBind.
    // Guard this one entry, never SetActive (also used for load, revival and cleanup).
    private void BindSwitch(MethodInfo press, EntityManager entities) {
        _entities = entities;
        try {
            _switchHook = new ILHook(press, il => {
                var cursor = new ILCursor(il);
                var start = cursor.Next;
                cursor.EmitDelegate<Func<bool>>(AllowPress);
                cursor.Emit(OpCodes.Brtrue, start);
                cursor.Emit(OpCodes.Ret);
            });
            _switch = (Action)press.CreateDelegate(typeof(Action));
        } catch (Exception error) when (error is not OutOfMemoryException) {
            Logging.Logger.Warn("Character switch guard unavailable: " + error.GetType().Name);
        }
    }

    private ILHook _inputHook, _hurtHook;

    // HiH normally detects a menu by a skipped update at timeScale 0. In a
    // live session time keeps running. Mask only the values copied into the
    // visitor, not HK's menu buttons or the actor's physics. Mark the skipped
    // input frame so HiH's own heldOverMenu protects the first resumed press.
    private void BindControls(Assembly module) {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var update = module.GetType("HornetInHallownest.Modules.InputModule")?.GetMethod("HornetActiveUpdate", flags);
        var hit = module.GetType("HornetInHallownest.Modules.ContactDamageModule")?.GetMethod("OnCheckForDamage", flags);
        try {
            if (update != null) _inputHook = new ILHook(update, il => {
                var c = new ILCursor(il);
                c.GotoNext(i => i.OpCode == OpCodes.Stfld && i.Operand is Mono.Cecil.FieldReference f &&
                                f.Name == "lastUpdateFrame");
                c.EmitDelegate<Func<int,int>>(frame => MenuInput ? -1 : frame);
                c.Index = 0;
                while (c.TryGotoNext(MoveType.After, i => i.MatchCallOrCallvirt<OneAxisInputControl>("get_IsPressed")))
                    c.EmitDelegate<Func<bool,bool>>(pressed => pressed && !MenuInput);
            });
            if (hit != null) _hurtHook = new ILHook(hit, il => {
                var c = new ILCursor(il);
                c.GotoNext(i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "TakeDamage" &&
                                m.DeclaringType.Name == "SilksongCompat");
                var health = new Mono.Cecil.Cil.VariableDefinition(il.Import(typeof(int)));
                il.Body.Variables.Add(health);
                c.EmitDelegate<Func<int>>(VisitorHealth);
                c.Emit(OpCodes.Stloc, health);
                c.Index++;
                c.Emit(OpCodes.Ldloc, health);
                c.EmitDelegate<Action<int>>(before => {
                    if (VisitorHealth() < before) KnightCombat.Instance.Damaged();
                });
            });
        } catch (Exception e) when (e is not OutOfMemoryException) {
            Logging.Logger.Warn("Visitor input or damage hook unavailable: " + e.GetType().Name);
        }
    }

    private static int VisitorHealth() {
        var hp = Vitals(PlayerData.instance);
        return hp.Health + hp.Blue;
    }

    private static bool MenuInput => global::GameManager.instance && global::GameManager.instance.isPaused;

    private bool _standing;
    private bool AllowPress() {
        if (_standing || _lastSwitchFrame == Time.frameCount) return false;
        var block = SwitchCheck(false);
        if ((block == MoveBlock.None && PlayerData.instance.atBench) || block == MoveBlock.Action) {
            _standing = true;
            global::GameManager.instance.StartCoroutine(ResumeSwitch(_entities.LocalVisit, IsHornet));
            return false;
        }
        if (block != MoveBlock.None) {
            KnightCombat.Instance.Explain(block, true);
            return false;
        }
        if (!IsHornet) ProtectMovement();
        _lastSwitchFrame = Time.frameCount;
        return true;
    }

    private System.Collections.IEnumerator ResumeSwitch(uint visit, bool before) {
        var gm = global::GameManager.instance;
        var seat = PlayerData.instance.atBench;
        var end = Time.unscaledTime + (seat ? 1.6f : .45f);
        try {
            if (seat && !_entities.Seat.Stand()) {
                KnightCombat.Instance.Explain(MoveBlock.Control, true);
                yield break;
            }
            do {
                yield return null;
                if (Current != this || _entities.LocalVisit != visit || IsHornet != before || !gm ||
                    gm.IsInSceneTransition || gm.isPaused) yield break;
                var why = SwitchCheck(false);
                if (why == MoveBlock.None && !PlayerData.instance.atBench) {
                    _standing = false;
                    Switch();
                    yield break;
                }
                if (why is not (MoveBlock.Action or MoveBlock.Control) && !PlayerData.instance.atBench) {
                    KnightCombat.Instance.Explain(why, true);
                    yield break;
                }
            } while (Time.unscaledTime < end);
            KnightCombat.Instance.Explain(MoveBlock.Action, true);
        } finally { _standing = false; }
    }

    internal static void TravelRespawn(Vector3 ground) {
        if (Body) {
            // HiH DeathModule mirrors this call to the dormant Knight too.
            var actor = Current._actor();
            var respawn = actor.GetType().GetMethod("SetHazardRespawn", new[] { typeof(Vector3), typeof(bool) });
            if (respawn != null) {
                respawn.Invoke(actor, new object[] { ground, actor.transform.localScale.x < 0 });
                return;
            }
        }
        HeroController.instance.SetHazardRespawn(ground, HeroController.instance.cState.facingRight);
    }

    private PlayerAction _toolsWithoutL;

    // HiH 0.8.0 InputModule.SourceAction resolves the actual HK-side bindings,
    // including custom movement overrides. OpenInventoryTools defaults to L
    // independently of the ordinary inventory. Keep the movement binding.
    private void ProtectMovement() {
        if (_mod == null) return;
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try {
            var type = _mod.GetType();
            var host = type.GetProperty("Modules", instance)?.GetValue(_mod);
            if (host?.GetType().GetField("modules", instance)?.GetValue(host) is not System.Collections.IEnumerable modules)
                return;
            var actions = type.Assembly.GetType("HornetInHallownest.Bootstrap.SilksongBootstrap")?
                .GetProperty("InputActions", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            if (actions == null) return;
            foreach (var input in modules) {
                if (input?.GetType().FullName != "HornetInHallownest.Modules.InputModule") continue;
                var resolve = input.GetType().GetMethod("SourceAction", instance);
                PlayerAction ActionFor(string name) => actions.GetType().GetField(name, instance)?.GetValue(actions) is { } action
                    ? resolve?.Invoke(input, new[] { action }) as PlayerAction : null;
                var tools = ActionFor("OpenInventoryTools");
                var key = new KeyBindingSource(Key.L);
                if (tools == null || !tools.HasBinding(key)) return;
                foreach (var axis in new[] { "Left", "Right", "Up", "Down" }) {
                    if (ActionFor(axis)?.HasBinding(key) != true) continue;
                    tools.RemoveBinding(key);
                    _toolsWithoutL = tools;
                    return;
                }
                return;
            }
        } catch (Exception e) when (e is not OutOfMemoryException) {
            Logging.Logger.Warn("Optional tool shortcut unavailable: " + e.GetType().Name);
        }
    }

    internal MoveBlock SwitchCheck(bool menu) {
        if (!CanSwitch || _readFailed || _inputHook == null || _hurtHook == null) return MoveBlock.Loading;
        return KnightCombat.Instance.ActorCheck(menu, true, false, out _);
    }

    // A disabled Knight can retain animation, input and movement flags for
    // the entire visit. Read only the active upstream controller on request.
    internal MoveBlock VisitorCheck(bool menu, bool switching, bool target, bool seated) {
        var actor = _actor();
        if (!actor || !Body || !actor.gameObject.activeInHierarchy || _playerData?.Invoke() == null)
            return MoveBlock.Loading;
        if (seated && !BenchControl(HeroController.instance)) return MoveBlock.Control;
        return VisitorState(actor, menu, switching, target, seated);
    }

    internal static MoveBlock VisitorState(object actor, bool menu, bool switching, bool target, bool seated) {
        var type = actor.GetType();
        if (type.GetField("cState")?.GetValue(actor) is not { } state) return MoveBlock.Control;
        var fields = state.GetType();
        bool Is(string field) => fields.GetField(field)?.GetValue(state) is true;
        if (Is("dead") || Is("hazardDeath") || Is("hazardRespawning") || Is("transitioning")) return MoveBlock.Control;
        if (seated) return MoveBlock.None;
        if (Is("recoiling") || Is("recoilFrozen") || Is("isBinding") || Is("isToolThrowing") ||
            Is("casting") || Is("focusing") || Is("castRecoiling") || Is("isHarpoonDashing") ||
            Is("superDashing") || Is("parrying") || Is("parryAttack")) return MoveBlock.Action;
        if (type.GetField("controlReqlinquished")?.GetValue(actor) is not false ||
            !menu && type.GetField("acceptingInput")?.GetValue(actor) is not true) return MoveBlock.Control;
        if (target) return MoveBlock.None;
        if (Is("attacking") || Is("nailCharging") || Is("dashing") || Is("backDashing") || Is("shadowDashing") ||
            switching && (!Is("onGround") || Is("invulnerable"))) return MoveBlock.Action;
        return MoveBlock.None;
    }
}
