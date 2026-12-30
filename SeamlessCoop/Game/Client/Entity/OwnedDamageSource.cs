using System.Collections.Generic;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using HutongGames.PlayMaker.Actions;
using Modding;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client.Entity;

// Keep attribution when a native damager lives independently of its caster's transform.
internal sealed class OwnedDamageSource : MonoBehaviour {
    internal ushort? Owner;
    internal uint AdmittedSpell;
    internal bool VisitorContact;
    private bool _local;
    internal bool IsLocal => _local;
    internal static int? TickOwner { get; private set; }

    internal static void BindLocal(GameObject source) {
        if (!source.TryGetComponent<OwnedDamageSource>(out var identity)) identity = source.AddComponent<OwnedDamageSource>();
        identity._local = true;
    }

    internal static void Tick(On.DamageEffectTicker.orig_Update orig, DamageEffectTicker ticker) {
        var marker = ticker.GetComponentInParent<OwnedDamageSource>();
        var previous = TickOwner;
        TickOwner = marker ? marker._local ? -1 : marker.Owner : null;
        try { orig(ticker); } finally { TickOwner = previous; }
    }
    private void OnDisable() {
        _local = false;
        Owner = null;
        AdmittedSpell = 0;
    }

    internal static OwnedDamageSource Bind(GameObject source, ushort owner) {
        if (!source.TryGetComponent<OwnedDamageSource>(out var identity)) identity = source.AddComponent<OwnedDamageSource>();
        identity._local = false;
        identity.Owner = owner;
        return identity;
    }

    internal static void Inherit(GameObject source, GameObject caster) {
        if (!caster.TryGetComponent<OwnedDamageSource>(out var identity)) return;
        if (identity.Owner is ushort owner) Bind(source, owner);
        else if (identity._local) BindLocal(source);
    }
}

internal static class OwnedContacts {
    internal sealed class Use {
        internal uint Activation;
        internal byte Variant;
        internal bool Landed;
        internal GameObject Source;
        internal uint ContactIndex;
    }

    private static readonly Dictionary<GameObject, Use> Active = new();
    private static bool _ownerSpawn;
    private static uint _nextActivation;
    private static ILHook _burstHook;
    private static ClientUpdateManager _updates;
    internal static bool SharedCharmEffects => _updates != null;
    internal static bool TracksBossDamage => _updates?.BossTargeting == true;
    internal static bool SharedSpells => SharedCharmEffects && _updates.Room.Lease != 0;
    internal static uint NextActivation() => checked(++_nextActivation);

    // Same transient presentation channel as HeroSound. It is never stored
    // as the current pose in the server's scene-entry snapshot.
    internal static void SendFlinch() {
        if (_updates == null || _updates.Room.Visit == 0) return;
        var bits = new bool[32];
        var visit = _updates.Room.Visit;
        for (var i = 0; i < bits.Length; i++) bits[i] = (visit & (1u << i)) != 0;
        _updates.UpdatePlayerAnimation(Animation.AnimationClip.KnightFlinch, 0, bits);
    }

    internal static void EmitCharm(AreaKind kind, Vector3 origin, bool modified = false) {
        if (SharedSpells) Emit(new OwnedArea { Activation = NextActivation(), Kind = kind, Modified = modified, X = origin.x, Y = origin.y });
    }

    internal static void Emit(OwnedArea area) {
        area.Room = _updates.Room;
        _updates.AddRoomCommand(area);
        if (System.Environment.GetEnvironmentVariable("HKMP_PHASE1_TRACE") == "1") {
            var wire = new Networking.Packet.Packet();
            area.WriteData(wire);
            Logger.Info($"[T11] owner area activation={area.Activation} kind={area.Kind} pos={area.X},{area.Y} wire={System.Convert.ToBase64String(wire.ToArray())}");
        }
    }

    internal static void Register(ClientUpdateManager updates) {
        _updates = updates;
        OwnedSpellEmissions.Register();
        On.DamageEffectTicker.Update += OwnedDamageSource.Tick;
        IL.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPoolOverTime.OnUpdate += ObserveTrailSpawn;
        On.SetHP.OnEnter += OwnedCompanion.WriteHp;
        On.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPool.OnEnter += Spawn;
        On.KnightHatchling.OnEnable += Enable;
        On.KnightHatchling.OnDisable += Disable;
        On.KnightHatchling.FsmHitLanded += Landed;
        var coroutine = ReflectionHelper.GetMethodInfo(typeof(KnightHatchling), "Explode");
        _burstHook = new ILHook(MonoMod.Utils.Extensions.GetStateMachineTarget(coroutine), il => {
            var cursor = new ILCursor(il);
            // Capture the hatch local used to load this specific native prefab.
            var hatchLocal = 0;
            cursor.GotoNext(i => i.MatchLdloc(out hatchLocal),
                i => i.MatchLdfld<KnightHatchling>("dungExplosionPrefab"), i => i.MatchLdloc(hatchLocal));
            cursor.GotoNext(MoveType.After, i => i.MatchCall(typeof(ObjectPoolExtensions), "Spawn"));
            cursor.Emit(OpCodes.Dup);
            cursor.Emit(OpCodes.Ldloc, il.Body.Variables[hatchLocal]);
            cursor.EmitDelegate<System.Action<GameObject, KnightHatchling>>((burst, hatch) => {
                if (!burst || updates.Room.Lease == 0 || !Active.TryGetValue(hatch.damageEnemies.gameObject, out var use)) return;
                if (updates.BossTargeting) OwnedDamageSource.BindLocal(burst);
                var pos = burst.transform.position;
                Emit(new OwnedArea { Activation = use.Activation, X = pos.x, Y = pos.y });
            });
        });
    }

    internal static void Deregister() {
        IL.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPoolOverTime.OnUpdate -= ObserveTrailSpawn;
        On.SetHP.OnEnter -= OwnedCompanion.WriteHp;
        On.DamageEffectTicker.Update -= OwnedDamageSource.Tick;
        OwnedSpellEmissions.Deregister();
        _updates = null;
        _burstHook.Dispose();
        On.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPool.OnEnter -= Spawn;
        On.KnightHatchling.OnEnable -= Enable;
        On.KnightHatchling.OnDisable -= Disable;
        On.KnightHatchling.FsmHitLanded -= Landed;
        Active.Clear();
    }

    private static void Spawn(On.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPool.orig_OnEnter orig,
        SpawnObjectFromGlobalPool action) {
        var previous = _ownerSpawn;
        _ownerSpawn = action.Fsm.Name == "Hatchling Spawn" && HeroController.instance &&
            action.Owner.transform.IsChildOf(HeroController.instance.transform);
        try { orig(action); } finally { _ownerSpawn = previous; }
        // The Knight can spawn a companion before the first room lease.
        // Keep its native ownership for the whole pool activation. Contacts
        // still require the current target snapshot and room on dispatch.
        if (!SharedCharmEffects || !action.storeObject.Value) return;
        OwnedCompanion.Spawned(action);
        if (SharedSpells) OwnedSpellEmissions.Spawned(action);
    }

    private static void Enable(On.KnightHatchling.orig_OnEnable orig, KnightHatchling hatch) {
        orig(hatch);
        if (!_ownerSpawn || !hatch.damageEnemies) return;
        var details = ReflectionHelper.GetField<KnightHatchling, KnightHatchling.TypeDetails>(hatch, "details");
        var standard = details.dung ? hatch.dungDetails : hatch.normalDetails;
        var fury = details.damage == standard.damage + 5;
        if (!fury && details.damage != standard.damage) return;
        var use = new Use { Activation = NextActivation(), Variant = (byte)((details.dung ? 1 : 0) | (fury ? 2 : 0)) };
        Active[hatch.damageEnemies.gameObject] = use;
        Logger.Debug($"[T11] native activation={use.Activation} object={hatch.GetInstanceID()} variant={use.Variant}");
    }

    private static void Disable(On.KnightHatchling.orig_OnDisable orig, KnightHatchling hatch) {
        if (hatch.damageEnemies) Active.Remove(hatch.damageEnemies.gameObject);
        orig(hatch);
    }

    private static void Landed(On.KnightHatchling.orig_FsmHitLanded orig, KnightHatchling hatch) {
        if (hatch.damageEnemies && Active.TryGetValue(hatch.damageEnemies.gameObject, out var use)) use.Landed = true;
        orig(hatch);
    }

    internal static Use Pending(GameObject source) =>
        source && Active.TryGetValue(source, out var use) && !use.Landed ? use : OwnedSpellEmissions.Body(source);

    private static KnightHatchling NativePrefab() {
        var charm = HeroController.instance.transform.Find("Charm Effects");
        var spawner = FSMUtility.LocateFSM(charm.gameObject, "Hatchling Spawn");
        return spawner.GetFirstAction<SpawnObjectFromGlobalPool>("Hatch").gameObject.Value.GetComponent<KnightHatchling>();
    }

    private static void ObserveTrailSpawn(ILContext il) {
        var cursor = new ILCursor(il);
        cursor.GotoNext(MoveType.After, i => i.MatchCall(typeof(ObjectPoolExtensions), "Spawn"));
        cursor.Emit(OpCodes.Dup);
        cursor.Emit(OpCodes.Ldarg_0);
        cursor.EmitDelegate<System.Action<GameObject, SpawnObjectFromGlobalPoolOverTime>>((cloud, action) => {
            if (SharedSpells && action.State.Name == "Equipped" &&
                action.Owner.transform == HeroController.instance.transform.Find("Charm Effects/Dung")) {
                if (_updates.BossTargeting) OwnedDamageSource.BindLocal(cloud);
                EmitCharm(AreaKind.DungTrail, cloud.transform.position);
            }
        });
    }

    internal static void Apply(OwnedArea area) {
        if (area.Kind != AreaKind.HatchBurst) {
            OwnedSpellEmissions.Apply(area);
            return;
        }
        var burst = NativePrefab().dungExplosionPrefab.Spawn(new Vector3(area.X, area.Y));
        OwnedDamageSource.Bind(burst, area.Owner);
        Logger.Debug($"[T11] applied area owner={area.Owner} activation={area.Activation} receipt={area.Receipt} object={burst.GetInstanceID()}");
    }

    internal static void Apply(HealthManager target, OwnedContact contact) {
        if (contact.VisitorHit) {
            var code = contact.Variant - OwnedContact.Visitor;
            var visitor = new GameObject("Visitor contact");
            visitor.transform.position = target.transform.position;
            OwnedDamageSource.Bind(visitor, contact.Owner).VisitorContact = true;
            try {
                target.Hit(new HitInstance {
                    Source = visitor, DamageDealt = contact.VisitorDamage,
                    AttackType = (code / OwnedContact.Grades) switch {
                        0 => AttackTypes.Nail, 1 => AttackTypes.Spell, _ => AttackTypes.Generic
                    },
                    Direction = contact.Direction, Multiplier = 1f, MagnitudeMultiplier = 1f
                });
            } finally { Object.Destroy(visitor); }
            return;
        }
        if (contact.Variant is OwnedContact.Pellet or OwnedContact.ShamanPellet) {
            // Native SpellFluke.DoDamage already resolved the collider or its ancestor on the
            // caster. Recheck the receiving enemy's native protection at settlement.
            if (target.isDead || target.IsInvincible && !target.CompareTag("Spell Vulnerable")) return;
            target.SubtractHealth(contact.Variant == OwnedContact.ShamanPellet ? 5 : 4);
            if (target.hp <= 0) target.Die(0f, AttackTypes.Generic, false);
            if (target.TryGetComponent<SpriteFlash>(out var flash)) flash.FlashShadowRecharge();
            FSMUtility.SendEventToGameObject(target.gameObject, "TOOK DAMAGE", false);
            return;
        }
        if (contact.Variant >= OwnedContact.Spirit) {
            var damager = OwnedSpellEmissions.NativeSpellDamager(contact.Variant);
            ApplyFsmHit(target, contact, damager, OwnedSpellEmissions.NativeSpellDamage(damager, contact.Variant));
            return;
        }
        if (contact.Variant >= OwnedContact.Weaver) {
            OwnedCompanion.Settle(target, contact);
            return;
        }
        if (contact.Variant >= 4) {
            var damager = OwnedSpellEmissions.FlukePrefab(contact.Variant == 5).transform.Find("Damager").gameObject;
            ApplyFsmHit(target, contact, damager);
            return;
        }
        var prefab = NativePrefab();
        var native = prefab.damageEnemies;
        var details = (contact.Variant & 1) != 0 ? prefab.dungDetails : prefab.normalDetails;
        var source = new GameObject(native.name);
        OwnedDamageSource.Bind(source, contact.Owner);
        source.transform.position = target.transform.position;
        try {
            target.Hit(new HitInstance {
                Source = source, AttackType = native.attackType, SpecialType = native.specialType,
                DamageDealt = details.damage + ((contact.Variant & 2) != 0 ? 5 : 0),
                Direction = contact.Direction, IgnoreInvulnerable = native.ignoreInvuln,
                MagnitudeMultiplier = native.magnitudeMult, MoveDirection = native.moveDirection, Multiplier = 1f
            });
        } finally { Object.Destroy(source); }
    }

    private static void ApplyFsmHit(HealthManager target, OwnedContact contact, GameObject damager, int? damage = null) {
        var fsm = FSMUtility.LocateFSM(damager, "damages_enemy");
        EntityInitializer.CheckPreProcessFsm(fsm);
        var nativeHit = fsm.GetFirstAction<TakeDamage>("Send Event");
        var body = new GameObject(damager.name);
        var source = OwnedDamageSource.Bind(body, contact.Owner);
        if (contact.Variant >= OwnedContact.Spirit) source.AdmittedSpell = contact.Activation;
        try {
            target.Hit(new HitInstance {
                Source = body, Direction = contact.Direction, AttackType = (AttackTypes)nativeHit.AttackType.Value,
                DamageDealt = damage ?? nativeHit.DamageDealt.Value, SpecialType = (SpecialTypes)nativeHit.SpecialType.Value,
                IgnoreInvulnerable = nativeHit.IgnoreInvulnerable.Value,
                MagnitudeMultiplier = nativeHit.MagnitudeMultiplier.Value, MoveDirection = nativeHit.MoveDirection.Value,
                MoveAngle = nativeHit.MoveAngle.Value, Multiplier = nativeHit.Multiplier.IsNone ? 1f : nativeHit.Multiplier.Value
            });
        } finally { Object.Destroy(body); }
    }
}
