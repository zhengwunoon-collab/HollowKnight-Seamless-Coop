using System;
using System.Reflection;
using GlobalEnums;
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

    private bool AllowPress() {
        if (_lastSwitchFrame == Time.frameCount || !SafeToSwitch(false)) return false;
        _lastSwitchFrame = Time.frameCount;
        return true;
    }

    internal bool SafeToSwitch(bool menu) {
        var gm = global::GameManager.instance;
        var knight = HeroController.UnsafeInstance;
        var pd = PlayerData.instance;
        var combat = KnightCombat.Instance;
        if (!CanSwitch || _readFailed || !gm || !knight || pd == null || pd.atBench || pd.disablePause ||
            gm.isPaused != menu || gm.gameState is not (GameState.PLAYING or GameState.PAUSED) ||
            !gm.HasFinishedEnteringScene || gm.IsInSceneTransition || InGameCutsceneInfo.IsInCutscene ||
            knight.cState.dead || knight.cState.transitioning || knight.cState.hazardDeath || knight.cState.hazardRespawning ||
            pd.health <= 0 || !_entities.IsSceneHostDetermined || _entities.LocalVisit == 0 ||
            _entities.Boss.Watching != null || _entities.Boss.ShowingSpectatorControls ||
            _entities.Boss.LocalParticipation ||
            _entities.Arena is { Fighting: true } arena && arena.Participates(null) ||
            combat.Playing || combat.Eliminated || combat.Countdown > 0) return false;

        // KnightPresence deliberately disables the inactive Knight. Inspect the
        // actual controller, not his frozen animation, ground or attack state.
        if (IsHornet) {
            if (!Body || Vitals(pd).Health <= 0 || !VisitorResting(_actor(), menu)) return false;
        } else {
            var state = knight.cState;
            if (!KnightContacts.CanChallenge() || !KnightContacts.CanMove(knight, menu) ||
                KnightContacts.Invulnerable() || state.attacking || state.nailCharging ||
                state.focusing || state.spellQuake || state.casting || state.castRecoiling) return false;
        }
        var root = _root();
        if (!root) return false;
        var box = root.GetComponent<BoxCollider2D>();
        return box && box.enabled && !KnightCombat.Harmful(box.bounds.center, box.bounds.size);
    }

    private static readonly string[] BlockedActions = {
        "dead", "hazardDeath", "hazardRespawning", "transitioning", "attacking", "nailCharging",
        "recoiling", "recoilFrozen", "invulnerable", "casting", "castRecoiling", "focusing",
        "isBinding", "isToolThrowing", "parrying", "parryAttack", "dashing", "backDashing",
        "isHarpoonDashing", "superDashing", "shadowDashing"
    };

    // Reflection only on an explicit press, against the optional v0.8.0 actor.
    internal static bool VisitorResting(object actor, bool menu) {
        var type = actor.GetType();
        if (type.GetField("controlReqlinquished")?.GetValue(actor) is not false ||
            !menu && type.GetField("acceptingInput")?.GetValue(actor) is not true ||
            type.GetField("cState")?.GetValue(actor) is not { } state) return false;
        var fields = state.GetType();
        if (fields.GetField("onGround")?.GetValue(state) is not true) return false;
        foreach (var name in BlockedActions)
            if (fields.GetField(name)?.GetValue(state) is not false) return false;
        return true;
    }
}
