using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Networking.Packet.Data;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using UnityEngine;
using PlayFsm = HutongGames.PlayMaker.Fsm;

namespace Hkmp.Game.Client.Entity;

/// <summary>Supplies Knight references to native actions on registered ordinary originals.</summary>
internal sealed class OrdinaryTargets {
    private sealed class Actor {
        public Entity Entity;
        public HealthManager Health;
        public Collider2D Target;
        public ClientPlayerData TargetPlayer;
        public uint TargetVisit;
        public FsmGameObject[] HeroVariables;
        public FsmGameObject Aim;
        public HashSet<FsmState> Pursuit;
        public ChaseExit Chase;
        public PlayMakerFSM[] Controls;
        public (PlayMakerFSM Control, Collider2D Area, Trigger2dEvent Entry) ParentTrigger;
        public (SendTrigger2DEventByName Enter, Collider2D Area) OneShot;
        public List<(PlayMakerFSM Detector, Collider2D Area, Trigger2dEvent Stay)> StaySensors;
        public PlayMakerFSM ManualMage;
        public PlayMakerFSM Roam;
        public Transform RoamCopy;
        public Func<Collider2D, bool> InRoam;
        public FsmBool InRange;
        public bool TracksKnight;
        public readonly Dictionary<LineOfSightDetector, HashSet<Collider2D>> Visible = new();
    }

    // One native detector can emit separate enter/exit actions to its parent.
    // Only paired Knight-presence events are edges of the occupied region.
    private sealed class Presence {
        public Actor Actor;
        public SendTrigger2DEventByName Exit;
        public readonly HashSet<Collider2D> Bodies = new();
    }

    private readonly Dictionary<PlayFsm, Presence> _presence = new();
    private readonly List<Presence> _lostContacts = new();
    private readonly List<PlayFsm> _promotedSensors = new();
    private readonly IEnumerable<ClientPlayerData> _players;
    private readonly EntityManager _manager;
    private readonly Dictionary<PlayFsm, Actor> _fsms = new();
    private readonly Dictionary<HealthManager, Actor> _actors = new();
    private readonly Dictionary<LineOfSightDetector, Actor> _sight = new();
    private readonly Dictionary<AlertRange, (Actor Actor, Collider2D[] Areas)> _ranges = new();
    private readonly Dictionary<Walker, Actor> _walkers = new();
    private readonly Dictionary<Collider2D, ClientPlayerData> _knights = new();
    private readonly Dictionary<Entity, (EnemyWakeRegion Region, Collider2D Zone, HealthManager Health)> _wakeRegions = new();
    private int _frame = -1;
    private float _lastStayStep;
    private Entity _promoting;
    private Actor _testing;
    private Actor _rangeDecision;
    private Collider2D _candidate;
    private ILHook _rangeHook;

    internal OrdinaryTargets(EntityManager manager, IEnumerable<ClientPlayerData> players) {
        _manager = manager;
        _players = players;
    }

    internal void Register() {
        On.EnemyWakeRegion.OnTriggerExit2D += OnWakeExit;
        On.HutongGames.PlayMaker.Actions.SendTrigger2DEventByName.DoTriggerEnter2D += OnPresenceEnter;
        On.HutongGames.PlayMaker.Actions.SendTrigger2DEventByName.DoTriggerExit2D += OnPresenceExit;
        On.HutongGames.PlayMaker.Actions.SendTrigger2DEventByName.OnExit += OnPresenceDisabled;
        IL.StalactiteControl.HandleTriggerEnter += PatchHazardEntry;
        On.HutongGames.PlayMaker.FsmState.OnEnter += OnDecision;
        On.HutongGames.PlayMaker.FsmState.OnFixedUpdate += OnArenaPhysics;
        On.HutongGames.PlayMaker.Actions.DistanceFly.DoBuzz += Steer;
        On.HutongGames.PlayMaker.Actions.DistanceFlyV2.DoBuzz += Steer;
        On.HutongGames.PlayMaker.Actions.DistanceFlySmooth.DoChase += Steer;
        On.HutongGames.PlayMaker.Actions.GetAngleToTarget2D.DoGetAngle += Aim;
        On.HutongGames.PlayMaker.Actions.LookAt2dGameObjectSmooth.DoLookAt += Aim;
        On.HutongGames.PlayMaker.Actions.ChaseObject.DoBuzz += Chase;
        On.HutongGames.PlayMaker.Actions.ChaseObjectV2.DoChase += Chase;
        On.HutongGames.PlayMaker.Actions.ChaseObjectGround.DoChase += Chase;
        On.HutongGames.PlayMaker.Actions.CheckTargetDirection.DoCheckDirection += CheckDirection;
        IL.HutongGames.PlayMaker.Actions.GetPosition.DoGetPosition += PatchGlobalHeroPosition;
        On.PlayMakerFSM.InitTemplate += BindTemplate;
        IL.GetHero.OnEnter += PatchGetHero;
        IL.LineOfSightDetector.Update += PatchSight;
        IL.Walker.UpdateWalking += PatchWalker;
        IL.Walker.UpdateWaitingForConditions += PatchWalker;
        On.LineOfSightDetector.Update += EvaluateSight;
        On.HutongGames.PlayMaker.Actions.GetRandomChild.DoGetRandomChild += OnSelectChild;
        IL.HutongGames.PlayMaker.Actions.Trigger2dEvent.DoTriggerEnter2D += PatchTrigger;
        IL.HutongGames.PlayMaker.Actions.Trigger2dEvent.DoTriggerStay2D += PatchTrigger;
        IL.HutongGames.PlayMaker.Actions.Trigger2dEvent.DoTriggerExit2D += PatchTrigger;
        _rangeHook = new ILHook(typeof(AlertRange).GetProperty(nameof(AlertRange.IsHeroInRange)).GetGetMethod(), PatchRange);
    }

    internal void Deregister() {
        On.EnemyWakeRegion.OnTriggerExit2D -= OnWakeExit;
        On.HutongGames.PlayMaker.Actions.SendTrigger2DEventByName.DoTriggerEnter2D -= OnPresenceEnter;
        On.HutongGames.PlayMaker.Actions.SendTrigger2DEventByName.DoTriggerExit2D -= OnPresenceExit;
        On.HutongGames.PlayMaker.Actions.SendTrigger2DEventByName.OnExit -= OnPresenceDisabled;
        IL.StalactiteControl.HandleTriggerEnter -= PatchHazardEntry;
        On.HutongGames.PlayMaker.FsmState.OnEnter -= OnDecision;
        On.HutongGames.PlayMaker.FsmState.OnFixedUpdate -= OnArenaPhysics;
        On.HutongGames.PlayMaker.Actions.DistanceFly.DoBuzz -= Steer;
        On.HutongGames.PlayMaker.Actions.DistanceFlyV2.DoBuzz -= Steer;
        On.HutongGames.PlayMaker.Actions.DistanceFlySmooth.DoChase -= Steer;
        On.HutongGames.PlayMaker.Actions.GetAngleToTarget2D.DoGetAngle -= Aim;
        On.HutongGames.PlayMaker.Actions.LookAt2dGameObjectSmooth.DoLookAt -= Aim;
        On.HutongGames.PlayMaker.Actions.ChaseObject.DoBuzz -= Chase;
        On.HutongGames.PlayMaker.Actions.ChaseObjectV2.DoChase -= Chase;
        On.HutongGames.PlayMaker.Actions.ChaseObjectGround.DoChase -= Chase;
        On.HutongGames.PlayMaker.Actions.CheckTargetDirection.DoCheckDirection -= CheckDirection;
        IL.HutongGames.PlayMaker.Actions.GetPosition.DoGetPosition -= PatchGlobalHeroPosition;
        On.PlayMakerFSM.InitTemplate -= BindTemplate;
        IL.GetHero.OnEnter -= PatchGetHero;
        IL.LineOfSightDetector.Update -= PatchSight;
        IL.Walker.UpdateWalking -= PatchWalker;
        IL.Walker.UpdateWaitingForConditions -= PatchWalker;
        On.LineOfSightDetector.Update -= EvaluateSight;
        On.HutongGames.PlayMaker.Actions.GetRandomChild.DoGetRandomChild -= OnSelectChild;
        IL.HutongGames.PlayMaker.Actions.Trigger2dEvent.DoTriggerEnter2D -= PatchTrigger;
        IL.HutongGames.PlayMaker.Actions.Trigger2dEvent.DoTriggerStay2D -= PatchTrigger;
        IL.HutongGames.PlayMaker.Actions.Trigger2dEvent.DoTriggerExit2D -= PatchTrigger;
        _rangeHook.Dispose();
    }

    internal void Clear() {
        _fsms.Clear();
        _actors.Clear();
        _presence.Clear();
        _promotedSensors.Clear();
        _sight.Clear();
        _ranges.Clear();
        _walkers.Clear();
        _wakeRegions.Clear();
        _knights.Clear();
        _frame = -1;
    }

    internal void Unbind(Entity entity) {
        _wakeRegions.Remove(entity);
        if (!entity.Object.Host || !entity.Object.Host.TryGetComponent<HealthManager>(out var health) ||
            !_actors.TryGetValue(health, out var actor)) return;
        if (actor.RoamCopy) Entity.RetireFollower(actor.RoamCopy.gameObject);
        _actors.Remove(health);
        foreach (var pair in _presence.Where(p => p.Value.Actor == actor).ToArray()) _presence.Remove(pair.Key);
        foreach (var pair in _fsms.Where(p => p.Value == actor).ToArray()) _fsms.Remove(pair.Key);
        foreach (var pair in _sight.Where(p => p.Value == actor).ToArray()) _sight.Remove(pair.Key);
        foreach (var pair in _walkers.Where(p => p.Value == actor).ToArray()) _walkers.Remove(pair.Key);
        foreach (var pair in _ranges.Where(p => p.Value.Actor == actor).ToArray()) _ranges.Remove(pair.Key);
    }

    internal void Bind(Entity entity) {
        var host = entity.Object.Host;
        if (!host.TryGetComponent<HealthManager>(out var hp)) return;
        if (entity.OrdinaryTarget || entity.BossDecisions != null || BossRoster.Trial(host.scene.name))
            Bind(hp, entity).Entity = entity;
        var region = host.GetComponentInChildren<EnemyWakeRegion>(true);
        if (region && region.fsm && region.fsm.gameObject == host && region.enterEvent == "WAKE" &&
            region.exitEvent == "SLEEP" && region.TryGetComponent<Collider2D>(out var zone))
            _wakeRegions[entity] = (region, zone, hp);
    }

    private bool Occupied(Collider2D zone, Collider2D leaving = null) {
        RefreshKnights();
        foreach (var body in _knights.Keys)
            if (body && body != leaving && zone.IsTouching(body)) return true;
        return false;
    }

    // Native EnemyWakeRegion sends SLEEP on *each* exit, even while another
    // Knight is standing inside the same trigger. Preserve the last exit.
    private void OnWakeExit(On.EnemyWakeRegion.orig_OnTriggerExit2D orig, EnemyWakeRegion region, Collider2D other) {
        if (_manager.IsSceneHost && region.exitEvent == "SLEEP") {
            foreach (var entry in _wakeRegions.Values)
                if (entry.Region == region && entry.Zone && Occupied(entry.Zone, other)) return;
        }
        orig(region, other);
    }

    // Some regions are disabled once awake. On landing their owner decides
    // whether to sleep using a *separate* distance to the global Hero.
    internal void IncludeWakeDistance(GetDistance action) {
        if (!Array.Exists(action.State.Transitions, t => t.EventName == "SLEEP")) return;
        foreach (var entry in _wakeRegions.Values) {
            if (!entry.Region || !entry.Region.fsm || entry.Region.fsm.Fsm != action.Fsm) continue;
            RefreshKnights();
            var position = action.Fsm.GameObject.transform.position;
            foreach (var body in _knights.Keys) {
                if (body) action.storeResult.Value = Mathf.Min(action.storeResult.Value,
                    Vector3.Distance(position, body.transform.position));
            }
            return;
        }
    }

    // HKMultiplayerMOD EnemySync.RefireWakeRegions (MIT). Promotion can miss
    // the original entry. Deliver its native event without toggling physics.
    internal void RefireWakeRegions() {
        foreach (var (region, zone, health) in _wakeRegions.Values) {
            if (!region || !health || health.isDead || !region.fsm || !region.fsm.isActiveAndEnabled ||
                !zone || !zone.isActiveAndEnabled) continue;
            var state = region.fsm.Fsm.ActiveState;
            if (state == null) continue;
            foreach (var transition in state.Transitions) {
                if (transition.EventName != region.enterEvent) continue;
                if (Occupied(zone)) region.fsm.SendEvent(region.enterEvent);
                break;
            }
        }
    }

    internal void Promote(Entity entity) {
        _promoting = entity;
        try {
            Restore(entity);
            entity.MakeHost();
        } finally { _promoting = null; }
    }

    private void Restore(Entity entity) {
        if (entity.Target.Revision == 0 || !entity.Object.Host ||
            !entity.Object.Host.TryGetComponent<HealthManager>(out var hp) || !_actors.TryGetValue(hp, out var actor)) return;
        RefreshKnights();
        var binding = entity.Target;
        foreach (var pair in _knights) {
            var peer = pair.Value;
            if ((peer?.Id ?? _manager.LocalPeer) == binding.Peer &&
                (peer?.RoomVisit ?? _manager.LocalVisit) == binding.Visit && Eligible(actor, pair.Key)) {
                Select(actor, pair.Key);
                return;
            }
        }
        Select(actor, null);
    }

    private Actor Bind(HealthManager hp, Entity entity = null) {
        if (_actors.TryGetValue(hp, out var actor)) return actor;
        actor = new Actor { Health = hp };
        // The pre-instantiated corpse starts under the living actor. Its voice
        // and detached parts outlive the HealthManager and own their own FSMs.
        // Use the same native identity as ArenaRetry, including on a fresh attempt.
        var corpse = hp.TryGetComponent<EnemyDeathEffects>(out var effects)
            ? Modding.ReflectionHelper.GetField<EnemyDeathEffects, GameObject>(effects, "corpse")
            : null;
        var fsms = hp.GetComponentsInChildren<PlayMakerFSM>(true)
            .Where(f => f.GetComponentInParent<HealthManager>(true) == hp &&
                        (!corpse || !f.transform.IsChildOf(corpse.transform))).ToArray();
        actor.Controls = hp.GetComponents<PlayMakerFSM>();
        if (entity?.Type == EntityType.SoulTwister && actor.Controls.FirstOrDefault(f => f.FsmName == "Mage") is { } mage) {
            // Note the original wave on both peers, before native Wake detaches its actor.
            if (_manager.Arena?.Contains(hp) == true || BossRoster.Trial(hp.gameObject.scene.name) &&
                hp.transform.parent && hp.transform.parent.name.StartsWith("Wave", StringComparison.Ordinal))
                actor.ManualMage = mage;
            // The separate detector also unparents itself in Init.
            var detector = fsms.FirstOrDefault(f => f.FsmVariables.FindFsmString("Bool Name")?.Value == "Roam Range");
            if (detector && detector.TryGetComponent(out Collider2D zone)) {
                actor.Roam = detector;
                actor.RoamCopy = entity.Object.Client.transform.Find(detector.name);
                actor.InRoam = body => zone.isActiveAndEnabled && zone.Distance(body).isOverlapped;
                actor.InRange = mage.FsmVariables.GetFsmBool("Roam Range");
            }
        }
        // The Lords' attack selector reads global Hero. Their dash, dive and
        // throw read a separate Hero Object cached during the native init.
        actor.HeroVariables = fsms.SelectMany(f => f.FsmVariables.GameObjectVariables)
            .Where(v => v.Name == "Hero" || entity?.BossDecisions != null && v.Name is "Hero Obj" or "Hero Object").ToArray();
        if (entity is { OrdinaryTarget: true, BossDecisions: null }) {
            // Unity sends no trigger callbacks between two static colliders.
            // Keep continuous hero sensors separate from one-shot wake events.
            foreach (var detector in fsms) {
                if (!detector.TryGetComponent(out Collider2D zone) || !zone.isTrigger || zone.attachedRigidbody) continue;
                if (detector.gameObject.layer == (int)GlobalEnums.PhysLayers.HERO_DETECTOR) {
                    foreach (var state in detector.FsmStates) {
                        foreach (var action in state.Actions) {
                            if (action is Trigger2dEvent { trigger: PlayMakerUnity2d.Trigger2DType.OnTriggerStay2D } stay)
                                (actor.StaySensors ??= new()).Add((detector, zone, stay));
                        }
                    }
                }
                if (detector.FsmName != "hero_detect_region" ||
                    detector.FsmVariables.FindFsmString("Enter Event")?.Value != "HERO ENTER" ||
                    detector.FsmVariables.FindFsmString("Exit Event")?.Value != "" ||
                    detector.FsmVariables.FindFsmString("Stay Event")?.Value != "") continue;
                var enter = detector.Fsm.GetState("Detect No Stay")?.Actions.OfType<SendTrigger2DEventByName>()
                    .FirstOrDefault(a => a.Enabled && a.trigger == PlayMakerUnity2d.Trigger2DType.OnTriggerEnter2D);
                if (enter != null) actor.OneShot = (enter, zone);
            }
            BindOrdinaryAim(actor);
            BindParentTrigger(actor, hp);
        }
        // Archives reads the global Hero directly on every physics tick and
        // at each zap. Give those actions a private selector, never mutate the
        // shared PlayMaker global or move the simulation lease.
        if (entity?.Type == EntityType.Uumuu && entity.BossDecisions != null) {
            var selected = new FsmGameObject();
            foreach (var action in actor.Controls.Where(c => c.FsmName == entity.TargetFsm)
                         .SelectMany(c => c.FsmStates).SelectMany(s => s.Actions)) {
                if (action is ChaseObjectV2 chase && chase.target.Name == "Hero") chase.target = selected;
                if (action is SpawnObjectFromGlobalPool spawn && spawn.spawnPoint.Name == "Hero") spawn.spawnPoint = selected;
            }
            actor.HeroVariables = new[] { selected };
        }
        if (entity?.BossDecisions != null && (hp.gameObject.scene.name == BossRoster.Ordeal ||
            entity.Type is EntityType.HollowKnight or EntityType.Radiance or EntityType.AbsoluteRadiance or
                EntityType.PureVessel or EntityType.Grimm or EntityType.NightmareKingGrimm)) {
            // The combat FSMs reference the global Hero directly. Redirect
            // only targeting inputs. Camera, control and reward actions still
            // need the real local Knight during the scripted finisher.
            var selected = new FsmGameObject { Value = HeroController.instance.gameObject };
            foreach (var action in actor.Controls.SelectMany(c => c.FsmStates).SelectMany(s => s.Actions)) {
                switch (action) {
                    case SpawnObjectFromGlobalPool spawn when spawn.spawnPoint.Name == "Hero":
                        spawn.spawnPoint = selected;
                        break;
                    case GetXDistance distance when distance.target.Name == "Hero":
                        distance.target = selected;
                        break;
                    case FaceObject face when face.objectB.Name == "Hero":
                        face.objectB = selected;
                        break;
                    case ChaseObject buzz when buzz.target.Name == "Hero" && entity.Type == EntityType.Zoteling:
                        buzz.target = selected;
                        break;
                    case ChaseObjectGround chase when chase.target.Name == "Hero":
                        chase.target = selected;
                        break;
                    case CheckTargetDirection direction when direction.target.Name == "Hero":
                        direction.target = selected;
                        break;
                    case GetAngleToTarget2D angle when angle.target.Name == "Hero":
                        angle.target = selected;
                        break;
                }
            }
            // Grimm stores a separate Hero Obj at Init. Its position reads do
            // not use the global Hero, and determine every teleport destination.
            actor.HeroVariables = entity.Type is EntityType.Grimm or EntityType.NightmareKingGrimm
                ? actor.HeroVariables.Where(v => v.Name == "Hero Obj").Append(selected).ToArray()
                : new[] { selected };
        }
        foreach (var fsm in fsms) _fsms[fsm.Fsm] = actor;
        foreach (var range in hp.GetComponentsInChildren<AlertRange>(true)) {
            if (range.GetComponentInParent<HealthManager>(true) == hp) _ranges[range] = (actor, range.GetComponents<Collider2D>());
        }
        // HKMultiplayerMOD EnemySync.AlertZone f982e76b (MIT). The native
        // Init can unparent an attack range before the entity is registered.
        if (entity?.BossDecisions != null) {
            foreach (var fsm in actor.Controls) {
                var variable = fsm.FsmVariables.FindFsmGameObject("Alert Range");
                if (variable != null && variable.Value && variable.Value.GetComponent<AlertRange>() is { } zone)
                    _ranges[zone] = (actor, zone.GetComponents<Collider2D>());
            }
        }
        foreach (var sight in hp.GetComponentsInChildren<LineOfSightDetector>(true)) {
            if (sight.GetComponentInParent<HealthManager>(true) != hp) continue;
            _sight[sight] = actor;
            actor.Visible.Add(sight, new HashSet<Collider2D>());
        }
        if (hp.TryGetComponent(out Walker walker)) _walkers[walker] = actor;
        _actors.Add(hp, actor);
        return actor;
    }

    // Remote bodies and static sensors have no Unity enter callback. Follow
    // the actual transition rather than the spawner's name. Do not start
    // a wave, free a captive or open a gate merely for having a trigger.
    private static void BindParentTrigger(Actor actor, HealthManager hp) {
        var parent = hp.transform.parent;
        if (!parent || !parent.TryGetComponent(out Collider2D area) || !area.isTrigger ||
            !parent.TryGetComponent(out PlayMakerFSM control)) return;

        var detector = area.gameObject.layer == (int)GlobalEnums.PhysLayers.HERO_DETECTOR;
        var guard = control.FsmName == "Control" && parent.name == "Battle Scene";
        if (!detector && !guard && control.FsmName != "FSM") return;
        foreach (var state in control.FsmStates) {
            if (state.Name is not ("Idle" or "Detect")) continue;
            foreach (var entry in state.Actions.OfType<Trigger2dEvent>()) {
                if (!entry.Enabled || !string.IsNullOrEmpty(entry.collideTag.Value) ||
                    entry.trigger != PlayMakerUnity2d.Trigger2DType.OnTriggerEnter2D) continue;
                var signal = entry.sendEvent?.Name;
                var next = state.Transitions.FirstOrDefault(t => t.EventName == signal)?.ToState;
                if (next == null) continue;
                var actions = control.Fsm.GetState(next)?.Actions;
                if (actions == null) continue;
                var spawn = signal == "ENTER" && state.Name == "Detect" && !hp.gameObject.activeSelf &&
                    actions.Any(a => a is ActivateAllChildren && a.Enabled);
                var close = guard && signal == "HIT" && actions.Any(a =>
                    a is SendEventByName send && send.Enabled && send.sendEvent.Value == "BG CLOSE");
                var wake = detector && actions.Length == 1 && actions[0] is SendEventByName { Enabled: true } notify &&
                    notify.sendEvent.Value is "BATTLE START" or "WAKE" && actor.Controls.Any(f =>
                        f.FsmStates.Any(s => s.Transitions.Any(t => t.EventName == notify.sendEvent.Value)));
                if (!spawn && !close && !wake) continue;
                actor.ParentTrigger = (control, area, entry);
                return;
            }
        }
    }

    // Like the Boss selectors above, replace only actual references to
    // the global Hero. Keep local FSM variables and sleep decisions intact.
    private static void BindOrdinaryAim(Actor actor) {
        var hero = FsmVariables.GlobalVariables.FindFsmGameObject("Hero");
        if (hero == null) return;
        FsmGameObject selected = null;
        // Ground and flying chases may read the global directly, bypassing
        // GetHero. Retarget at their native decision, never mid-trajectory.
        FsmGameObject Pursue(FsmState state) {
            (actor.Pursuit ??= new()).Add(state);
            return selected ??= new FsmGameObject();
        }

        foreach (var control in actor.Controls) {
            foreach (var state in control.FsmStates) {
                foreach (var action in state.Actions) {
                    switch (action) {
                        case ChaseObjectGround ground when ReferenceEquals(ground.target, hero):
                            ground.target = Pursue(state);
                            break;
                        case ChaseObject chase when ReferenceEquals(chase.target, hero):
                            chase.target = Pursue(state);
                            break;
                        case ChaseObjectV2 chase when ReferenceEquals(chase.target, hero):
                            chase.target = Pursue(state);
                            break;
                        case DistanceFly fly when ReferenceEquals(fly.target, hero):
                            fly.target = Pursue(state);
                            break;
                        case DistanceFlyV2 fly when ReferenceEquals(fly.target, hero):
                            fly.target = Pursue(state);
                            break;
                        case CheckTargetDirection direction when ReferenceEquals(direction.target, hero) &&
                            (actor.OneShot.Enter != null || state.Name is "Turn?" or "Attack Pause" or "Attack Pause Run" or "Run"):
                            direction.target = selected ??= new FsmGameObject();
                            break;
                        case FaceObject face when ReferenceEquals(face.objectB, hero):
                            face.objectB = selected ??= new FsmGameObject();
                            break;
                        // These are consumers of the pursuit decision, not new
                        // decisions. Keep the native angle, spread and launch.
                        case GetAngleToTarget2D angle when angle.Enabled && ReferenceEquals(angle.target, hero):
                            angle.target = selected ??= new FsmGameObject();
                            break;
                        case FireAtTarget shot when shot.Enabled && ReferenceEquals(shot.target, hero):
                            shot.target = selected ??= new FsmGameObject();
                            break;
                        case GetXDistance distance when distance.Enabled && ReferenceEquals(distance.target, hero):
                            distance.target = selected ??= new FsmGameObject();
                            break;
                        case GetDistance range when ReferenceEquals(range.target, hero) &&
                            (state.Name is "Attack Choice" or "Attack Antic" or "Spit Antic" or "Chase" ||
                             state.Actions.Any(a => a is FaceObject)):
                            range.target = selected ??= new FsmGameObject();
                            break;
                        // Some attacks measure Hero -> Self in the same state
                        // that faces Self -> Hero. Preserve the authored order.
                        case GetDistance range when range.Enabled && ReferenceEquals(range.gameObject?.GameObject, hero) &&
                            state.Actions.Any(a => a is FaceObject { Enabled: true }):
                            range.gameObject.GameObject = selected ??= new FsmGameObject();
                            break;
                    }
                }
            }
        }
        if (selected == null) return;
        actor.Aim = selected;
        actor.HeroVariables = actor.HeroVariables.Append(selected).ToArray();
        actor.TracksKnight = true;
    }

    private void RefreshKnights() {
        if (_frame == Time.frameCount) return;
        _frame = Time.frameCount;
        _knights.Clear();
        var hero = HeroController.instance;
        var playable = PlayableHero.Body;
        if (hero && !hero.cState.dead && (playable ? playable : hero.gameObject).TryGetComponent(out Collider2D local) &&
            local.enabled) _knights[local] = null;
        foreach (var peer in _players) {
            var body = peer.LiveBody;
            if (body) _knights[body] = peer;
        }
    }

    private bool Eligible(Actor actor, Collider2D body) => body && _knights.TryGetValue(body, out var peer) &&
        (actor.Entity?.Type != EntityType.InfectedMyla || peer == null || _manager.CanFightMyla(peer.Id)) &&
        (BossActor(actor) || BossRoster.Trial(actor.Health.gameObject.scene.name) ? _manager.Boss.Participant(peer?.Id ?? _manager.LocalPeer, peer?.RoomVisit ?? _manager.LocalVisit) :
            _manager.Arena?.Contains(actor.Health) != true || _manager.Arena.Participates(peer));

    private static bool BossActor(Actor actor) => actor.Entity?.BossDecisions != null;

    // Equal weights. Eight world units or five freshly accepted HP each give half
    // of that input's range. Points decay with the age of the authoritative hit.
    private Collider2D BossChoice(Actor actor, string decision) {
        RefreshKnights();
        Collider2D best = null;
        var highest = -1f;
        var retained = -1f;
        foreach (var pair in _knights) {
            if (!Eligible(actor, pair.Key)) continue;
            var peer = pair.Value?.Id ?? _manager.LocalPeer;
            var visit = pair.Value?.RoomVisit ?? _manager.LocalVisit;
            var distance = Vector2.Distance(actor.Health.transform.position, pair.Key.bounds.center);
            var points = _manager.Boss.RecentPoints(peer, visit);
            var score = .5f * (8f / (8f + distance) + points / (5f + points));
            if (pair.Key == actor.Target && Current(actor)) retained = score;
            if (score > highest) {
                best = pair.Key;
                highest = score;
            }
            if (TraceBoss) UnityEngine.Debug.Log($"[M08] decision={decision} frame={Time.frameCount} peer={peer}/{visit} distance={distance:F2} points={points:F3} score={score:F3}");
        }
        return retained >= 0 && highest - retained <= .045f ? actor.Target : best;
    }

    private static readonly bool TraceBoss = System.Environment.GetEnvironmentVariable("HKMP_PHASE1_TRACE") == "1";

    // HKMultiplayerMOD c198414, EnemySync.EndRunawayChase and ChaseOf (MIT).
    // Keep only the current action tuple on the original. No static scene references.
    private sealed class ChaseExit {
        public FsmGameObject Target;
        public SetVelocity2d Velocity;
        public string ExitEvent;
        public float Since;
        public float Position;
    }

    private static void EndRunawayChase(Actor actor) {
        var chase = actor.Chase;
        var velocity = chase.Velocity;
        var fsm = velocity.Fsm.FsmComponent;
        if (actor.Health.isDead || !fsm || !fsm.isActiveAndEnabled || fsm.Fsm.ActiveState != velocity.State) {
            actor.Chase = null;
            return;
        }

        // Physics reports zero at the wall. Compare the commanded velocity
        // against the current eligible M08 target, which can be a remote Knight.
        var vx = velocity.x != null && !velocity.x.IsNone ? velocity.x.Value : velocity.vector?.Value.x ?? 0f;
        if (!actor.Target || chase.Target.Value != actor.Target.gameObject || Mathf.Abs(vx) < 1f) {
            chase.Since = 0f;
            return;
        }

        var x = actor.Health.transform.position.x;
        var dx = actor.Target.transform.position.x - x;
        var away = Mathf.Sign(vx) != Mathf.Sign(dx);
        // Accumulate displacement across render frames between physics steps.
        // Don't spend the grace period during a freeze.
        var now = Time.time;
        if (chase.Since <= 0f || !away && Mathf.Abs(x - chase.Position) >= .1f) {
            chase.Since = now;
            chase.Position = x;
            return;
        }
        if (now - chase.Since < .45f) return;

        actor.Chase = null;
        fsm.SendEvent(chase.ExitEvent);
    }

    private static ChaseExit ChaseOf(FsmState state) {
        GetDistance distance = null;
        SetVelocity2d velocity = null;
        foreach (var action in state.Actions) {
            if (action is GetDistance { everyFrame: true } get && action.Enabled) {
                distance = get;
            } else if (action is SetVelocity2d { everyFrame: true } set && action.Enabled) {
                velocity = set;
            }
        }

        ChaseExit result = null;
        if (distance != null && velocity != null && distance.target != null && distance.storeResult != null) {
            foreach (var action in state.Actions) {
                if (action is FloatCompare { everyFrame: true } compare && action.Enabled &&
                    SameFloat(compare.float1, distance.storeResult) && compare.lessThan != null &&
                    !string.IsNullOrEmpty(compare.lessThan.Name)) {
                    result = new ChaseExit { Target = distance.target, Velocity = velocity, ExitEvent = compare.lessThan.Name };
                    break;
                }
            }
        }

        return result;
    }

    private static bool SameFloat(FsmFloat a, FsmFloat b) =>
        a != null && b != null && (ReferenceEquals(a, b) || a.UseVariable && b.UseVariable && !string.IsNullOrEmpty(a.Name) && a.Name == b.Name);

    internal void RefreshBindings() {
        RefreshKnights();
        var physicsStep = Time.fixedTime != _lastStayStep;
        _lastStayStep = Time.fixedTime;
        RestorePromotedSensors();
        // A dead/disconnected avatar can disappear without a native physics exit.
        // Deliver the existing exit action only if its final eligible contact vanished.
        _lostContacts.Clear();
        foreach (var sensor in _presence.Values) {
            if (sensor.Bodies.Count == 0) continue;
            sensor.Bodies.RemoveWhere(body => !Eligible(sensor.Actor, body));
            if (sensor.Bodies.Count == 0) _lostContacts.Add(sensor);
        }
        foreach (var sensor in _lostContacts) {
            var exit = sensor.Exit;
            if (exit.Fsm.ActiveState != exit.State) continue;
            SendPresence(exit);
        }
        foreach (var actor in _actors.Values) {
            if (!actor.Health) continue;
            var (control, area, entry) = actor.ParentTrigger;
            if (control && control.isActiveAndEnabled && entry.Enabled && control.Fsm.ActiveState == entry.State &&
                area && area.isActiveAndEnabled && !actor.Health.isDead) {
                foreach (var (body, peer) in _knights) {
                    if (peer == null || !Eligible(actor, body) || !Overlaps(area, body)) continue;
                    control.Fsm.Event(entry.sendEvent);
                    break;
                }
            }
            if (!actor.Health.gameObject.activeInHierarchy) continue;
            // A continuous native action can keep reading Hero without entering GetHero again.
            if (!Current(actor) && (actor.TracksKnight || actor.HeroVariables.Any(variable => variable.Value))) Body(actor);
            if (actor.Chase != null) EndRunawayChase(actor);
            if (actor.OneShot.Enter != null) RefreshOneShot(actor);
            if (physicsStep && actor.StaySensors != null && !actor.Health.isDead) RefreshStaySensors(actor);
            if (actor.Roam) RefreshRoam(actor);
            if (actor.ManualMage && actor.Target) RewakeGuard(actor);
        }
    }

    private static bool Overlaps(Collider2D area, Collider2D body) =>
        !Physics2D.GetIgnoreLayerCollision(area.gameObject.layer, body.gameObject.layer) &&
        !Physics2D.GetIgnoreCollision(area, body) && area.Distance(body).isOverlapped;

    private void RefreshStaySensors(Actor actor) {
        foreach (var (detector, area, stay) in actor.StaySensors) {
            if (!detector || !detector.isActiveAndEnabled || !area || !area.isActiveAndEnabled ||
                area.attachedRigidbody || !stay.Enabled || detector.Fsm.ActiveState != stay.State) continue;
            foreach (var (body, peer) in _knights) {
                if (peer == null || !Eligible(actor, body) || body.attachedRigidbody || !Overlaps(area, body)) continue;
                // One occupied zone, one native callback. The FSM owns windup, damage and rearming.
                stay.DoTriggerStay2D(body);
                break;
            }
        }
    }

    private void RefreshOneShot(Actor actor) {
        var (enter, area) = actor.OneShot;
        if (!area || !area.isActiveAndEnabled || enter.Fsm.ActiveState != enter.State || actor.Health.isDead ||
            enter.Fsm.GetOwnerDefaultTarget(enter.eventTarget.gameObject) != actor.Health.gameObject) return;
        foreach (var control in actor.Controls) {
            if (!control || !control.isActiveAndEnabled || control.Fsm.ActiveState is not { } state ||
                !state.Transitions.Any(t => t.EventName == enter.sendEvent.Value)) continue;
            foreach (var (body, peer) in _knights) {
                if (peer == null || !Eligible(actor, body) || !MatchesTrigger(enter, body) || !Overlaps(area, body)) continue;
                Select(actor, body);
                SendPresence(enter, body.gameObject);
                return;
            }
        }
    }

    // As in RefireWakeRegions, only signal a listening sensor. Two static
    // triggers (the detached box and remote Knight) never receive a physics
    // enter/exit. Use the same native shape test as AlertRange instead.
    private void RefreshRoam(Actor actor) {
        if (!actor.Roam.isActiveAndEnabled || actor.Roam.ActiveStateName != "Detect" || actor.Health.isDead) return;
        // Deparent waits one frame. On a promoted body the new box would
        // otherwise inherit the current teleport position and facing.
        var zone = actor.Roam.transform;
        var copy = actor.RoamCopy;
        if (copy && !copy.parent && !zone.parent) {
            zone.SetPositionAndRotation(copy.position, copy.rotation);
            zone.localScale = copy.localScale;
            Entity.RetireFollower(copy.gameObject);
            actor.RoamCopy = null;
        }
        var occupant = actor.Target && actor.InRoam(actor.Target) ? actor.Target : Nearest(actor, actor.InRoam);
        if (occupant && occupant != actor.Target) Select(actor, occupant);
        if (actor.InRange.Value != (bool)occupant) actor.Roam.SendEvent(occupant ? "ENTER" : "EXIT");
    }

    // HKMultiplayerMOD EnemySync.NoteMageWave / RewakeColosseumMage (MIT).
    // Tele Away can return a live guard to Manual Sleep after its owner has left.
    // A detached guard has already received Wake. It can no longer hear its parent.
    private void RewakeGuard(Actor actor) {
        var mage = actor.ManualMage;
        if (actor.Health.isDead || actor.Health.transform.parent || !mage.isActiveAndEnabled ||
            mage.ActiveStateName != "Manual Sleep") return;
        if (_manager.Arena is { } arena) {
            if (!arena.Fighting || !arena.Contains(actor.Health)) return;
        } else {
            var owner = _manager.Boss.TrialController?.Object.Host;
            if (!owner || owner.LocateMyFSM("Manager")?.ActiveStateName != "Waves Start") return;
        }
        mage.SendEvent("WAKE");
    }

    private bool Current(Actor actor) => Eligible(actor, actor.Target) && _knights[actor.Target] == actor.TargetPlayer &&
        actor.TargetVisit == (actor.TargetPlayer?.RoomVisit ?? _manager.LocalVisit);

    private void Select(Actor actor, Collider2D body) {
        actor.TracksKnight = true;
        if (body && actor.Target == body && Current(actor)) return;
        actor.TargetPlayer = body ? _knights[body] : null;
        actor.Target = body;
        actor.TargetVisit = body ? actor.TargetPlayer?.RoomVisit ?? _manager.LocalVisit : 0;
        if (_manager.IsSceneHost && actor.Entity != null) {
            actor.Entity.SelectTarget(body ? actor.TargetPlayer?.Id ?? _manager.LocalPeer : (ushort)0, actor.TargetVisit);
        }
        foreach (var variable in actor.HeroVariables) variable.Value = body ? body.gameObject : null;
    }

    // Initial ties retain native discovery order. Once acquired, require a full Knight
    // collider width of separation before switching between two perceived candidates.
    private Collider2D Nearest(Actor actor, Func<Collider2D, bool> perceived, Collider2D zone = null) {
        RefreshKnights();
        var origin = (Vector2)actor.Health.transform.position;
        Collider2D best = null;
        var nearest = float.PositiveInfinity;
        var retained = float.PositiveInfinity;
        foreach (var body in _knights.Keys) {
            if (!Eligible(actor, body) || (perceived != null && !perceived(body)) ||
                (zone != null && !Overlaps(zone, body))) continue;
            var distance = Vector2.Distance(origin, body.bounds.center);
            if (body == actor.Target && Current(actor)) retained = distance;
            if (distance >= nearest) continue;
            nearest = distance;
            best = body;
        }
        return best && retained <= nearest + best.bounds.size.x ? actor.Target : best;
    }

    private Collider2D Perceived(Actor actor) => Nearest(actor, actor.Visible.Count == 0 ? null :
        body => actor.Visible.Values.Any(visible => visible.Contains(body)));

    private Collider2D Body(Actor actor) {
        if (_testing == actor) return _candidate;
        RefreshKnights();
        if (Current(actor)) return actor.Target;
        // Native actions may need a reference in Init before their detector's first
        // Update. The native alert/range/terrain checks still decide whether to attack.
        if (BossActor(actor)) {
            if (!_manager.IsSceneHost) return null;
            var available = BossChoice(actor, "acquire");
            if (available || actor.Target) Select(actor, available);
        } else Select(actor, Perceived(actor) ?? Nearest(actor, null));
        return actor.Target;
    }

    internal bool TryHero(PlayFsm fsm, out GameObject hero) {
        hero = null;
        if (!_manager.IsSceneHost || !_fsms.TryGetValue(fsm, out var actor)) return false;
        var body = Body(actor);
        if (body) hero = body.gameObject;
        return body || !BossActor(actor);
    }

    // The last living Knight may die while a shared Shade is already in Position or
    // Friendly Idle. The steering actions dereference Hero on entry and on
    // later physics ticks. Wait for a legal target without stopping the death FSM.
    private bool AwaitKnight(PlayFsm fsm, FsmGameObject target) =>
        !target.Value && _manager.IsSceneHost && _fsms.TryGetValue(fsm, out var actor) &&
        actor.TracksKnight && actor.HeroVariables.Contains(target) && !Body(actor);

    private void Steer(On.HutongGames.PlayMaker.Actions.DistanceFly.orig_DoBuzz orig, DistanceFly action) {
        if (!AwaitKnight(action.Fsm, action.target)) orig(action);
    }

    private void Steer(On.HutongGames.PlayMaker.Actions.DistanceFlyV2.orig_DoBuzz orig, DistanceFlyV2 action) {
        if (!AwaitKnight(action.Fsm, action.target)) orig(action);
    }

    // Summoned and the turret's Check/Shot Pause can run again before a Knight returns.
    private void Steer(On.HutongGames.PlayMaker.Actions.DistanceFlySmooth.orig_DoChase orig, DistanceFlySmooth action) {
        if (!AwaitKnight(action.Fsm, action.target)) orig(action);
    }

    private void Aim(On.HutongGames.PlayMaker.Actions.GetAngleToTarget2D.orig_DoGetAngle orig, GetAngleToTarget2D action) {
        if (!AwaitKnight(action.Fsm, action.target)) orig(action);
    }

    private void Aim(On.HutongGames.PlayMaker.Actions.LookAt2dGameObjectSmooth.orig_DoLookAt orig, LookAt2dGameObjectSmooth action) {
        if (action.targetObject == null || !AwaitKnight(action.Fsm, action.targetObject)) orig(action);
    }

    private void Chase(On.HutongGames.PlayMaker.Actions.ChaseObject.orig_DoBuzz orig, ChaseObject action) {
        if (!AwaitKnight(action.Fsm, action.target)) orig(action);
    }

    private void Chase(On.HutongGames.PlayMaker.Actions.ChaseObjectV2.orig_DoChase orig, ChaseObjectV2 action) {
        if (!AwaitKnight(action.Fsm, action.target)) orig(action);
    }

    // DoChase reads target.transform on entry, including the frame of
    // a promotion when the departed target is no longer in the room.
    private void Chase(On.HutongGames.PlayMaker.Actions.ChaseObjectGround.orig_DoChase orig, ChaseObjectGround action) {
        if (!AwaitKnight(action.Fsm, action.target)) orig(action);
    }

    // Hopper Jump can reach Dir on the last physics tick of a wipe.
    // The private selector has no eligible Knight in that interval.
    private void CheckDirection(On.HutongGames.PlayMaker.Actions.CheckTargetDirection.orig_DoCheckDirection orig,
        CheckTargetDirection action) {
        if (!AwaitKnight(action.Fsm, action.target)) orig(action);
    }

    private void OnArenaPhysics(On.HutongGames.PlayMaker.FsmState.orig_OnFixedUpdate orig, FsmState state) {
        // The avatar may be gone a physics step before the server's retry baseline arrives.
        // Native pursuit reads Hero.transform in FixedUpdate. Rebind a survivor, or wait for reset.
        if (_manager.IsSceneHost && _manager.Arena is { Fighting: true } arena &&
            _fsms.TryGetValue(state.Fsm, out var actor) && actor.TracksKnight && arena.Contains(actor.Health) &&
            !Body(actor)) return;
        orig(state);
    }

    // A late animation event can arrive after the last eligible Knight died or left.
    // The shot is created *before* FireAtTarget and its angle is read again by the
    // following effect. Cancel the whole emission at its native recovery boundary.
    private static string ShotRecovery(string control, string next) => (control, next) switch {
        ("spitter", "Fire Dribble") => "Distance Fly",
        ("Shoot", "Spit") => "Movestart",
        ("Mage", "Summoned") or ("Plant Turret", "Idle Anim") or ("Crystal Flyer", "Alert") => next,
        _ => null
    };

    private bool CancelEmptyShot(Actor actor, FsmState state) {
        if (!actor.TracksKnight || actor.Entity is not { OrdinaryTarget: true } || state.Transitions.Length != 1 ||
            ShotRecovery(state.Fsm.Name, state.Transitions[0].ToState) is not { } recovery ||
            state.Fsm.GetState(recovery) == null) return false;
        foreach (var action in state.Actions) {
            if (action is not FireAtTarget { Enabled: true, everyFrame: false } shot ||
                !actor.HeroVariables.Contains(shot.target)) continue;
            // The earlier sight test can share a frame with a death or disconnect.
            _frame = -1;
            var body = Body(actor);
            if (body) {
                shot.target.Value = body.gameObject;
                return false;
            }
            // Deephunter lit its tell in Antic. Keep the matching renderer reset.
            foreach (var effect in state.Actions)
                if (effect is SetMeshRenderer { Enabled: true } mesh && !mesh.active.Value) mesh.OnEnter();
            state.Fsm.SetState(recovery);
            return true;
        }
        return false;
    }

    private void OnDecision(On.HutongGames.PlayMaker.FsmState.orig_OnEnter orig, FsmState state) {
        if (!_manager.IsSceneHost || !_fsms.TryGetValue(state.Fsm, out var actor)) {
            orig(state);
            return;
        }
        if (BossActor(actor)) {
            if (state.Fsm.Name == actor.Entity.TargetFsm) actor.Chase = ChaseOf(state);
            if (actor.Entity != _promoting && state.Fsm.Name == actor.Entity.TargetFsm && actor.Entity.BossDecisions.Contains(state.Name)) {
                var choice = BossChoice(actor, state.Name);
                if (choice) {
                    Select(actor, choice);
                    if (TraceBoss) UnityEngine.Debug.Log($"[M08] native={state.Name} frame={Time.frameCount} target={actor.TargetPlayer?.Id ?? _manager.LocalPeer}/{actor.TargetVisit} x={choice.transform.position.x:F2} bossX={actor.Health.transform.position.x:F2}");
                }
            }
            orig(state);
            return;
        }
        // A sleeping guard can cache Hero before anyone is admitted.
        // WAKE can immediately enter its first targeting action, before
        // RefreshBindings runs at the end of the same arena update.
        if (actor.TracksKnight && !actor.Target && _manager.Arena is { Fighting: true } arena &&
            arena.Contains(actor.Health)) Body(actor);
        if (state.Name == "Fire" && CancelEmptyShot(actor, state)) return;
        var actions = state.Actions;
        if (actor.Aim != null) {
            // A throw can branch again after facing. CheckTargetDirection
            // requires a non-null object, even if its previous target left.
            foreach (var action in actions) {
                if (action is not CheckTargetDirection direction) continue;
                var hero = FsmVariables.GlobalVariables.FindFsmGameObject("Hero");
                if (ReferenceEquals(direction.target, hero) || ReferenceEquals(direction.target, actor.Aim))
                    direction.target = Body(actor) ? actor.Aim : hero;
            }
        }
        if (actor.Pursuit?.Contains(state) == true || actions.Any(a => a is GetHero or CheckCanSeeHero) ||
            actions.Any(a => a is DistanceFly) && actions.Any(a => a is WaitRandom)) {
            var best = Perceived(actor);
            if (best) Select(actor, best);
        }
        var previous = _rangeDecision;
        _rangeDecision = actor.Visible.Count == 0 && actions.Any(a => a is CheckAlertRange or CheckAlertRangeByName)
            ? actor : null;
        try {
            orig(state);
        } finally {
            _rangeDecision = previous;
        }
    }

    private void OnSelectChild(On.HutongGames.PlayMaker.Actions.GetRandomChild.orig_DoGetRandomChild orig, GetRandomChild action) {
        orig(action);
        if (!_manager.IsSceneHost || !_fsms.TryGetValue(action.Fsm, out var parent)) return;
        var source = action.Fsm.GetOwnerDefaultTarget(action.gameObject);
        var child = action.storeResult.Value;
        if (!source || !child || child.transform.parent != source.transform || !child.TryGetComponent(out HealthManager hp)) return;
        var inEncounter = _manager.Arena?.Contains(parent.Health) == true;
        if (!Component.HealthManagerComponent.BeginRelease(hp, inEncounter) && inEncounter) _manager.Arena.AddReleased(hp);
        var actor = Bind(hp);
        var target = Body(parent);
        Select(actor, target);
    }

    private void EvaluateSight(On.LineOfSightDetector.orig_Update orig, LineOfSightDetector detector) {
        if (!_manager.IsSceneHost || !_sight.TryGetValue(detector, out var actor)) {
            orig(detector);
            return;
        }
        RefreshKnights();
        var visible = actor.Visible[detector];
        visible.Clear();
        try {
            _testing = actor;
            foreach (var body in _knights.Keys) {
                if (!Eligible(actor, body)) continue;
                _candidate = body;
                orig(detector);
                if (detector.CanSeeHero) visible.Add(body);
            }
        } finally {
            _testing = null;
            _candidate = null;
        }
        // The native sight reader can acquire an enemy from idle. A second Knight
        // becoming visible during anticipation or firing must not redirect that attack.
        if (visible.Count != 0 && (!Current(actor) || !visible.Contains(actor.Target)) &&
            actor.Controls.Any(fsm => fsm.Fsm.ActiveState?.Actions.Any(a => a is CheckCanSeeHero) == true))
            Select(actor, Nearest(actor, visible.Contains));
        var selected = Body(actor);
        if (!selected) {
            Modding.ReflectionHelper.SetField(detector, "canSeeHero", false);
            return;
        }
        // Publish sight for the selected body, not the range result for another candidate.
        try {
            _testing = actor;
            _candidate = selected;
            orig(detector);
        } finally {
            _testing = null;
            _candidate = null;
        }
    }

    // Awake replaces a dormant template's serialized FSM. Keep the same
    // sensor and actor, including its private Hero variable for later retargets.
    private void BindTemplate(On.PlayMakerFSM.orig_InitTemplate orig, PlayMakerFSM sensor) {
        var previous = sensor.Fsm;
        orig(sensor);
        if (sensor.Fsm == previous || !_fsms.Remove(previous, out var actor)) return;
        _fsms[sensor.Fsm] = actor;
        var hero = sensor.FsmVariables.FindFsmGameObject("Hero");
        if (hero == null) return;
        var cached = previous.Variables.FindFsmGameObject("Hero");
        for (var i = 0; i < actor.HeroVariables.Length; i++) {
            if (ReferenceEquals(actor.HeroVariables[i], cached)) actor.HeroVariables[i] = hero;
        }
    }

    private void PatchGetHero(ILContext il) {
        var c = new ILCursor(il);
        c.GotoNext(MoveType.After, op => op.MatchCallOrCallvirt<UnityEngine.Component>("get_gameObject"));
        c.Emit(OpCodes.Ldarg_0);
        c.EmitDelegate<Func<GameObject, GetHero, GameObject>>((original, a) => TryHero(a.Fsm, out var target) ? target : original);
    }

    private void PatchSight(ILContext il) {
        var c = new ILCursor(il);
        c.GotoNext(MoveType.After, op => op.MatchCallOrCallvirt<HeroController>("get_instance"));
        c.GotoNext(MoveType.After, op => op.MatchCallOrCallvirt<Transform>("get_position"));
        c.GotoNext(MoveType.After, op => op.MatchCallOrCallvirt<Transform>("get_position"));
        c.Emit(OpCodes.Ldarg_0);
        c.EmitDelegate<Func<Vector3, LineOfSightDetector, Vector3>>((position, detector) =>
            _manager.IsSceneHost && _sight.TryGetValue(detector, out var actor) && Body(actor) is { } target && target
                ? target.transform.position : position);
    }

    private void PatchWalker(ILContext il) {
        var c = new ILCursor(il);
        while (c.TryGotoNext(MoveType.After, op => op.MatchLdfld<Walker>("hero"),
            op => op.MatchCallOrCallvirt<UnityEngine.Component>("get_transform"))) {
            c.Emit(OpCodes.Ldarg_0);
            c.EmitDelegate<Func<Transform, Walker, Transform>>((original, walker) => {
                if (!_manager.IsSceneHost || !_walkers.TryGetValue(walker, out var actor)) return original;
                var best = Perceived(actor);
                if (best) Select(actor, best);
                var target = Body(actor);
                return target ? target.transform : original;
            });
        }
    }

    private void PatchRange(ILContext il) {
        var c = new ILCursor(il);
        c.GotoNext(op => op.MatchRet());
        c.Emit(OpCodes.Ldarg_0);
        c.EmitDelegate<Func<bool, AlertRange, bool>>((native, range) => {
            if (!_manager.IsSceneHost || !_ranges.TryGetValue(range, out var data)) return native;
            bool Overlaps(Collider2D body) => data.Areas.Any(area => area.enabled && area.Distance(body).isOverlapped);
            if (_testing == data.Actor) return _candidate && Overlaps(_candidate);
            if (data.Actor.Visible.Count != 0) {
                var selected = Body(data.Actor);
                return selected && Overlaps(selected);
            }
            // A native range-only control (for example closing a shell) asks about
            // presence in this particular shape. It need not redirect a running attack.
            var target = Nearest(data.Actor, Overlaps);
            if (target && (!Current(data.Actor) || _rangeDecision == data.Actor)) Select(data.Actor, target);
            return target;
        });
    }

    private void OnPresenceEnter(On.HutongGames.PlayMaker.Actions.SendTrigger2DEventByName.orig_DoTriggerEnter2D orig,
        SendTrigger2DEventByName action, Collider2D body) {
        if (!_manager.IsSceneHost || action.sendEvent.Value != "HERO ENTER" ||
            !_fsms.TryGetValue(action.Fsm, out var actor)) {
            orig(action, body);
            return;
        }

        if (actor.OneShot.Enter == action) {
            RefreshKnights();
            if (Eligible(actor, body) && MatchesTrigger(action, body)) Select(actor, body);
            orig(action, body);
            return;
        }
        var sensor = PresenceFor(action, actor);
        if (sensor == null) {
            orig(action, body);
            return;
        }
        RefreshKnights();
        if (MatchesPresence(sensor, action, body) && sensor.Bodies.Add(body) && sensor.Bodies.Count == 1) orig(action, body);
    }

    private Presence PresenceFor(SendTrigger2DEventByName enter, Actor actor) {
        if (_presence.TryGetValue(enter.Fsm, out var sensor)) return sensor;
        var receiver = enter.Fsm.GetOwnerDefaultTarget(enter.eventTarget.gameObject);
        var exit = enter.State.Actions.OfType<SendTrigger2DEventByName>().FirstOrDefault(other =>
            other.Enabled && other.trigger == PlayMakerUnity2d.Trigger2DType.OnTriggerExit2D && other.sendEvent.Value == "HERO EXIT" &&
            other.collideTag.Value == enter.collideTag.Value && other.collideLayer.Value == enter.collideLayer.Value &&
            other.collideLayer.IsNone == enter.collideLayer.IsNone && other.eventTarget.target == enter.eventTarget.target &&
            other.eventTarget.fsmName.Value == enter.eventTarget.fsmName.Value &&
            other.Fsm.GetOwnerDefaultTarget(other.eventTarget.gameObject) == receiver);
        if (exit == null) return null;
        _presence.Add(enter.Fsm, sensor = new Presence { Actor = actor, Exit = exit });
        return sensor;
    }

    private bool MatchesPresence(Presence sensor, SendTrigger2DEventByName action, Collider2D body) =>
        Eligible(sensor.Actor, body) && MatchesTrigger(action, body);

    private static bool MatchesTrigger(SendTrigger2DEventByName action, Collider2D body) =>
        (action.collideLayer.IsNone || action.collideLayer.Value == body.gameObject.layer) &&
        (action.collideTag.IsNone || string.IsNullOrEmpty(action.collideTag.Value) || body.CompareTag(action.collideTag.Value));

    internal void QueuePromotedSensors() {
        foreach (var fsm in _fsms.Keys) {
            if (fsm.States.Any(state => state.Actions.Any(a => a is SendTrigger2DEventByName)))
                _promotedSensors.Add(fsm);
        }
    }

    private void RestorePromotedSensors() {
        for (var i = _promotedSensors.Count - 1; i >= 0; i--) {
            var fsm = _promotedSensors[i];
            if (!fsm.GameObject || !_fsms.TryGetValue(fsm, out var actor)) {
                _promotedSensors.RemoveAt(i);
                continue;
            }
            if (!fsm.Started || fsm.ActiveState == null) continue;
            _promotedSensors.RemoveAt(i);
            var enter = fsm.ActiveState.Actions.OfType<SendTrigger2DEventByName>().FirstOrDefault(action =>
                action.Enabled && action.trigger == PlayMakerUnity2d.Trigger2DType.OnTriggerEnter2D && action.sendEvent.Value == "HERO ENTER");
            if (enter == null || PresenceFor(enter, actor) is not { } sensor) continue;
            var receiver = fsm.GetOwnerDefaultTarget(enter.eventTarget.gameObject);
            if (receiver != actor.Health.gameObject) continue;
            // A receiver waiting for its first/native next entry has no occupied state to restore.
            // Only reconcile a restored state whose authored exit actually leads elsewhere.
            var engaged = actor.Controls.Any(control => control.Fsm.ActiveState is { } state &&
                !state.Transitions.Any(t => t.EventName == enter.sendEvent.Value) &&
                control.Fsm.GlobalTransitions.Concat(state.Transitions).Any(t =>
                    t.EventName == sensor.Exit.sendEvent.Value && t.ToState != state.Name));
            if (!engaged) continue;
            var area = fsm.GameObject.GetComponent<Collider2D>();
            if (!area || !area.isActiveAndEnabled) continue;
            foreach (var body in _knights.Keys) {
                if (MatchesPresence(sensor, enter, body) && Overlaps(area, body)) sensor.Bodies.Add(body);
            }
            if (sensor.Bodies.Count == 0) SendPresence(sensor.Exit);
        }
    }

    private static void SendPresence(SendTrigger2DEventByName action, GameObject body = null) {
        action.storeCollider.Value = body;
        action.Fsm.Event(action.eventTarget, FsmEvent.GetFsmEvent(action.sendEvent.Value));
    }

    private void PatchGlobalHeroPosition(ILContext il) {
        var c = new ILCursor(il);
        c.GotoNext(MoveType.After, op => op.MatchCallOrCallvirt<PlayFsm>(nameof(PlayFsm.GetOwnerDefaultTarget)));
        c.Emit(OpCodes.Ldarg_0);
        c.EmitDelegate<Func<GameObject, GetPosition, GameObject>>((original, action) => {
            if (!_manager.IsSceneHost || !_fsms.TryGetValue(action.Fsm, out var actor) ||
                action.gameObject.GameObject?.Name != "Hero") return original;
            // The native detector caches Hero at initialization, before any
            // Knight enters its range. Aim only the sight test at an occupant.
            // The native ray still decides visibility and cannot retarget an attack.
            if (action.State.Name == "Raycast" && actor.Entity is { OrdinaryTarget: true, BossDecisions: null } &&
                action.Fsm.GameObject.layer == (int)GlobalEnums.PhysLayers.HERO_DETECTOR &&
                action.Fsm.GameObject.TryGetComponent(out Collider2D zone) && zone.isTrigger && zone.isActiveAndEnabled) {
                RefreshKnights();
                var occupant = Current(actor) && Overlaps(zone, actor.Target) ? actor.Target : Nearest(actor, null, zone);
                return occupant ? occupant.gameObject : original;
            }
            if (!ReferenceEquals(action.gameObject.GameObject, FsmVariables.GlobalVariables.FindFsmGameObject("Hero")))
                return original;
            // Init tests the entering Knight's height to distinguish floors.
            // No combat target exists yet. A missing transform reads as Y=0.
            if (actor.Entity?.Type == EntityType.Radiance && action.State.Name == "Knight Pull") return original;
            if (actor.Entity?.Type == EntityType.AbsoluteRadiance && action.State.Name == "Ascend Cast") {
                // This reads a vertical threshold, not an attack target.
                RefreshKnights();
                Collider2D highest = null;
                foreach (var candidate in _knights.Keys) {
                    if (Eligible(actor, candidate) && (!highest || candidate.transform.position.y > highest.transform.position.y))
                        highest = candidate;
                }
                return highest ? highest.gameObject : original;
            }
            if (actor.Entity?.Type == EntityType.SoulMasterPhase2 && action.State.Name == "Init") return original;
            var body = Body(actor);
            return body ? body.gameObject : null;
        });
    }

    private void OnPresenceExit(On.HutongGames.PlayMaker.Actions.SendTrigger2DEventByName.orig_DoTriggerExit2D orig,
        SendTrigger2DEventByName action, Collider2D body) {
        if (!_presence.TryGetValue(action.Fsm, out var sensor) || sensor.Exit != action ||
            (sensor.Bodies.Remove(body) && sensor.Bodies.Count == 0)) orig(action, body);
    }

    private void OnPresenceDisabled(On.HutongGames.PlayMaker.Actions.SendTrigger2DEventByName.orig_OnExit orig,
        SendTrigger2DEventByName action) {
        if (_presence.TryGetValue(action.Fsm, out var sensor) && sensor.Exit == action) _presence.Remove(action.Fsm);
        orig(action);
    }

    private void PatchHazardEntry(ILContext il) {
        var c = new ILCursor(il);
        c.GotoNext(MoveType.After, op => op.MatchCallOrCallvirt<UnityEngine.Component>("get_tag"));
        c.Emit(OpCodes.Ldarg_1);
        c.EmitDelegate<Func<string, Collider2D, string>>((tag, body) => {
            // Each peer owns its native falling trap and local hero damage.
            // Only a real, living body in this room can trip another copy.
            if (tag == "Player") return tag;
            foreach (var peer in _players) {
                if (peer.LiveBody == body) return "Player";
            }
            return tag;
        });
    }

    private string PlayerTag(Actor actor, Collider2D body, string native) {
        RefreshKnights();
        return Eligible(actor, body) ? "Player" : native == "Player" ? "Untagged" : native;
    }

    private void PatchTrigger(ILContext il) {
        var c = new ILCursor(il);
        c.GotoNext(MoveType.After, op => op.MatchCallOrCallvirt<GameObject>("get_tag"));
        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Ldarg_1);
        c.EmitDelegate<Func<string, Trigger2dEvent, Collider2D, string>>((tag, a, body) =>
            a.collideTag.Value == "Player" && _manager.IsSceneHost && _fsms.TryGetValue(a.Fsm, out var actor)
                ? PlayerTag(actor, body, tag) : tag);
    }
}
