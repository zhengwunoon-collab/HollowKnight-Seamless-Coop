using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Hkmp.Collection;
using Hkmp.Fsm;
using Hkmp.Game.Client.Entity.Action;
using Hkmp.Game.Client.Entity.Component;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using HutongGames.PlayMaker;
using Modding;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;
using Vector2 = Hkmp.Math.Vector2;

namespace Hkmp.Game.Client.Entity;

/// <summary>
/// A networked entity that is either sending behaviour updates to the server or is entirely controlled by
/// updates from the server.
/// </summary>
internal class Entity {
    internal EntityUpdate.PositionOrder Positions;
    internal static bool HasSharedHealth(EntityType type) => type is EntityType.Crawlid or EntityType.Tiktik or EntityType.Vengefly
                or EntityType.WanderingHusk or EntityType.HuskBully or EntityType.Gruzzer
                or EntityType.AspidHunter or EntityType.AspidMother or EntityType.AspidHatchling or EntityType.Baldur
                or EntityType.Durandoo or EntityType.Sibling;

    private HealthManagerComponent _health;
    internal bool RestoreLivingHp(int hp, HealthProgress? progress = null) => _health?.RestoreLivingHp(hp, progress) == true;
    internal HealthManagerComponent Health => _health;
    internal HealthManager NativeHealth => _health?.NativeHost;
    private FsmActivationComponent _activation;
    internal FSMActivator WakeActivator { get; private set; }
    internal IEnumerator PendingWake { get; set; }
    /// <summary>
    /// The net client for networking.
    /// </summary>
    private readonly NetClient _netClient;

    /// <summary>
    /// Whether the entity has a parent entity.
    /// </summary>
    private readonly bool _hasParent;

    /// <summary>
    /// The ID of the entity.
    /// </summary>
    public ushort Id { get; }
    internal bool OrdinaryTarget { get; }
    internal string TargetFsm { get; }
    private readonly string[] _detachedParts;
    internal HazardRespawnComponent Ascent =>
        _components.TryGetValue(EntityComponentType.HazardRespawn, out var part) ? (HazardRespawnComponent) part : null;
    private LiftControlComponent Lift => Type == EntityType.CityElevator &&
        _components.TryGetValue(EntityComponentType.NativeStrike, out var part) ? part as LiftControlComponent : null;
    private readonly GameObject[] _replicaFollowers;
    private readonly DetachedFlight _flight;
    private readonly TrialWave _trialClient;
    private TrialWave _trialHost;
    private readonly PooledTrail _trail;
    internal string[] BossDecisions { get; }
    private bool NegotiatedBossPart => _netClient.UpdateManager.BossParticipants &&
        Type is EntityType.FalseKnight or EntityType.FalseKnightHead;
    private bool RestoreNativeActions => Type is EntityType.XeroNail or EntityType.GalienScythe or EntityType.GalienMiniScythe or
        EntityType.RadiancePlatform ||
        BossDecisions != null || OrdinaryTarget || NegotiatedBossPart || Type == EntityType.Durandoo ||
        // Wave emitters also need their native Init 2 child lookup and
        // pending entry motion when the previous simulator leaves.
        Type is EntityType.Zoteling or EntityType.VolatileZoteling or EntityType.MantisPetraSummon ||
        Type is EntityType.MantisLord or EntityType.MantisLordBattle or EntityType.SoulMaster or EntityType.SoulMasterPhase2 or
            EntityType.CrystalGuardian or EntityType.EnragedGuardian or EntityType.DungDefender or
            EntityType.TraitorLord or EntityType.TheCollector or EntityType.Nosk or EntityType.HiveKnight or
            EntityType.GruzMother or EntityType.BroodingMawlek or EntityType.MassiveMossCharger or EntityType.VengeflyKing or
            EntityType.Flukemarm or EntityType.Uumuu or EntityType.UumuuQuirrel or EntityType.WatcherKnight or EntityType.BrokenVessel && _netClient.UpdateManager.BossRetry;
    internal EntityTarget Target { get; set; }

    internal void SelectTarget(ushort peer, uint visit) {
        if (Target.Peer == peer && Target.Visit == visit) return;
        Target = new EntityTarget(checked(Target.Revision + 1), peer, visit);
        _netClient.UpdateManager.UpdateEntityTarget(Id, Target);
    }


    /// <summary>
    /// The type of the entity.
    /// </summary>
    public EntityType Type { get; }

    /// <summary>
    /// Host-client pair for the game objects.
    /// </summary>
    public HostClientPair<GameObject> Object { get; }

    // Native relationships established at spawn do not survive disabling
    // the originals. Bind them after promotion without entering Spawn again.
    internal HostClientPair<GameObject> SpawnOwner { get; set; }
    internal NativeWaitSnapshot Launch { get; set; }

    internal void RestoreSpawnOwner() {
        var owner = SpawnOwner.Host;
        if (!owner || !owner.activeInHierarchy || !Object.Host || !Object.Host.activeInHierarchy) return;
        if (Type == EntityType.SoulOrb) {
            // HKMultiplayerMOD EnemySync.DissolveAttachedSpawns (MIT, #34).
            // We have the original rotating parent. Keep the observed world
            // pose and let its DISSIPATE retire only these attached children.
            if (Object.Host.LocateMyFSM("Orb Control").ActiveStateName == "Orbiting") {
                // Follow may already have advanced to the caster's next pose.
                // Transfer the sampled radial offset, not that frame's drift.
                if (SpawnOwner.Client) {
                    var shift = owner.transform.position - SpawnOwner.Client.transform.position;
                    Object.Host.transform.position += new Vector3(shift.x, shift.y, 0);
                }
                Object.Host.transform.SetParent(owner.transform, true);
                Launch?.ResumeLaunch(owner.LocateMyFSM("Summon Orbs").GetState("Spawn"), Object.Host);
            }
            return;
        }

        // EnemyPusherIgnore suppresses only this producer/child pair.
        var pusher = Object.Host.GetComponentInChildren<EnemyPusher>();
        if (pusher && pusher.TryGetComponent<Collider2D>(out var child) &&
            owner.TryGetComponent<Collider2D>(out var parent))
            Physics2D.IgnoreCollision(parent, child);
    }

    /// <summary>
    /// Host-client pair for the sprite animators.
    /// </summary>
    private readonly HostClientPair<tk2dSpriteAnimator> _animator;

    /// <summary>
    /// Bi-directional lookup for animation clip names to IDs.
    /// </summary>
    private readonly BiLookup<string, byte> _animationClipNameIds;

    /// <summary>
    /// Host-client pair for the lists of FSMs on the entity.
    /// </summary>
    private readonly HostClientPair<List<PlayMakerFSM>> _fsms;

    /// <summary>
    /// Dictionary mapping data types to entity components.
    /// </summary>
    private readonly Dictionary<EntityComponentType, EntityComponent> _components;

    /// <summary>
    /// Dictionary mapping FSM actions to their entity action data instances.
    /// </summary>
    private readonly Dictionary<FsmStateAction, HookedEntityAction> _hookedActions;
    /// <summary>
    /// Set of FSM action types that have been hooked to prevent duplicate hooks.
    /// </summary>
    private readonly HashSet<Type> _hookedTypes;

    /// <summary>
    /// Whether the unity game object for the host entity was originally active.
    /// </summary>
    private bool _originalIsActive;
    private readonly GameObject _swordOwner;

    /// <summary>
    /// Whether the entity is controlled, i.e. in control by updates from the server.
    /// </summary>
    private bool _isControlled;

    /// <summary>
    /// Whether the scene host is determined, or alternatively whether the entity has been determined to be a host or client entity.
    /// </summary>
    private bool _isSceneHostDetermined;

    /// <summary>
    /// The last position of the entity.
    /// </summary>
    private Vector3 _lastPosition;
    /// <summary>
    /// The last scale of the entity.
    /// </summary>
    private Vector3 _lastScale;
    /// <summary>
    /// Whether the game object for the entity was last active.
    /// </summary>
    private bool _lastIsActive;

    /// <summary>
    /// Whether to allow the client entity to animate itself.
    /// </summary>
    private bool _allowClientAnimation;

    /// <summary>
    /// List of snapshots for each FSM of a host entity that contain latest values for state and FSM variables.
    /// Used to check whether state/variables change and to update the server accordingly.
    /// </summary>
    private readonly List<FsmSnapshot> _fsmSnapshots;
    private EntityHostFsmData _emptyDelta;

    // iTween.Awake consumes a launch addressed to that exact GameObject.
    // A pooled actor can already be moving when a late peer registers it.
    // Strip only copied running components before Awake. PlayMaker and the
    // existing move clock still own subsequent launches and promotion.
    // A pre-instantiated pickup belongs to the local death, not to a
    // second network actor just because the corpse name contains its parent's.
    internal static GameObject PickupCorpse(GameObject source) {
        if (!source.TryGetComponent<EnemyDeathEffects>(out var effects)) return null;
        var corpse = ReflectionHelper.GetField<EnemyDeathEffects, GameObject>(effects, "corpse");
        return corpse && corpse.transform.parent == source.transform &&
               corpse.TryGetComponent<PreInstantiateGameObject>(out var pickup) && pickup.InstantiatedGameObject &&
               !corpse.TryGetComponent<HealthManager>(out _) &&
               EntityRegistry.TryGetEntry(corpse, out var child) &&
               EntityRegistry.TryGetEntry(source, out var parent) && parent == child ? corpse : null;
    }

    private GameObject CloneReplica(GameObject source) {
        var pose = source.transform;
        var pickup = PickupCorpse(source);
        if (!pickup && Type != EntityType.ColosseumManager && !source.TryGetComponent<iTween>(out _))
            return UnityEngine.Object.Instantiate(source, pose.position, pose.rotation);

        var holder = new GameObject("HKMP replica staging");
        holder.SetActive(false);
        var copy = UnityEngine.Object.Instantiate(source, pose.position, pose.rotation, holder.transform);
        foreach (var tween in copy.GetComponents<iTween>()) UnityEngine.Object.DestroyImmediate(tween);
        // Assign before Awake. Native EmitCorpse detaches the original and
        // runs its local pickup FSM on the one live death, on either lease.
        if (pickup) ReflectionHelper.SetField(copy.GetComponent<EnemyDeathEffects>(), "corpse", pickup);
        if (Type == EntityType.ColosseumManager) ArenaRetry.RestoreWakeTargets(pose, copy);
        copy.transform.SetParent(null, true);
        UnityEngine.Object.Destroy(holder);
        return copy;
    }

    private readonly Dictionary<UnityEngine.Object, Entity> _hookOwners;

    public Entity(
        NetClient netClient,
        Dictionary<UnityEngine.Object, Entity> hookOwners,
        ushort id,
        EntityRegistryEntry definition,
        GameObject hostObject,
        GameObject clientObject = null,
        bool encounterMember = false,
        bool bossPool = false,
        params EntityComponentType[] types
    ) {
        _netClient = netClient;
        Id = id;

        Type = definition.Type;
        if (Type == EntityType.XeroNail && hostObject.transform.parent)
            _swordOwner = hostObject.transform.parent.gameObject;
        OrdinaryTarget = definition.OrdinaryTarget;
        TargetFsm = definition.FsmName;
        var room = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var supported = netClient.UpdateManager.BossRetry && (BossRoster.Godhome(room) || BossRoster.Trial(room)) || Type switch {
            // Only the Hall and Pantheons have a BossSceneController roster for
            // these variants. Leave their campaign and trial selection unchanged.
            EntityType.Xero or EntityType.Gorb or EntityType.ElderHu or EntityType.Marmu or
                EntityType.NoEyes or EntityType.Galien or EntityType.Markoth =>
                    BossRoster.Warrior(room) && netClient.UpdateManager.BossRetry,
            EntityType.SoulWarrior or EntityType.Oblobble or EntityType.Tamer or EntityType.Beast or EntityType.Oro or
                EntityType.Mato or EntityType.Sheo or EntityType.Sly or EntityType.PureVessel or
                EntityType.AbsoluteRadiance or EntityType.WingedNosk => false,
            EntityType.Hornet => BossRoster.HornetFight(room) && netClient.UpdateManager.HornetAdmission,
            EntityType.SoulMaster or EntityType.SoulMasterPhase2 => room == BossRoster.SoulRoom && netClient.UpdateManager.BossRetry,
            EntityType.HollowKnight => room == Finale.Core && netClient.UpdateManager.BossRetry,
            EntityType.Radiance => room == Finale.Dream && netClient.UpdateManager.BossRetry,
            EntityType.DungDefender => room == BossRoster.DefenderRoom && netClient.UpdateManager.BossRetry,
            EntityType.LostKin or EntityType.GreyPrinceZote or EntityType.WhiteDefender or
                EntityType.SoulTyrant or EntityType.SoulTyrantPhase2 =>
                BossRoster.DreamRematch(room) && netClient.UpdateManager.BossRetry,
            EntityType.Grimm => room == BossRoster.Tent && netClient.UpdateManager.BossRetry,
            EntityType.NightmareKingGrimm => room == BossRoster.Nightmare && netClient.UpdateManager.BossRetry,
            EntityType.Uumuu => room == BossRoster.ArchiveRoom && netClient.UpdateManager.BossRetry,
            EntityType.Flukemarm => room == BossRoster.MotherRoom && netClient.UpdateManager.BossRetry,
            EntityType.WatcherKnight => room == BossRoster.WatcherRoom && netClient.UpdateManager.BossRetry,
            EntityType.BrokenVessel => room == BossRoster.VesselRoom && netClient.UpdateManager.BossRetry,
            EntityType.CrystalGuardian => room == BossRoster.GuardianRoom && netClient.UpdateManager.BossRetry,
            EntityType.EnragedGuardian => room == BossRoster.EnragedRoom && netClient.UpdateManager.BossRetry,
            EntityType.MassiveMossCharger => room == BossRoster.ChargerRoom && netClient.UpdateManager.BossRetry,
            EntityType.VengeflyKing => room == BossRoster.BuzzerRoom && netClient.UpdateManager.BossRetry,
            EntityType.TraitorLord => room == BossRoster.GardensRoom && netClient.UpdateManager.BossRetry,
            EntityType.TheCollector => room == BossRoster.CollectorRoom && netClient.UpdateManager.BossRetry,
            EntityType.Nosk => room == BossRoster.NoskRoom && netClient.UpdateManager.BossRetry,
            EntityType.HiveKnight => room == BossRoster.HiveRoom && netClient.UpdateManager.BossRetry,
            EntityType.GruzMother => room == BossRoster.GruzRoom && netClient.UpdateManager.BossRetry,
            EntityType.BroodingMawlek => room == BossRoster.MawlekRoom && netClient.UpdateManager.BossRetry,
            EntityType.MantisLord => room == BossRoster.LordsRoom && netClient.UpdateManager.BossRetry,
            _ => true
        };
        if (supported && netClient.UpdateManager.BossTargeting) {
            BossDecisions = room == BossRoster.Ordeal ? Type switch {
                EntityType.Zote or EntityType.WarriorZoteling or EntityType.LankyZoteling => ["Idle", "Move Choice"],
                EntityType.HeavyZoteling => ["Idle"],
                EntityType.TurretZoteling => ["Pos", "Idle"],
                EntityType.Zoteling => ["Choice", "Dir"],
                _ => definition.BossTargetDecisions
            } : definition.BossTargetDecisions;
        }
        _detachedParts = supported ? definition.DetachedParts : null;

        _isControlled = true;

        if (clientObject == null) {
            // Resolve the authored save key before Unity gives the replica a clone name.
            if (hostObject.TryGetComponent<PersistentBoolItem>(out var item))
                ReflectionHelper.CallMethod(item, "SetMyID");
            Object = new HostClientPair<GameObject> {
                Host = hostObject,
                Client = CloneReplica(hostObject)
            };

            DestroyManagedChildren(Object.Client);

            _hasParent = false;
        } else {
            Object = new HostClientPair<GameObject> {
                Host = hostObject,
                Client = clientObject
            };

            _hasParent = true;
        }

        Object.Client.transform.localScale = _lastScale = _hasParent 
            ? Object.Host.transform.localScale 
            : Object.Host.transform.lossyScale;

        // Store whether the host object was active and set it not active until we know if we are scene host
        // AwakenChildren temporarily enables the combat body before registration.
        // All seven Warrior folders author the body inactive until the NPC's
        // Start Fight. Do not turn either an invitation or a wound into combat.
        _originalIsActive = Object.Host.activeSelf && !ParkWarrior(Object.Host);

        _lastIsActive = _hasParent ? Object.Host.activeSelf : Object.Host.activeInHierarchy;

        Logger.Info(
            $"Entity '{Object.Host.name}' was original active: {_originalIsActive}, last active: {_lastIsActive}");

        // Add a position interpolation component to the enemy so we can smooth out position updates
        Object.Client.AddComponent<PositionInterpolation>();

        // Register an update event to send position updates and check for certain value changes
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdate;

        _animator = new HostClientPair<tk2dSpriteAnimator> {
            Host = Object.Host.GetComponent<tk2dSpriteAnimator>(),
            Client = Object.Client.GetComponent<tk2dSpriteAnimator>()
        };
        if (_animator.Host != null) {
            _animationClipNameIds = new BiLookup<string, byte>();

            var index = 0;
            foreach (var animationClip in _animator.Host.Library.clips) {
                if (_animationClipNameIds.ContainsFirst(animationClip.name)) {
                    continue;
                }

                _animationClipNameIds.Add(animationClip.name, (byte)index++);

                if (index > byte.MaxValue) {
                    Logger.Error($"Too many animation clips to fit in a byte for entity: {Object.Client.name}");
                    break;
                }
            }
            hookOwners[_animator.Host] = this;
            if (_animator.Client) hookOwners[_animator.Client] = this;
        }

        // Bind before components can activate. The scene manager hooks each
        // native method once, including for entities created after admission.
        _hookOwners = hookOwners;
        hookOwners[Object.Host] = this;
        hookOwners[Object.Client] = this;

        // Some native armour colliders unparent themselves and follow a stored
        // owner. Disabling the old puppet alone leaves a solid, invisible enemy
        // at its last position. Track only parent-followers, never projectiles.
        _replicaFollowers = Object.Client.GetComponentsInChildren<PlayMakerFSM>(true)
            .Where(fsm => fsm.gameObject != Object.Client && fsm.GetComponent<Collider2D>() &&
                fsm.FsmStates.Any(state => state.Actions.Any(action => action is HutongGames.PlayMaker.Actions.GetParent) &&
                    state.Actions.Any(action => action is HutongGames.PlayMaker.Actions.SetParent) &&
                    state.Actions.Any(action => action is HutongGames.PlayMaker.Actions.SetPosition)))
            .Select(fsm => fsm.gameObject).Distinct().ToArray();

        _fsms = new HostClientPair<List<PlayMakerFSM>> {
            Host = Object.Host.GetComponents<PlayMakerFSM>().ToList(),
            Client = Object.Client.GetComponents<PlayMakerFSM>().ToList()
        };

        _hookedActions = new Dictionary<FsmStateAction, HookedEntityAction>();
        _hookedTypes = new HashSet<Type>();
        _fsmSnapshots = new List<FsmSnapshot>();
        foreach (var fsm in _fsms.Host) {
            ProcessHostFsm(fsm);
        }

        // Remove all components that (re-)activate FSMs
        foreach (var fsmActivator in Object.Client.GetComponents<FSMActivator>()) {
            fsmActivator.StopAllCoroutines();
            UnityEngine.Object.Destroy(fsmActivator);
        }

        foreach (var fsm in _fsms.Client) {
            ProcessClientFsm(fsm);
        }

        _components = new Dictionary<EntityComponentType, EntityComponent>();
        if (Type == EntityType.ColosseumManager && netClient.UpdateManager.BossRetry)
            _trialClient = new TrialWave(Object.Client);
        if (Type == EntityType.Hornet && _detachedParts != null && netClient.UpdateManager.DetachedFlight)
            _flight = new DetachedFlight(_fsms.Host.First(f => f.FsmName == TargetFsm),
                _fsms.Client.First(f => f.FsmName == TargetFsm),
                () => _netClient.UpdateManager.Room.Lease, data => _netClient.UpdateManager.AddEntityData(Id, data));
        if (Type == EntityType.NightmareKingGrimm)
            _trail = PooledTrail.Bind(_fsms.Client.First(f => f.FsmName == TargetFsm));
        HandleComponents(types, encounterMember, bossPool);
        
        HandleEnemyDeathEffects();

        Object.Host.SetActive(false);
        Object.Client.SetActive(false);
        
        CheckGodhome();
        
        // // Debug code that logs each action's OnEnter method call
        // foreach (var fsm in _fsms.Host) {
        //     foreach (var state in fsm.FsmStates) {
        //         foreach (var action in state.Actions) {
        //             FsmActionHooks.RegisterFsmStateActionType(action.GetType(), stateAction => {
        //                 if (stateAction != action) {
        //                     return;
        //                 }
        //                 
        //                 Logger.Debug($"Entity ({Id}, {Type}) has host FSM enter action: {state.Name}, {action.GetType()}, {state.Actions.ToList().IndexOf(action)}");
        //             });
        //         }
        //     }
        // }
    }

    private static void RemoveWakeTargets(GameObject duplicate) {
        // AwakenChildren.Awake snapshots each target and Start later restores it by index.
        // Remove the redundant controller copy and its matching bit together.
        foreach (var wake in duplicate.GetComponentsInParent<AwakenChildren>(true)) {
            var targets = ReflectionHelper.GetField<AwakenChildren, List<GameObject>>(wake, "awakenTarget");
            var states = ReflectionHelper.GetField<AwakenChildren, bool[]>(wake, "activeState");
            for (var i = targets.Count - 1; i >= 0; i--) {
                if (!targets[i] || !targets[i].transform.IsChildOf(duplicate.transform)) continue;
                targets.RemoveAt(i);
                if (states == null) continue;
                Array.Copy(states, i + 1, states, i, states.Length - i - 1);
                Array.Resize(ref states, states.Length - 1);
                ReflectionHelper.SetField(wake, "activeState", states);
            }
        }
    }

    /// <summary>
    /// Destroy the children of the given game object that are registered entities in the system themselves.
    /// Recursively go through the non-registered children as well.
    /// </summary>
    /// <param name="root">The root game object to start searching for children.</param>
    private void DestroyManagedChildren(GameObject root) {
        foreach (var child in root.GetChildren()) {
            if (EntityRegistry.TryGetEntry(child, out var entry)) {
                Logger.Debug($"Found managed child: {child.name}, {entry.Type}, destroying it");
                if (Type == EntityType.ColosseumManager) RemoveWakeTargets(child);
                UnityEngine.Object.Destroy(child);
            } else {
                DestroyManagedChildren(child);
            }
        }
    }

    // Battle Control owns waves, not a second Knight's checkpoint, crowd, gate or Geo Pool.
    private bool TrialCage(PlayMakerFSM fsm) =>
        Type is EntityType.ColosseumCageSmall or EntityType.ColosseumCageLarge or EntityType.ColosseumCageZote &&
        fsm.FsmName == TargetFsm;

    private bool LocalTrialFsm(PlayMakerFSM fsm) =>
        Type == EntityType.ColosseumManager && _netClient.UpdateManager.BossRetry && fsm.FsmName is "Manager" or "Geo Pool";

    /// <summary>
    /// Processes the given FSM for the host entity by hooking supported FSM actions.
    /// </summary>
    /// <param name="fsm">The Playmaker FSM to process.</param>
    private void ProcessHostFsm(PlayMakerFSM fsm) {
        Logger.Info($"Processing host FSM: {fsm.Fsm.Name}");

        EntityInitializer.CheckPreProcessFsm(fsm);
        var local = LocalTrialFsm(fsm);
        
        for (var i = 0; !local && i < fsm.FsmStates.Length; i++) {
            var state = fsm.FsmStates[i];
            var stateName = state.Name;

            for (var j = 0; j < state.Actions.Length; j++) {
                var action = state.Actions[j];
                if (!action.Enabled) {
                    continue;
                }

                if (!EntityFsmActions.SupportedActionTypes.Contains(action.GetType())) {
                    continue;
                }

                if (action.Fsm == null) {
                    Logger.Error($"FSM in action for state ({i}, {state.Name}), action ({j}, {action.GetType()}) is null");
                    continue;
                }

                _hookedActions[action] = new HookedEntityAction {
                    Action = action,
                    FsmIndex = _fsms.Host.IndexOf(fsm),
                    StateIndex = i,
                    ActionIndex = j
                };
                Logger.Info(
                    $"Created hooked action: {action.GetType()}, {_fsms.Host.IndexOf(fsm)}, {stateName}, {j}");

                if (_hookedTypes.Add(action.GetType())) {
                    FsmActionHooks.RegisterFsmStateActionType(action.GetType(), OnActionEntered);
                }
            }
        }

        var snapshot = new FsmSnapshot {
            CurrentState = fsm.ActiveStateName
        };

        snapshot.Floats = fsm.FsmVariables.FloatVariables.Select(f => f.Value).ToArray();
        snapshot.Stagger = _netClient.UpdateManager.Population != null && NativeStagger.HasCounts(fsm);
        var ints = fsm.FsmVariables.IntVariables;
        // Battle Sub assigns its surviving fighters before entering the
        // double sequence. Replaying Init restores children but not roles.
        var extra = snapshot.Stagger ? NativeStagger.Extra :
            Type == EntityType.MantisLordBattle && RestoreNativeActions ? snapshot.BindChildren(fsm) : 0;
        snapshot.Ints = new int[ints.Length + extra];
        for (var i = 0; i < ints.Length; i++) snapshot.Ints[i] = ints[i].Value;
        snapshot.Bools = fsm.FsmVariables.BoolVariables.Select(b => b.Value).ToArray();
        snapshot.Strings = fsm.FsmVariables.StringVariables.Select(s => s.Value).ToArray();
        snapshot.Vector2s = fsm.FsmVariables.Vector2Variables.Select(v => v.Value).ToArray();
        snapshot.Vector3s = fsm.FsmVariables.Vector3Variables.Select(v => v.Value).ToArray();

        _fsmSnapshots.Add(snapshot);
    }

    /// <summary>
    /// Processes the given FSM for the client entity by disabling it.
    /// </summary>
    /// <param name="fsm">The Playmaker FSM to process.</param>
    private void ProcessClientFsm(PlayMakerFSM fsm) {
        if (LocalTrialFsm(fsm)) return;
        // The cage clone reloads authored actions, including CreateObject. Bind the same
        // pre-spawn before Init, or opening the follower's cage creates an untracked enemy.
        if (TrialCage(fsm)) {
            var create = fsm.GetFirstAction<HutongGames.PlayMaker.Actions.CreateObject>("Init");
            create.storeObject.Value = EntityManager.PrepareCage(Object.Host.LocateMyFSM(TargetFsm));
            create.Enabled = false;
        }
        Logger.Info($"Processing client FSM: {fsm.Fsm.Name}");
        EntityInitializer.InitializeFsm(fsm);
        fsm.enabled = false;
    }

    // Some dormant actors change collision layer in the same native action
    // group that enables contact. Reuse that declaration for snapshot replay.
    private int? WakeLayer() {
        foreach (var fsm in _fsms.Host) {
            if (fsm.FsmName != TargetFsm || fsm.gameObject != Object.Host) continue;
            foreach (var state in fsm.FsmStates) {
                var layer = state.Actions.OfType<HutongGames.PlayMaker.Actions.SetLayer>()
                    .FirstOrDefault(a => a.Enabled && a.gameObject.OwnerOption == OwnerDefaultOption.UseOwner);
                if (layer == null || layer.layer == Object.Host.layer) continue;
                if (state.Actions.Any(a => a is SetDamageHeroAmount hit && hit.Enabled &&
                    hit.target.OwnerOption == OwnerDefaultOption.UseOwner && !hit.damageDealt.UseVariable &&
                    hit.damageDealt.Value > 0)) return layer.layer;
            }
        }
        return null;
    }

    // Native projectile controllers can own a separate contact body. Only bind
    // their authored child, never an unrelated attack nested under an actor.
    private DamageHero ContactBody(GameObject root, List<PlayMakerFSM> controllers) {
        var direct = root.GetComponent<DamageHero>();
        if (direct || TargetFsm == null) return direct;
        foreach (var fsm in controllers) {
            if (fsm.FsmName != TargetFsm) continue;
            var child = fsm.FsmVariables.FindFsmGameObject("Hero Hurter")?.Value;
            if (child && child.transform.IsChildOf(root.transform))
                return child.GetComponent<DamageHero>();
        }
        return null;
    }

    /// <summary>
    /// Check the host and client objects for components that are supported for networking.
    /// </summary>
    private void HandleComponents(EntityComponentType[] types, bool encounterMember, bool bossPool) {
        var addedComponentsString = $"Adding components to entity ({Object.Host.name}, {Id}):";
        
        var hostHealthManager = Object.Host.GetComponent<HealthManager>();
        var clientHealthManager = Object.Client.GetComponent<HealthManager>();
        if (hostHealthManager != null && clientHealthManager != null) {
            var healthManager = new HostClientPair<HealthManager> {
                Host = hostHealthManager,
                Client = clientHealthManager
            };

            var syncHealth = Type == EntityType.PersonalShade || HasSharedHealth(Type) || Id >= OrdinarySpawnCatalog.Authored || NegotiatedBossPart ||
                _netClient.UpdateManager.Population != null && (OrdinaryTarget || encounterMember);
            _health = new HealthManagerComponent(
                _netClient,
                Id,
                Object,
                healthManager,
                syncHealth,
                NegotiatedBossPart || Type == EntityType.Uumuu && BossDecisions != null, encounterMember, bossPool
            );
            _components[EntityComponentType.Death] = _health;
            _components[EntityComponentType.Invincibility] = _health;
            if (syncHealth) {
                _components[EntityComponentType.HealthSnapshot] = _health;
                _components[EntityComponentType.OwnedContact] = _health;
            }
            // Native wake state belongs to the ordinary simulation, independently of HP settlement.
            if (syncHealth || OrdinaryTarget) {
                WakeActivator = Object.Host.GetComponent<FSMActivator>();
                if (WakeActivator) {
                    _activation = new FsmActivationComponent(_netClient, Id, Object, WakeActivator, _fsms.Host);
                    _components[EntityComponentType.FsmActivation] = _activation;
                    if (syncHealth && !types.Contains(EntityComponentType.Velocity) && Object.Host.TryGetComponent<Rigidbody2D>(out var body)) {
                        _components[EntityComponentType.Velocity] = new VelocityComponent(_netClient, Id, Object, body);
                    }
                }
            }

            // Check if the object from the health manager is in any of the colosseum trial scenes and remove the
            // geo drops from them if so
            var goScene = hostHealthManager.gameObject.scene.name;
            if (goScene is "Room_Colosseum_Bronze" or "Room_Colosseum_Silver" or "Room_Colosseum_Gold") {
                clientHealthManager.SetGeoSmall(0);
                clientHealthManager.SetGeoMedium(0);
                clientHealthManager.SetGeoLarge(0);
            }

            addedComponentsString += " Death Invincibility";
        }

        var climber = Object.Client.GetComponent<Climber>();
        if (climber != null) {
            _components[EntityComponentType.Climber] = new ClimberComponent(
                _netClient,
                Id,
                Object,
                climber
            );
            _components[EntityComponentType.Rotation] = new RotationComponent(
                _netClient,
                Id,
                Object
            );
            
            addedComponentsString += " Climber Rotation";
        }

        // Platforms toggle the complete Colliders child. Their intro often ran
        // before the other client joined, so no ActivateGameObject is replayed.
        var child = Type == EntityType.RadiancePlatform;
        Collider2D Collider(GameObject root) => child
            ? root.transform.Find("Colliders")?.GetComponent<Collider2D>()
            : root.GetComponent<Collider2D>();
        var hostCollider = Collider(Object.Host);
        var clientCollider = Collider(Object.Client);
        if (hostCollider != null && clientCollider != null) {
            Logger.Info($"Adding collider component to entity: {Object.Host.name}");

            var collider = new HostClientPair<Collider2D> {
                Host = hostCollider,
                Client = clientCollider
            };

            var motion = !child && (_components.ContainsKey(EntityComponentType.HealthSnapshot) ||
                types.Contains(EntityComponentType.GravityScale)) ? Object.Host.GetComponent<Rigidbody2D>() : null;
            _components[EntityComponentType.Collider] = new ColliderComponent(_netClient, Id, Object, collider, child, motion);
            
            addedComponentsString += " Collider";
        }

        var hostDamageHero = ContactBody(Object.Host, _fsms.Host);
        var clientDamageHero = ContactBody(Object.Client, _fsms.Client);
        if (hostDamageHero != null && clientDamageHero != null) {
            Logger.Info($"Adding DamageHero component to entity: {Object.Host.name}");

            var damageHero = new HostClientPair<DamageHero> {
                Host = hostDamageHero,
                Client = clientDamageHero
            };

            _components[EntityComponentType.DamageHero] = new DamageHeroComponent(
                _netClient,
                Id,
                Object,
                damageHero,
                CharmFriendship.KindOf(_fsms.Host),
                _health,
                OrdinaryTarget && BossDecisions == null && hostDamageHero.gameObject == Object.Host &&
                hostDamageHero.damageDealt == 0 ? WakeLayer() : null
            );
            
            addedComponentsString += " DamageHero";
        }
        
        var hostMeshRenderer = Object.Host.GetComponent<MeshRenderer>();
        var clientMeshRenderer = Object.Client.GetComponent<MeshRenderer>();
        if (hostMeshRenderer != null && clientMeshRenderer != null) {
            Logger.Info($"Adding MeshRenderer component to entity: {Object.Host.name}");

            var meshRenderer = new HostClientPair<MeshRenderer> {
                Host = hostMeshRenderer,
                Client = clientMeshRenderer
            };

            _components[EntityComponentType.MeshRenderer] = new MeshRendererComponent(
                _netClient,
                Id,
                Object,
                meshRenderer,
                child
            );
            
            addedComponentsString += " MeshRenderer";
        }

        EntityInitializer.RemoveClientTypes(Object.Client);

        // Instantiate all types defined in the entity registry, which are passed to the constructor
        foreach (var type in types) {
            var component = ComponentFactory.InstantiateByType(type, Type, _netClient, Id, Object);
            if (component == null) {
                Logger.Debug($"Could not instantiate component for type: {type}");
            } else {
                _components[type] = component;
                if (component is SpawnJarComponent jar && _components.TryGetValue(EntityComponentType.Collider, out var shape))
                    ((ColliderComponent)shape).Jar = jar;
            }
            
            addedComponentsString += $" {type}";
        }

        Logger.Debug(addedComponentsString);
    }

    private bool ParkWarrior(GameObject actor) {
        if (Type is not (EntityType.Xero or EntityType.Gorb or EntityType.ElderHu or EntityType.Marmu or
            EntityType.NoEyes or EntityType.Galien or EntityType.Markoth)) return false;
        var scene = actor.scene.name;
        foreach (var entry in WarriorEssence.Warriors) {
            if (Array.IndexOf(entry.Value.Scenes, scene) >= 0)
                return _netClient.UpdateManager.BossRetry || PlayerData.instance.GetInt(entry.Key) >= 1;
        }
        return false;
    }

    /// <summary>
    /// Handle specifics for a set of enemies that rely on EnemyDeathEffects for additional enemies.
    /// </summary>
    private void HandleEnemyDeathEffects() {
        // DestroyManagedChildren already strips registered Zombie Spider children
        // from Deepnest husks. Keep the native husk death effects and personal Essence roll.
        string corpseName;
        switch (Type) {
            case EntityType.Ooma:
                corpseName = "Corpse Jellyfish(Clone)";
                break;
            case EntityType.Flukemon:
                corpseName = "Corpse Flukeman(Clone)";
                break;
            case EntityType.DungDefender:
                corpseName = "Corpse Dung Defender(Clone)";
                break;
            case EntityType.BrokenVessel:
                corpseName = "Corpse Infected Knight(Clone)";
                break;
            case EntityType.LostKin:
                corpseName = "Corpse Infected Knight Dream(Clone)";
                break;
            default:
                return;
        }
        
        Logger.Debug($"Entity ({Id}, {Type}) has corpse that is also enemy, deleting death effects and corpse from client entity");
        
        var enemyDeathEffects = Object.Client.GetComponent<EnemyDeathEffects>();
        if (enemyDeathEffects) {
            if (_health != null)
                _health.ReplicaDeathEntry = ReflectionHelper.GetField<EnemyDeathEffects, string>(
                    enemyDeathEffects, "playerDataName");
            UnityEngine.Object.Destroy(enemyDeathEffects);
        }

        var corpse = Object.Client.FindGameObjectInChildren(corpseName);
        if (corpse != null) {
            Logger.Debug($"  Destroying corpse of client object: {corpse.name}");
            UnityEngine.Object.Destroy(corpse);
        } else {
            Logger.Debug("  Could not find corpse of client object");
        }
    }

    /// <summary>
    /// Checks whether this is an enemy in a godhome fight. If that's the case, the health manager of the client
    /// object will have their death be registered as a trigger for the boss scene controller. This ensures that
    /// fights will end on scene clients if the client objects die.
    /// </summary>
    private void CheckGodhome() {
        // Awake/OnDestroy maintain this native singleton. Do not scan every
        // loaded object again for each prop, hazard and actor in a room.
        var bossSceneController = BossSceneController.Instance;
        if (!bossSceneController || !bossSceneController.gameObject.activeInHierarchy ||
            bossSceneController.gameObject.scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene()) return;

        var hostHealthManager = Object.Host.GetComponent<HealthManager>();
        if (hostHealthManager == null) {
            return;
        }
        
        var clientHealthManager = Object.Client.GetComponent<HealthManager>();
        if (clientHealthManager == null) {
            Logger.Debug($"Entity ({Id}, {Type}) has HealthManager on host but not on client");
            return;
        }
        
        if (!bossSceneController.bosses.Contains(hostHealthManager)) {
            return;
        }
        
        Logger.Debug($"Entity ({Id}, {Type}) is contained in the boss scene controller, registering on death");
        
        clientHealthManager.OnDeath += () => {
            Logger.Debug("OnDeath triggered for health manager in boss scene controller");
            
            var bossesLeft = ReflectionHelper.GetField<BossSceneController, int>(bossSceneController, "bossesLeft");
            ReflectionHelper.SetField(bossSceneController, "bossesLeft", bossesLeft - 1);
            
            ReflectionHelper.CallMethod(bossSceneController, "CheckBossesDead");
        };
    }

    /// <summary>
    /// Callback method for entering a hooked FSM action.
    /// </summary>
    /// <param name="self">The FSM action instance that was entered.</param>
    private void OnActionEntered(FsmStateAction self) {
        if (_isControlled) {
            return;
        }

        if (!_hookedActions.TryGetValue(self, out var hookedEntityAction)) {
            return;
        }

        if (RestoreNativeActions && NativeWaitSnapshot.StateBoundSender(self) &&
            NativeWaitSnapshot.AwaitNativeDelivery((global::HutongGames.PlayMaker.Actions.SendEventByName)self)) return;

        Logger.Info(
            $"Entity ({Id}, {Type}) hooked action: {self.Fsm.Name}, {self.State.Name}, {self.GetType()} ({hookedEntityAction.FsmIndex}, {hookedEntityAction.StateIndex}, {hookedEntityAction.ActionIndex})");

        var networkData = new EntityNetworkData {
            Type = EntityComponentType.Fsm
        };

        if (_fsms.Host.Count > 1) {
            networkData.Packet.Write((byte)hookedEntityAction.FsmIndex);
        }

        networkData.Packet.Write((byte)hookedEntityAction.StateIndex);
        networkData.Packet.Write((byte)hookedEntityAction.ActionIndex);

        // Only if the GetNetworkDataFromAction method returns true do we add the entity data
        // for sending
        if (EntityFsmActions.GetNetworkDataFromAction(networkData, self)) {
            OnNativeEffect(networkData, self, "send");
            if (RestoreNativeActions && NativeWaitSnapshot.StateBoundSender(self) || IsFinalBossDeath(self)) {
                // A transfer must observe the fired clock and its cue in the same reliable update.
                var index = (byte)hookedEntityAction.FsmIndex;
                var fsm = _fsms.Host[index];
                var data = new EntityHostFsmData();
                if (!NativeWaitSnapshot.TryCaptureState(fsm.FsmStates, fsm.Fsm.ActiveState, data)) {
                    _netClient.UpdateManager.AddEntityData(Id, networkData);
                    return;
                }
                _fsmSnapshots[index].Waits.Capture(fsm, data);
                _netClient.UpdateManager.AddEntityHostFsmData(Id, index, data, networkData);
            } else {
                _netClient.UpdateManager.AddEntityData(Id, networkData);
            }
        }
    }

    internal void EmitTrail(GameObject prefab, GameObject instance) {
        if (_isControlled || _trail == null || _trail.Prefab != prefab) return;
        PooledEffect?.Invoke(Id, instance);
        var manager = _netClient.UpdateManager;
        var pose = instance.transform;
        var cue = _trail.Emission(manager.Room.Lease, pose.position, pose.eulerAngles);
        if (cue != null) manager.AddEntityData(Id, cue);
    }

    private static readonly bool TraceShots = Environment.GetEnvironmentVariable("HKMP_PHASE1_TRACE") == "1";
    internal static event System.Action<ushort, GameObject> PooledEffect;
    internal static event System.Action<bool> BossDeathDelivered;

    private bool IsFinalBossDeath(FsmStateAction action) =>
        NegotiatedBossPart && Type == EntityType.FalseKnight && action is SendHealthManagerDeathEvent &&
        action.State.Name == "Cough";

    private void OnNativeEffect(EntityNetworkData data, FsmStateAction action, string operation) {
        if (IsFinalBossDeath(action)) BossDeathDelivered?.Invoke(_isControlled);
        if (action is global::HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPool emitted && emitted.storeObject.Value)
            PooledEffect?.Invoke(Id, emitted.storeObject.Value);
        if (TraceShots && Type == EntityType.AspidHunter &&
            action is global::HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPool spawn &&
            action.State.Name == "Fire" && spawn.storeObject.Value is { } shot) {
            Logger.Info($"[Seamless Phase1] shot={operation}; entity={Id}; localObject={shot.GetInstanceID()}; " +
                        $"wire={BitConverter.ToString(data.Packet.ToArray())}; frame={Time.frameCount}");
        }
    }

    /// <summary>
    /// Callback method for handling updates.
    /// </summary>
    [SuppressMessage("ReSharper", "CompareOfFloatsByEqualityOperator")]
    private void OnUpdate() {
        if (Object.Host == null) {
            if (_lastIsActive) {
                // If the host object was active, but now it null (or destroyed in Unity), we can send
                // to the server that the entity can be regarded as inactive
                if (Object.Client == null) {
                    Logger.Info($"Entity ({Id}, {Type}) host and client object is null (or destroyed) and was active");
                } else {
                    Logger.Info($"Entity '{Object.Client.name}' host object is null (or destroyed) and was active");
                }

                _lastIsActive = false;

                _netClient.UpdateManager.UpdateEntityIsActive(
                    Id,
                    false
                );
            }

            return;
        }

        var hostObjectActive = Object.Host.activeSelf;

        if (_isControlled) {
            _flight?.TickReplica();
            if (Type == EntityType.Uumuu && BossDecisions != null && Object.Client &&
                Object.Client.activeInHierarchy) RestoreJellyShield(Object.Client);
            if (hostObjectActive) {
                if (!_isSceneHostDetermined) {
                    Logger.Info($"Entity '{Object.Host.name}' host object became active, but scene host is not determined yet, re-disabling for now");
                    _originalIsActive = true;
                } else {
                    Logger.Info($"Entity '{Object.Host.name}' host object became active, re-disabling");
                }

                Object.Host.SetActive(false);
            }

            return;
        }

        _activation?.PublishChanges();
        _flight?.PublishChanges();
        var transform = Object.Host.transform;

        var newPosition = _hasParent ? transform.localPosition : transform.position;
        if (newPosition != _lastPosition) {
            _lastPosition = newPosition;

            _netClient.UpdateManager.UpdateEntityPosition(
                Id,
                new Vector2(newPosition.x, newPosition.y)
            );
        }

        var newScale = _hasParent ? transform.localScale : transform.lossyScale;
        if (newScale != _lastScale) {
            var delta = EntityUpdate.ScaleData.Delta((_lastScale.x, _lastScale.y, _lastScale.z),
                (newScale.x, newScale.y, newScale.z));
            if (_netClient.UpdateManager.UpdateEntityScale(Id, delta)) _lastScale = newScale;
        }

        var newActive = _hasParent ? Object.Host.activeSelf : Object.Host.activeInHierarchy;
        if (newActive != _lastIsActive) {
            _lastIsActive = newActive;

            Logger.Info($"Entity '{Object.Host.name}' changed active: {newActive}");

            _netClient.UpdateManager.UpdateEntityIsActive(
                Id,
                newActive
            );
        }

        if (_fsms.Host.Count > byte.MaxValue) {
            _netClient.UpdateManager.InvalidSample("pose-fsm");
            return;
        }
        for (byte fsmIndex = 0; fsmIndex < _fsms.Host.Count; fsmIndex++) {
            var fsm = _fsms.Host[fsmIndex];
            var snapshot = _fsmSnapshots[fsmIndex];

            var lastStateName = snapshot.CurrentState;
            // The index and the number of values both have to fit in one byte.
            var vars = fsm.FsmVariables;
            if (vars.FloatVariables.Length > byte.MaxValue || snapshot.Ints.Length > byte.MaxValue ||
                vars.BoolVariables.Length > byte.MaxValue || vars.StringVariables.Length > byte.MaxValue ||
                vars.Vector2Variables.Length > byte.MaxValue || vars.Vector3Variables.Length > byte.MaxValue) {
                _netClient.UpdateManager.InvalidSample("pose-fsm");
                continue;
            }
            // The empty pass is common. Only reuse a delta which has never
            // been handed to the network, including retransmission history.
            var data = _emptyDelta ?? new EntityHostFsmData();
            _emptyDelta = null;
            if (fsm.ActiveStateName != lastStateName || snapshot.Resample) {
                snapshot.CurrentState = NativeWaitSnapshot.TryCaptureState(fsm.FsmStates, fsm.Fsm.ActiveState, data)
                    ? fsm.ActiveStateName : null;
                
                if (fsm.ActiveStateName != lastStateName)
                    Logger.Debug($"Entity ({Id}, {Type}) host changed states: {lastStateName}, {fsm.ActiveStateName}");
            }

            // Define a method that allows generalization of checking for changes in all FSM variables
            void CondAddData<TVar, TBase, TData>(
                TVar[] fsmVars,
                TBase[] snapshotArray,
                Func<TVar, TBase> fsmVarValue,
                EntityHostFsmData.Type type,
                Dictionary<byte, TData> dataDict
            ) {
                for (byte i = 0; i < fsmVars.Length; i++) {
                    var fsmVar = fsmVars[i];
                    var snapshotVar = snapshotArray[i];

                    if (snapshotVar == null) {
                        Logger.Warn("No last value found for FSM var");
                        continue;
                    }

                    var value = fsmVarValue.Invoke(fsmVar);
                    if (value != null && (snapshot.Resample || !value.Equals(snapshotVar))) {
                        // Update the value in the snapshot since it changed
                        snapshotArray[i] = value;

                        data.Types.Add(type);
                        // Some funky casting here to make sure we can use this method with Vector2 and Vector3
                        // Since there is a mismatch between our Hkmp.Math.Vector2 and Unity's Vector2
                        // But our types have explicit converters, so casting is possible
                        if (value is UnityEngine.Vector2 vec2) {
                            dataDict[i] = (TData) (object) (Vector2) vec2;
                        } else if (value is Vector3 vec3) {
                            dataDict[i] = (TData) (object) (Hkmp.Math.Vector3) vec3;
                        } else {
                            dataDict[i] = (TData) (object) value;
                        }
                    }
                }
            }

            CondAddData(
                fsm.FsmVariables.FloatVariables, 
                snapshot.Floats,
                fsmFloat => fsmFloat.Value,
                EntityHostFsmData.Type.Floats,
                data.Floats
            );
            CondAddData(
                fsm.FsmVariables.IntVariables, 
                snapshot.Ints,
                fsmInt => fsmInt.Value,
                EntityHostFsmData.Type.Ints,
                data.Ints
            );
            CondAddData(
                fsm.FsmVariables.BoolVariables, 
                snapshot.Bools,
                fsmBool => fsmBool.Value,
                EntityHostFsmData.Type.Bools,
                data.Bools
            );
            CondAddData(
                fsm.FsmVariables.StringVariables, 
                snapshot.Strings,
                fsmString => fsmString.Value,
                EntityHostFsmData.Type.Strings,
                data.Strings
            );
            CondAddData(
                fsm.FsmVariables.Vector2Variables, 
                snapshot.Vector2s,
                fsmVec2 => fsmVec2.Value,
                EntityHostFsmData.Type.Vector2s,
                data.Vec2s
            );
            CondAddData(
                fsm.FsmVariables.Vector3Variables, 
                snapshot.Vector3s,
                fsmVec3 => fsmVec3.Value,
                EntityHostFsmData.Type.Vector3s,
                data.Vec3s
            );

            if (Launch != null && fsm.FsmName == TargetFsm) {
                Launch.CaptureLaunch(fsm, data);
            } else if (_trialClient != null && fsm.FsmName == "Battle Control") {
                if (TrialWave.IsWave(snapshot.CurrentState)) {
                    snapshot.Waits.Capture(fsm, data);
                    if (data.Types.Contains(EntityHostFsmData.Type.Waits))
                        _trialHost?.Resume(snapshot.CurrentState, snapshot.Waits);
                } else if (TrialWave.IsWave(lastStateName) || snapshot.Resample) {
                    snapshot.Waits.End(fsm, data);
                }
            } else if (RestoreNativeActions || snapshot.Stagger) {
                var counters = NegotiatedBossPart || snapshot.HasExtraInts;
                var assigned = snapshot.TracksChildren && snapshot.CaptureChildren(fsm);
                var resized = snapshot.Stagger && _health?.StaggerFor(fsm) is { } stun &&
                    stun.Capture(snapshot.Ints, _health.AppliedStaggerScale);
                snapshot.Waits.Capture(fsm, data, counters && (data.Ints.Count > 0 || resized || assigned));
                // Stamp the complete native counter set with the state it describes. A newer
                // clock can arrive before an older delta, including in the first room baseline.
                if (counters && data.Types.Contains(EntityHostFsmData.Type.Waits) && snapshot.Ints.Length != 0) {
                    data.Types.Add(EntityHostFsmData.Type.Ints);
                    for (var i = 0; i < snapshot.Ints.Length; i++) data.Ints[(byte)i] = snapshot.Ints[i];
                }
            }
            if (data.Types.Count > 0) {
                // The comparison cache has advanced. Re-sample the complete
                // current state after rejection, never replay a stale cue.
                snapshot.Resample = !_netClient.UpdateManager.AddEntityHostFsmData(Id, fsmIndex, data);
            } else {
                _emptyDelta = data;
            }
        }
    }

    /// <summary>
    /// Callback method for when the sprite animator plays an animation.
    /// </summary>
    /// <param name="orig">The original method.</param>
    /// <param name="self">The sprite animator instance.</param>
    /// <param name="clip">The animation clip that was played.</param>
    /// <param name="clipStartTime">The start time of the animation clip.</param>
    /// <param name="overrideFps">The FPS override for the clip.</param>
    internal void OnAnimationPlayed(
        On.tk2dSpriteAnimator.orig_Play_tk2dSpriteAnimationClip_float_float orig,
        tk2dSpriteAnimator self,
        tk2dSpriteAnimationClip clip,
        float clipStartTime,
        float overrideFps
    ) {
        if (self == _animator.Client) {
            if (!_allowClientAnimation) {
                Logger.Info($"Entity '{Object.Client.name}' client animator tried playing animation");
            } else {
                // Logger.Info($"Entity '{_object.Client.name}' client animator was allowed to play animation");

                orig(self, clip, clipStartTime, overrideFps);

                _allowClientAnimation = false;
            }

            return;
        }

        orig(self, clip, clipStartTime, overrideFps);

        if (self != _animator.Host) {
            return;
        }

        if (_isControlled) {
            return;
        }

        if (!_animationClipNameIds.TryGetValue(clip.name, out var animationId)) {
            Logger.Warn($"Entity '{Object.Client.name}' played unknown animation: {clip.name}");
            return;
        }

        Logger.Info($"Entity '{Object.Host.name}' sends animation: {clip.name}, {animationId}, {clip.wrapMode}");
        _netClient.UpdateManager.UpdateEntityAnimation(
            Id,
            animationId,
            (byte)clip.wrapMode
        );
    }
    
    // Only the original body waits for scene authority. Its replica still
    // needs native activation and must never enter the native object pool.
    internal bool DeferActivation(GameObject target, bool active) {
        if (_isSceneHostDetermined || target != Object.Host) return false;
        _originalIsActive = active;
        return true;
    }

    private void Unbind(UnityEngine.Object key) {
        // Unity's destroyed wrappers compare equal to null but still own a key.
        if (key is not null && _hookOwners.TryGetValue(key, out var owner) && owner == this)
            _hookOwners.Remove(key);
    }

    /// <summary>
    /// Initializes the entity when the client user is the scene host.
    /// </summary>
    public void InitializeHost() {
        // Scene scripts can destroy a registered original before the room role arrives.
        if (Object.Host != null) {
            // Respect the actual native selector after role delay or bench
            // recreation. The authored activeSelf predates infection.
            if (Id >= OrdinarySpawnCatalog.Authored && OrdinarySpawns.InfectionSelector(Object.Host) is { } selector &&
                selector.ActiveStateName is "Active" or "Inactive") {
                _originalIsActive = selector.ActiveStateName == "Active";
            } else if (Id >= OrdinarySpawnCatalog.Authored &&
                       OrdinarySpawns.CompletedSelector(Object.Host)?.ActiveStateName == "Activated") {
                _originalIsActive = true;
            }
            Object.Host.SetActive(_originalIsActive);
        }

        // Also update the last active variable to account for this potential change
        // Otherwise we might trigger the update sending of activity twice
        _lastIsActive = Object.Host != null && (_hasParent ? Object.Host.activeSelf : Object.Host.activeInHierarchy);

        var name = Object.Host != null ? Object.Host.name : "<destroyed>";
        Logger.Info(
            $"Initializing entity ({Id}, {Type}) '{name}' with active: {_originalIsActive}, sending active: {_lastIsActive}");

        _netClient.UpdateManager.UpdateEntityIsActive(Id, _lastIsActive);

        _isControlled = false;
        _isSceneHostDetermined = true;

        if (PendingWake != null && WakeActivator && WakeActivator.isActiveAndEnabled) {
            WakeActivator.StartCoroutine(PendingWake);
        }
        PendingWake = null;

        foreach (var component in _components.Values.Distinct()) {
            component.IsControlled = false;
            if (Object.Host != null) component.InitializeHost();
        }
        
        _flight?.Destroy();
    }

    // Slash removes both the shield circle and its pogo behaviour.
    // Recover restores both. A cold replica skips the action cues, but
    // receives the absolute core collider and the same stamped invincibility.
    private static void RestoreJellyShield(GameObject actor) {
        if (!actor.TryGetComponent<BoxCollider2D>(out var core) || !core.enabled ||
            !actor.TryGetComponent<CircleCollider2D>(out var circle) ||
            !actor.TryGetComponent<HealthManager>(out var hp) || hp.isDead) return;
        var shield = hp.IsInvincible;
        if (circle.enabled != shield) circle.enabled = shield;
        var bounce = actor.GetComponent<BounceShroom>();
        if (shield && !bounce) actor.AddComponent<BounceShroom>();
        if (!shield && bounce) UnityEngine.Object.Destroy(bounce);
    }

    internal bool RevekAttacking() {
        for (var i = 0; i < _fsms.Host.Count; i++) {
            if (_fsms.Host[i].FsmName != "Control") continue;
            return _fsmSnapshots[i].CurrentState is not (null or "" or "Init" or "Ghost Check Pause" or
                "None Remaining?" or "Dormant" or "Dejected" or "Killed");
        }
        return false;
    }

    private bool RestingWatcher() {
        for (var i = 0; i < _fsms.Host.Count; i++) {
            if (_fsms.Host[i].FsmName != "Black Knight") continue;
            return _fsmSnapshots[i].CurrentState is null or "" or "Init" or "Init Facing" or "Rest" or
                "Set Battle Inert" or "Bugs In" or "Cloud Stop" or "Bugs In End" or "Title?";
        }
        return false;
    }

    private bool WaitingForVesselStart() {
        for (var i = 0; i < _fsms.Host.Count; i++) {
            if (_fsms.Host[i].FsmName != "IK Control") continue;
            return _fsmSnapshots[i].CurrentState is null or "" or "Pause" or "Init" or "Sleep" or
                "Repause" or "Waiting" or "Start Pause" or "Rumble Start" or "Spawning 1" or
                "Spawning 2" or "Spawning 3" or "Spawning 4" or "Stop Spawning" or "Check Final" or
                "Roar Start" or "Roar";
        }
        return false;
    }

    /// <summary>
    /// Registers a replica, demoting the former simulator if its lease changed.
    /// </summary>
    public void InitializeClient() {
        // A room without an eligible hostile actor can acquire one later.
        // Hand off any already running Shade through the same lease baseline.
        if (!_isControlled) {
            _health?.PrepareReplica();
            if (Type == EntityType.PersonalShade && Object.Host)
                SharedShades.TransferSlash(Object.Host, Object.Client, Object.Host.LocateMyFSM(TargetFsm).ActiveStateName);
            _isControlled = true;
            foreach (var component in _components.Values) component.IsControlled = true;
            if (Object.Host) Object.Host.SetActive(false);
        }
        _isSceneHostDetermined = true;
        PendingWake = null;
    }

    /// <summary>
    /// Carries an external native part by its owning FSM and object variable.
    /// The identity is adapted from HKMultiplayerMOD EnemySync.CollectExternalParts (MIT).
    /// </summary>
    internal void RetireDetachedParts(bool destroy) {
        if (_detachedParts == null) return;
        _flight?.Destroy();
        foreach (var fsm in new[] { _fsms.Host, _fsms.Client }.SelectMany(x => x).Where(f => f && f.FsmName == TargetFsm)) {
            foreach (var name in _detachedParts) {
                var part = fsm.FsmVariables.FindFsmGameObject(name)?.Value;
                if (!part) continue;
                part.SetActive(false);
                if (destroy && !part.transform.IsChildOf(fsm.transform)) UnityEngine.Object.Destroy(part);
            }
        }
    }

    private void RestoreDetachedParts(PlayMakerFSM host, bool beforeActivation) {
        if (_detachedParts == null || host.FsmName != TargetFsm) return;
        var replica = _fsms.Client.First(fsm => fsm.FsmName == TargetFsm);
        foreach (var name in _detachedParts) {
            var slot = host.FsmVariables.FindFsmGameObject(name);
            var piece = replica.FsmVariables.FindFsmGameObject(name)?.Value;
            if (slot == null || !piece || piece.transform.IsChildOf(Object.Client.transform)) continue;
            if (beforeActivation) {
                if (slot.Value && slot.Value != piece && slot.Value.transform.IsChildOf(Object.Host.transform))
                    slot.Value.SetActive(false);
                continue;
            }

            // Native initialization discovers the original children again. Rebind
            // after it finishes and before resuming the committed attack.
            slot.Value = piece;
            foreach (var fsm in piece.GetComponentsInChildren<PlayMakerFSM>(true))
                foreach (var reference in fsm.FsmVariables.GameObjectVariables)
                    if (reference.Value == Object.Client) reference.Value = Object.Host;
        }
    }

    // EnemySync.HandoverFsm.Tag (HKMultiplayerMOD, MIT). The Prince finds
    // a free slot by native tag. The two authored branches also use different
    // child hitboxes. Recover these from the existing snapshot even on a cold
    // join, without replaying SPAWN, the burst or the randomized launch.
    private void RestorePoolSlot(PlayMakerFSM fsm, string state) {
        if (Type != EntityType.Zoteling || fsm.FsmName != "Control") return;
        var buzzer = state is "Buzzer Start" or "Buzzer Chase";
        var hopper = state is "Hopper Start" or "Hopper Air" or "Hopper Land" or "Hopper Antic" or
            "Hopper Jump" or "Dir" or "L" or "R" or "Toward Jump";
        var active = buzzer || hopper || state is "Ball" or "Choice" or "Die";
        var tag = fsm.GetFirstAction<global::HutongGames.PlayMaker.Actions.SetTag>(active ? "Ball" : "Reset");
        if (tag != null) EntityFsmActions.ApplyNetworkDataFromAction(null, tag);
        fsm.FsmVariables.FindFsmGameObject("Hitbox Buzzer")?.Value?.SetActive(buzzer);
        fsm.FsmVariables.FindFsmGameObject("Hitbox Hopper")?.Value?.SetActive(hopper);
    }

    private void RetireReplicaFollowers() {
        foreach (var follower in _replicaFollowers) RetireFollower(follower);
    }

    internal static void RetireFollower(GameObject follower) {
        if (!follower || follower.transform.parent) return;
        follower.SetActive(false);
        UnityEngine.Object.Destroy(follower);
    }

    /// <summary>
    /// Makes the entity a host entity if the client user became the scene host.
    /// </summary>
    public void MakeHost() {
        // A retry that also transfers authority initializes its fresh actors directly as originals.
        if (!_isControlled) return;
        Logger.Info($"Making entity ({Id}, {Type}) a host entity");
        RetireReplicaFollowers();

        // Authored encounter cleanup can destroy the original while its disabled replica still exists.
        if (Object.Host == null || Object.Client == null || _health?.IsTerminal == true) {
            if (Object.Host != null) {
                Object.Host.SetActive(false);
            }
            
            _isControlled = false;

            foreach (var component in _components.Values) {
                component.IsControlled = false;
            }

            if (Object.Client != null) Object.Client.SetActive(false);
            Logger.Debug($"  No live pair to promote for entity {Id}");
            return;
        }

        if (_hasParent) {
            Logger.Debug("  Entity has parent, only setting local transform");

            Object.Host.transform.localPosition = _lastPosition = Object.Client.transform.localPosition;
            Object.Host.transform.localScale = _lastScale = Object.Client.transform.localScale;
        } else {
            Logger.Debug("  Entity has no parent, calculating transform");

            var clientPos = Object.Client.transform.localPosition;
            var parentPos = Vector3.zero;
            if (Object.Host.transform.parent != null) {
                parentPos = Object.Host.transform.parent.position;
            }
        
            var newPosX = clientPos.x - parentPos.x;
            var newPosY = clientPos.y - parentPos.y;
            var newPosZ = clientPos.z - parentPos.z;
        
            Object.Host.transform.localPosition = _lastPosition = new Vector3(newPosX, newPosY, newPosZ);
            
            // Since the scale of the client object is the entire scale we have and the host object scale can be in a
            // hierarchy, we need to calculate what the new local scale of the host will be to match the client scale
            var clientScale = Object.Client.transform.localScale;
            var hostLocalScale = Object.Host.transform.localScale;
            var hostLossyScale = Object.Host.transform.lossyScale;
            
            var newScaleX = hostLocalScale.x == 0 || hostLossyScale.x == 0
                ? 0f
                : clientScale.x / (hostLossyScale.x / hostLocalScale.x);
            var newScaleY = hostLocalScale.y == 0 || hostLossyScale.y == 0
                ? 0f
                : clientScale.y / (hostLossyScale.y / hostLocalScale.y);
            var newScaleZ = hostLocalScale.z == 0 || hostLossyScale.z == 0
                ? 0f
                : clientScale.z / (hostLossyScale.z / hostLocalScale.z);
        
            Object.Host.transform.localScale = _lastScale = new Vector3(newScaleX, newScaleY, newScaleZ);
        }

        // Make sure that the sprite animator doesn't play the default clip after enabling the object
        if (_animator.Host != null) {
            _animator.Host.playAutomatically = false;
        }

        var observedClip = _animator.Client ? _animator.Client.CurrentClip : null;
        var observedTime = observedClip != null ? _animator.Client.ClipTimeSeconds : 0f;
        var observedFrame = observedClip != null ? _animator.Client.CurrentFrame : -1;
        var clientActive = Object.Client.activeSelf;
        // State-bound puppet routines run on MonoBehaviourUtil and outlive SetActive(false).
        Lift?.Follow(null);
        RetireReplicaActions();
        if (_detachedParts != null) RestoreDetachedParts(_fsms.Host.First(f => f.FsmName == TargetFsm), true);
        // These are toggled by native ActivateGameObject actions on the
        // existing copy. Promotion resumes the spin without a second entry.
        if (Type == EntityType.GalienScythe)
            foreach (var hit in Object.Client.GetComponentsInChildren<DamageHero>(true)) {
                if (hit.transform.parent != Object.Client.transform) continue;
                var local = Object.Host.transform.Find(hit.name);
                if (local) local.gameObject.SetActive(hit.gameObject.activeSelf);
            }
        // HKMultiplayerMOD EnemySync.ReplayActivateAllChildren (a0dfef8, MIT).
        // The root box is disabled. Idle Stance turns off the entire set and
        // then enables Idle. Resume the resulting set, not either action alone.
        if (clientActive && Type is EntityType.PureVessel or EntityType.HollowKnight) {
            var original = Object.Host.transform.Find("Colliders");
            var replica = Object.Client.transform.Find("Colliders");
            if (original && replica)
                foreach (Transform part in replica) {
                    var local = original.Find(part.name);
                    if (local) local.gameObject.SetActive(part.gameObject.activeSelf);
                }
        }
        Object.Client.SetActive(false);
        _activation?.Restore();
        Object.Host.SetActive(clientActive);
        if (Type == EntityType.Uumuu && BossDecisions != null) RestoreJellyShield(Object.Host);

        Logger.Debug($"  Set Active of host object to: {clientActive}, disabling client object");

        // Old v25 writers provide only the enabled bit. Retain the established
        // handover behavior when no native body state was received.
        _components.TryGetValue(EntityComponentType.Collider, out var shape);
        var collider = shape as ColliderComponent;
        if (Object.Host.TryGetComponent<Rigidbody2D>(out var rigidBody) && collider?.HasMotion != true &&
            Type is not (EntityType.MantisLord or EntityType.CityElevator)) {
            rigidBody.isKinematic = Type == EntityType.BrokenVessel && RestoreNativeActions &&
                Object.Host.scene.name == BossRoster.VesselRoom && WaitingForVesselStart() ||
                Type == EntityType.WatcherKnight && BossDecisions != null && RestingWatcher();
        }

        _lastIsActive = _hasParent ? Object.Host.activeSelf : Object.Host.activeInHierarchy;
        
        _isControlled = false;

        foreach (var component in _components.Values) {
            component.IsControlled = false;
        }

        if (_animator.Client != null) {
            var currentClip = _animator.Client.CurrentClip;
            if (currentClip != null) {
                var clientAnimation = currentClip.name;
                var wrapMode = currentClip.wrapMode;
            
                Logger.Debug($"  Animator and current clip present, updating animation: {clientAnimation}, {wrapMode}");
            
                if (RestoreNativeActions && currentClip == observedClip && wrapMode == tk2dSpriteAnimationClip.WrapMode.Once) {
                    // Promotion resumes a replica that has observed this clip. The late-join
                    // presentation shortcut skips the event that advances a native attack.
                    _animator.Host.PlayFrom(clientAnimation, observedTime);
                    Logger.Debug($"[H12] promotion id={Id} clip={clientAnimation} time={observedTime} frame={_animator.Host.CurrentFrame}");
                } else LateUpdateAnimation(_animator.Host, clientAnimation, wrapMode);
            }
        }

        Logger.Debug("  Restoring FSMs from snapshots");

        // Adapted from HKMultiplayerMOD EnemySync.TakeOverUnguarded (a0dfef8,
        // MIT). Idle can enter Tele Out synchronously and disable every box.
        // That new state must keep the kinematic body it just selected.
        collider?.RestoreBody();
        var gravity = _components.TryGetValue(EntityComponentType.GravityScale, out var scale)
            ? ((GravityScaleComponent)scale).Restore() : null;
        var velocity = _components.TryGetValue(EntityComponentType.Velocity, out var speed)
            ? ((VelocityComponent)speed).Restore() : null;
        var advanced = false;
        var ordinaryEnemy = _components.ContainsKey(EntityComponentType.HealthSnapshot);
        for (var fsmIndex = 0; fsmIndex < _fsms.Host.Count; fsmIndex++) {
            var fsm = _fsms.Host[fsmIndex];

            if (LocalTrialFsm(fsm)) continue;
            Logger.Debug($"    Restoring FSM: {fsm.Fsm.Name}");

            // Force initialize the host FSM, since it might have been disabled before initializing
            // Leave unstarted reserves attached. Their first summon still
            // runs the original Init, including GetParent before SetParent.
            if (_swordOwner && !clientActive && string.IsNullOrEmpty(_fsmSnapshots[fsmIndex].CurrentState)) continue;
            EntityInitializer.InitializeFsm(fsm, ordinaryEnemy, _swordOwner);
            if (Type == EntityType.RadiancePlatform && fsm.FsmName == TargetFsm) {
                // radiant_plat.Init hides the original again. Appear 2 and
                // Disappear need different collision and visibility bits.
                Object.Host.GetComponent<MeshRenderer>().enabled = Object.Client.GetComponent<MeshRenderer>().enabled;
                Object.Host.transform.Find("Colliders").gameObject.SetActive(
                    Object.Client.transform.Find("Colliders").gameObject.activeSelf);
            }
            if (RestoreNativeActions) EntityInitializer.FillStartLookups(fsm);
            // FsmStateSync.EnemyWeapons (HKMultiplayerMOD, MIT). The
            // sibling scythe's later Anim uses its owner's sound position.
            // Bind that reference without playing the initial move again.
            if (Type == EntityType.GalienScythe && fsm.FsmName == "Attack")
                EntityFsmActions.ApplyNetworkDataFromAction(null,
                    fsm.GetFirstAction<global::HutongGames.PlayMaker.Actions.FindGameObject>("Antic"));
            if (Type == EntityType.Xero && fsm.FsmName == TargetFsm) {
                // FindGameObject cannot find the still-inactive authored
                // blades until their own slots are promoted later this frame.
                foreach (var find in fsm.GetState("Init").Actions.OfType<global::HutongGames.PlayMaker.Actions.FindGameObject>()) {
                    var child = Object.Host.transform.Find(find.objectName.Value);
                    if (child) find.store.Value = child.gameObject;
                }
            }
            // A late replica never ran Battle Control.Init. Its wave containers must be
            // enabled before resuming the recorded wave, without resending WAKE.
            if (Type == EntityType.ColosseumManager && _netClient.UpdateManager.BossRetry && fsm.FsmName == "Battle Control") {
                if (TrialWave.IsWave(_fsmSnapshots[fsmIndex].CurrentState))
                    _trialHost ??= new TrialWave(Object.Host);
                var waves = fsm.GetFirstAction<global::HutongGames.PlayMaker.Actions.ActivateAllChildren>("Init");
                EntityFsmActions.ApplyNetworkDataFromAction(null, waves);
                // Do not wait a network tick to start the promoted bodies.
                _trialHost?.Resume(_fsmSnapshots[fsmIndex].CurrentState, _fsmSnapshots[fsmIndex].Waits);
            }
            if (TrialCage(fsm)) {
                // The pre-created captive needs its real controller and native drop
                // values. Only HealthManager.Die should decrement Battle Enemies.
                foreach (var binding in fsm.GetState("Init").Actions) {
                    if (binding.Enabled && binding is SetBattleScene or SetGeoDrop) binding.OnEnter();
                }
            }
            RestoreDetachedParts(fsm, false);
            if (Type == EntityType.UumuuQuirrel && fsm.FsmName == "Watch") {
                // Voice can follow a restored Pause without revisiting Idle.
                foreach (var owner in fsm.GetState("Idle").Actions.OfType<global::HutongGames.PlayMaker.Actions.GetOwner>())
                    EntityFsmActions.ApplyNetworkDataFromAction(null, owner);
            }
            if (Type == EntityType.AspidHunter && fsm.FsmName == "spitter") {
                // A snapshot can resume beyond Alert. Rebind its local object references
                // before DistanceFly enters, without replaying the Alert transition.
                foreach (var action in fsm.GetState("Alert").Actions) {
                    if (action is global::GetHero or global::HutongGames.PlayMaker.Actions.GetOwner) {
                        EntityFsmActions.ApplyNetworkDataFromAction(null, action);
                    }
                }
            }
            
            var snapshot = _fsmSnapshots[fsmIndex];

            for (var i = 0; i < snapshot.Floats.Length; i++) {
                fsm.FsmVariables.FloatVariables[i].Value = snapshot.Floats[i];
            }
            for (var i = 0; i < fsm.FsmVariables.IntVariables.Length; i++) {
                fsm.FsmVariables.IntVariables[i].Value = snapshot.Ints[i];
            }
            if (snapshot.TracksChildren) snapshot.RestoreChildren(fsm);
            if (snapshot.Stagger)
                _health?.StaggerFor(fsm)?.Restore(snapshot.Ints, _health.AppliedStaggerScale, snapshot.CurrentState);
            for (var i = 0; i < snapshot.Bools.Length; i++) {
                fsm.FsmVariables.BoolVariables[i].Value = snapshot.Bools[i];
            }
            for (var i = 0; i < snapshot.Strings.Length; i++) {
                fsm.FsmVariables.StringVariables[i].Value = snapshot.Strings[i];
            }
            for (var i = 0; i < snapshot.Vector2s.Length; i++) {
                fsm.FsmVariables.Vector2Variables[i].Value = snapshot.Vector2s[i];
            }
            for (var i = 0; i < snapshot.Vector3s.Length; i++) {
                fsm.FsmVariables.Vector3Variables[i].Value = snapshot.Vector3s[i];
            }

            // Before setting the state, we replace the actions of the to-be state to only include the ones that
            // should be executed again (including actions with "everyFrame" on true or that continuously check
            // collisions for example).
            var state = fsm.GetState(snapshot.CurrentState);
            if (Type == EntityType.PersonalShade && fsm.FsmName == TargetFsm)
                SharedShades.TransferSlash(Object.Client, Object.Host, snapshot.CurrentState);
            if (state != null) RestorePoolSlot(fsm, state.Name);
            // HKMultiplayerMOD EnemySync.NoteMageWave / RewakeColosseumMage (MIT).
            // Wake detached the mage before its first attack. Restore that relationship
            // before a local-space Teleport, without rerolling Wake or the attack.
            if (Type == EntityType.SoulTwister && fsm.FsmName == "Mage" && state != null &&
                state.Name is not ("Init" or "Sleep" or "Manual Sleep")) {
                if (Object.Host.transform.parent) {
                    var detach = fsm.GetFirstAction<global::HutongGames.PlayMaker.Actions.SetParent>("Wake");
                    EntityFsmActions.ApplyNetworkDataFromAction(null, detach);
                }
                RestoreAnimationCallback(fsm);
            }
            if (state == null) {
                Logger.Debug("  Not setting FSM state, because current state is empty");
                continue;
            }
            
            Logger.Debug($"  Setting FSM state: {snapshot.CurrentState}");
            
            var oldActions = state.Actions;
            // The tutorial Crawlid's WalkLeftRight owns the walking/turning coroutine.
            // Restoring just the Walk state leaves it animated but stationary at the next wall.
            // Resume native per-frame perception where the ordinary enemy uses it.
            var newActions = oldActions.Where((action, slot) => ActionRegistry.IsActionContinuous(action) ||
                (RestoreNativeActions && snapshot.Waits.HasPendingEvent(slot) &&
                    (NativeWaitSnapshot.StateBoundSender(action) || action is global::HutongGames.PlayMaker.Actions.iTweenMoveBy)) ||
                // The detached spinner follows the mage independently of
                // its facing. Follow and Follow 2 only bind and follow the
                // original parent. The other FSM owns summon and cleanup.
                (Type == EntityType.SoulMasterOrbSpinner && (
                    (fsm.FsmName == "deparent_and_follow" && state.Name is "Follow" or "Follow 2") ||
                    (fsm.FsmName == "Spin Control" && action is global::HutongGames.PlayMaker.Actions.GameObjectIsNull))) ||
                // Resume a held orbit from its sampled pose. Its tween owns
                // the transition back to Stop, which releases the attack FSM.
                (Type == EntityType.MarkothShield && fsm.FsmName == "Control" &&
                    action is global::HutongGames.PlayMaker.Actions.Rotate or
                        global::HutongGames.PlayMaker.Actions.SetPosition or
                        global::HutongGames.PlayMaker.Actions.iTweenMoveTo) ||
                (Type == EntityType.Crawlid && action is global::HutongGames.PlayMaker.Actions.WalkLeftRight) ||
                (ordinaryEnemy && action is global::HutongGames.PlayMaker.Actions.BoolTest { everyFrame: true }
                    or GetCanSeeHero { everyFrame: true })).ToArray();

            Logger.Debug($"  Only using actions: {string.Join(", ", newActions.Select(a => a.GetType().ToString()))}");

            // Replace the actions, set the state and reset the actions again
            state.Actions = newActions;
            try {
                snapshot.Waits.Restore(fsm, state, oldActions);
                advanced |= fsm.Fsm.ActiveState != state;
            } finally {
                state.Actions = oldActions;
            }
        }

        // Re-entering the same state can replay a jump's initial impulse
        // or a Dormant initializer. Keep the sampled motion in that case.
        if (!advanced && rigidBody) {
            collider?.RestoreBody();
            if (gravity.HasValue) rigidBody.gravityScale = gravity.Value;
            if (velocity.HasValue) {
#if HK_UNITY6
                rigidBody.linearVelocity = velocity.Value;
#else
                rigidBody.velocity = velocity.Value;
#endif
            }
        }

        if (_activation != null && Object.Host.activeInHierarchy) FsmActivationComponent.RefreshZoneFlags(Object.Host);

        if (RestoreNativeActions && _animator.Host) {
            ResumeWatchedClip(_animator.Host);
            if (observedClip?.wrapMode == tk2dSpriteAnimationClip.WrapMode.Once)
                ResumePendingAnimationEvent(observedClip, observedFrame);
        }
    }

    // HKMultiplayerMOD EnemySync.RestoreAnimationCallback (2a54385, MIT).
    // Attack Antic uses a plain clip but waits for the completion event
    // normally left by Fire. A promoted replica may never have fired.
    private static readonly System.Reflection.MethodInfo AnimationCompleteMethod =
        typeof(global::HutongGames.PlayMaker.Actions.Tk2dPlayAnimationWithEvents).GetMethod("AnimationCompleteDelegate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    private static void RestoreAnimationCallback(PlayMakerFSM fsm) {
        if (AnimationCompleteMethod == null || fsm == null) {
            return;
        }

        var animator = fsm.GetComponent<tk2dSpriteAnimator>();
        if (animator == null || animator.AnimationCompleted != null) {
            return;
        }

        global::HutongGames.PlayMaker.Actions.Tk2dPlayAnimationWithEvents chosen = null;
        foreach (var state in fsm.Fsm.States) {
            foreach (var action in state.Actions) {
                if (action is not global::HutongGames.PlayMaker.Actions.Tk2dPlayAnimationWithEvents { Enabled: true } play ||
                    fsm.Fsm.GetOwnerDefaultTarget(play.gameObject) != fsm.gameObject) {
                    continue;
                }

                var name = play.animationCompleteEvent?.Name;
                if (string.IsNullOrEmpty(name) || chosen != null && chosen.animationCompleteEvent.Name != name) {
                    return;
                }

                chosen ??= play;
            }
        }

        if (chosen == null) {
            return;
        }

        try {
            animator.AnimationCompleted = (System.Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip>) Delegate.CreateDelegate(
                typeof(System.Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip>), chosen, AnimationCompleteMethod);
        } catch (Exception e) {
            Logger.Warn($"Cannot bind the native animation callback for {fsm.name}/{fsm.FsmName} ({e.Message})");
        }
    }

    // HKMultiplayerMOD EnemySync.RestartAnimationWaits (f982e76b, MIT).
    // A separate Watch can be restored after the puppet already switched
    // to the next loop. Only resume its authored one-shot, not other entry
    // actions (spawns, damage, dialogue) or a clip still in progress.
    private static void ResumeWatchedClip(tk2dSpriteAnimator animator) {
        if (animator.AnimationCompleted?.Target is not global::HutongGames.PlayMaker.Actions.Tk2dWatchAnimationEvents watch ||
            watch.State != watch.Fsm.ActiveState || watch.animationCompleteEvent == null ||
            !watch.State.Transitions.Any(edge => edge.FsmEvent == watch.animationCompleteEvent)) return;
        foreach (var action in watch.State.Actions) {
            if (action is not global::HutongGames.PlayMaker.Actions.Tk2dPlayAnimation { Enabled: true } play ||
                play.Fsm.GetOwnerDefaultTarget(play.gameObject) != animator.gameObject) continue;
            var clip = animator.GetClipByName(play.clipName.Value);
            if (clip?.wrapMode != tk2dSpriteAnimationClip.WrapMode.Once || animator.CurrentClip == clip) return;
            animator.Play(clip);
            return;
        }
    }

    private void ResumePendingAnimationEvent(tk2dSpriteAnimationClip clip, int observedFrame) {
        // A puppet can play past the marker during the outgoing authority's scene fade.
        // Only the authoritative FSM snapshot establishes whether that transition happened.
        var animator = _animator.Host;
        var notify = animator.AnimationEventTriggered;
        if (animator.CurrentClip != clip || notify?.Target is not global::HutongGames.PlayMaker.Actions.Tk2dPlayAnimationWithEvents action ||
            action.State != action.Fsm.ActiveState || action.clipName.Value != clip.name ||
            !action.State.Transitions.Any(t => t.FsmEvent == action.animationTriggerEvent && t.ToState != action.State.Name))
            return;
        var marker = Array.FindIndex(clip.frames, frame => frame.triggerEvent);
        if (marker < 0 || observedFrame < marker) return;
        // The first marked frame exits this state. Use its native handler and event data,
        // without playing earlier frames or starting the attack state a second time.
        notify(animator, clip, marker);
    }

    /// <summary>
    /// Updates the position of the client entity.
    /// </summary>
    /// <param name="position">The new position.</param>
    public void UpdatePosition(Vector2 position) {
        if (Object.Client == null || Object.Host == null) {
            Logger.Warn($"Cannot update position for entity ({Id}, {Type}), client or host object is null");
            return;
        }
        
        var unityPos = new Vector3(
            position.X, 
            position.Y,
            _hasParent ? Object.Host.transform.localPosition.z : Object.Host.transform.position.z
        );

        var positionInterpolation = Object.Client.GetComponent<PositionInterpolation>();
        if (positionInterpolation == null) {
            return;
        }

        var timing = _netClient.UpdateManager.Timing;
        positionInterpolation.SetNewPosition(unityPos, !_hasParent && _health != null &&
            timing?.Delivery.Uneven == true, true, timing);
        timing?.Applied();
    }

    /// <summary>
    /// Updates the scale of the client entity.
    /// </summary>
    /// <param name="scale">The new scale data.</param>
    public void UpdateScale(EntityUpdate.ScaleData scale) {
        if (Object.Client == null) {
            Logger.Warn($"Cannot update scale for entity ({Id}, {Type}), client object is null");
            return;
        }
        
        var transform = Object.Client.transform;
        var localScale = transform.localScale;
        
        if (scale.x) {
            if (scale.xFlipped) {
                var currentScaleX = localScale.x;

                if (currentScaleX > 0 != scale.xPos) {
                    currentScaleX *= -1;

                    localScale.x = currentScaleX;
                }
            } else {
                localScale.x = scale.xScale;
            }
        }
        
        if (scale.y) {
            if (scale.yFlipped) {
                var currentScaleY = localScale.y;

                if (currentScaleY > 0 != scale.yPos) {
                    currentScaleY *= -1;

                    localScale.y = currentScaleY;
                }
            } else {
                localScale.y = scale.yScale;
            }
        }

        if (scale.z) {
            if (scale.zFlipped) {
                var currentScaleZ = localScale.z;

                if (currentScaleZ > 0 != scale.zPos) {
                    currentScaleZ *= -1;

                    localScale.z = currentScaleZ;
                }
            } else {
                localScale.z = scale.zScale;
            }
        }

        transform.localScale = localScale;
    }

    /// <summary>
    /// Updates the animation of the client entity.
    /// </summary>
    /// <param name="animationId">The ID of the animation.</param>
    /// <param name="wrapMode">The wrap mode of the animation clip.</param>
    /// <param name="alreadyInSceneUpdate">Whether this update is when entering a new scene.</param>
    public void UpdateAnimation(
        byte animationId, 
        tk2dSpriteAnimationClip.WrapMode wrapMode, 
        bool alreadyInSceneUpdate
    ) {
        if (_animator.Client == null) {
            Logger.Warn($"Entity ({Id}, {Type}) received animation while client animator does not exist");
            return;
        }

        if (!_animationClipNameIds.TryGetValue(animationId, out var clipName)) {
            Logger.Warn($"Entity '{Object.Client.name}' received unknown animation ID: {animationId}");
            return;
        }

        Logger.Info($"Entity '{Object.Client.name}' received animation: {animationId}, {clipName}, {wrapMode}");

        // All paths lead to calling the Play method of the sprite animator that is hooked, so we allow the call
        // through the hook
        _allowClientAnimation = true;

        if (alreadyInSceneUpdate) {
            // Since this is an animation update from an entity that was already present in a scene,
            // we need to determine where to start playing this specific animation
            LateUpdateAnimation(_animator.Client, clipName, wrapMode);
        }

        // Otherwise, default to just playing the clip
        _animator.Client.Play(clipName);
    }

    /// <summary>
    /// Update the animation for the given animator with the given clip name and wrap mode. This assumes that we need
    /// to replicate animation behaviour for a late update.
    /// </summary>
    /// <param name="animator">The sprite animator to update.</param>
    /// <param name="clipName">The name of the animation clip.</param>
    /// <param name="wrapMode">The wrap mode for the animation.</param>
    private void LateUpdateAnimation(
        tk2dSpriteAnimator animator, 
        string clipName, 
        tk2dSpriteAnimationClip.WrapMode wrapMode
    ) {
        if (wrapMode == tk2dSpriteAnimationClip.WrapMode.Loop) {
            animator.Play(clipName);
            return;
        }

        var clip = animator.GetClipByName(clipName);
        
        Logger.Debug($"Entity ({Id}, {Type}) LateUpdateAnimation: {clip.name}, {wrapMode}");

        if (wrapMode == tk2dSpriteAnimationClip.WrapMode.LoopSection) {
            // The clip loops in a specific section in the frames, so we start playing
            // it from the start of that section
            animator.PlayFromFrame(clipName, clip.loopStart);
            return;
        }

        if (wrapMode == tk2dSpriteAnimationClip.WrapMode.Once ||
            wrapMode == tk2dSpriteAnimationClip.WrapMode.Single) {
            // Since the clip was played once, it stops on the last frame,
            // so we emulate that by only "playing" the last frame of the clip
            var clipLength = clip.frames.Length;
            animator.PlayFromFrame(clipName, clipLength - 1);

            // Logger.Info(
            // $"  Played animation: {clipName}, {clipLength - 1} on {_animator.Client.name}, {_animator.Client.GetHashCode()}");
        }
    }

    /// <summary>
    /// Updates whether the game object for the client entity is active.
    /// </summary>
    /// <param name="active">The new value for active.</param>
    public void UpdateIsActive(bool active) {
        if (active && _health?.IsTerminal == true) return;
        if (Object.Client != null) {
            Logger.Info($"Entity '{Object.Client.name}' received active: {active}");
            Object.Client.SetActive(active);
        } else {
            Logger.Warn($"Entity ({Id}, {Type}) could not update active, because client object is null");
        }
    }

    /// <summary>
    /// Updates generic data for the client entity.
    /// </summary>
    /// <param name="entityNetworkData">A list of data to update the client entity with.</param>
    /// <param name="alreadyInSceneUpdate">Whether this data is from an already in scene update.</param>
    public void UpdateData(List<EntityNetworkData> entityNetworkData, bool alreadyInSceneUpdate, bool loadingHistory) {
        foreach (var data in entityNetworkData) {
            if (data.Type == EntityComponentType.PooledTrail) {
                if (_isControlled && _trail != null && !alreadyInSceneUpdate && !loadingHistory &&
                    _trail.Receive(data, _netClient.UpdateManager.Room.Lease) is { } shot)
                    PooledEffect?.Invoke(Id, shot);
                continue;
            }
            if (data.Type == EntityComponentType.DetachedFlight) {
                if (_isControlled) _flight?.Apply(data, alreadyInSceneUpdate);
                continue;
            }
            if (data.Type == EntityComponentType.Fsm) {
                PlayMakerFSM fsm;
                byte stateIndex;
                byte actionIndex;

                if (_fsms.Client.Count > 1) {
                    // Do a check on the length of the data
                    if (data.Packet.Length < 3) {
                        continue;
                    }

                    var fsmIndex = data.Packet.ReadByte();
                    fsm = _fsms.Client[fsmIndex];

                    stateIndex = data.Packet.ReadByte();
                    actionIndex = data.Packet.ReadByte();
                } else {
                    // Do a check on the length of the data
                    if (data.Packet.Length < 2) {
                        continue;
                    }

                    fsm = _fsms.Client[0];

                    stateIndex = data.Packet.ReadByte();
                    actionIndex = data.Packet.ReadByte();
                }

                var state = fsm.FsmStates[stateIndex];
                var action = state.Actions[actionIndex];
                
                Logger.Info($"Received entity network data for FSM: {fsm.Fsm.Name}, {state.Name}, {actionIndex} ({action.GetType()})");

                // State/variables, activation, health and protection arrive as absolute components.
                // Historical action cues are absent from a cold baseline. Replaying them here
                // would run all the missed attacks on the first playable frame.
                if (loadingHistory) {
                    if (IsFinalBossDeath(action)) BossDeathDelivered?.Invoke(_isControlled);
                    continue;
                }
                // HKMP relays the throne's RegainControl call but not its
                // preceding local pause release. Only the actual challenger
                // ran Take Control. Never release a bystander's dialogue.
                if (Type == EntityType.MantisThrone && state.Name == "Regain Control" &&
                    action is global::HutongGames.PlayMaker.Actions.CallMethodProper call &&
                    call.methodName.Value == nameof(HeroController.RegainControl) &&
                    Object.Host.transform.parent.Find("Challenge Prompt") is { } prompt &&
                    prompt.gameObject.LocateMyFSM("Challenge Start")?.ActiveStateName == "Send Challenge") {
                    foreach (var step in state.Actions)
                        if (step is global::HutongGames.PlayMaker.Actions.SetPlayerDataBool { Enabled: true } release &&
                            release.boolName.Value == nameof(PlayerData.disablePause) && !release.value.Value)
                            release.OnEnter();
                }
                if (Type == EntityType.Markoth && fsm.FsmName == "Shield Attack" && state.Name == "Init") continue;
                if (Type is EntityType.Radiance or EntityType.AbsoluteRadiance && BossDecisions != null &&
                    state.Name is "Final Impact" or "Knight Pull" or "Knight Break Antic") continue;
                // Ordeal's draw is GetRandomChild on the original waiting
                // group. Returning a puppet there creates a second lottery
                // entry which can never accept SPAWN after a transfer.
                if (action is global::HutongGames.PlayMaker.Actions.SetParent parent &&
                    parent.parent.Value && parent.parent.Value.name is "Dormant Warriors" or "Extra Zotes" &&
                    parent.parent.Value.scene.name == BossRoster.Ordeal) continue;
                if (_flight?.DeferRetirement(action) == true) continue;
                if (RestoreNativeActions && NativeWaitSnapshot.StateBoundSender(action)) {
                    var send = (global::HutongGames.PlayMaker.Actions.SendEventByName)action;
                    if (!alreadyInSceneUpdate) send.Fsm.Event(send.eventTarget, send.sendEvent.Value);
                } else {
                    EntityFsmActions.ApplyNetworkDataFromAction(data, action);
                }
                OnNativeEffect(data, action, "apply");

                continue;
            }

            if (_components.TryGetValue(data.Type, out var component)) {
                component.Update(data, alreadyInSceneUpdate);
            }
        }
    }

    /// <summary>
    /// Update the FSMs of the host entity to prepare for host transfer or disconnects.
    /// </summary>
    /// <param name="hostFsmData">Dictionary mapping FSM index to data.</param>
    public void UpdateHostFsmData(Dictionary<byte, EntityHostFsmData> hostFsmData) {
        foreach (var fsmPair in hostFsmData) {
            var fsmIndex = fsmPair.Key;
            var data = fsmPair.Value;

            if (_fsms.Host.Count <= fsmIndex) {
                Logger.Warn($"Tried to update host FSM data for unknown FSM index: {fsmIndex}");
                continue;
            }

            var hostFsm = _fsms.Host[fsmIndex];
            if (LocalTrialFsm(hostFsm)) continue;
            var snapshot = _fsmSnapshots[fsmIndex];

            var clock = Launch != null && hostFsm.FsmName == TargetFsm ? Launch : snapshot.Waits;
            var currentClock = !data.Types.Contains(EntityHostFsmData.Type.Waits) || clock.Accept(data);
            if (currentClock && data.Types.Contains(EntityHostFsmData.Type.State)) {
                var states = hostFsm.FsmStates;
                if (states.Length <= data.CurrentState) {
                    Logger.Warn($"Tried to update host FSM state for unknown state index: {data.CurrentState}");
                } else {
                    var stateName = states[data.CurrentState].Name;
                    
                    var changed = stateName != snapshot.CurrentState;
                    snapshot.CurrentState = stateName;
                    if (_isControlled && changed) RestorePoolSlot(_fsms.Client[fsmIndex], stateName);
                    if (_isControlled && _trialClient != null && hostFsm.FsmName == "Battle Control" &&
                        data.Types.Contains(EntityHostFsmData.Type.Waits))
                        _trialClient.Resume(stateName, snapshot.Waits);
                    if (_isControlled && hostFsm.FsmName == TargetFsm) Lift?.Follow(stateName);
                    
                    // Also propagate this state change to the EntityFsmActions class with the client FSM for the
                    // same index
                    if (changed || !data.Types.Contains(EntityHostFsmData.Type.Waits))
                        EntityFsmActions.RegisterStateChange(_fsms.Client[fsmIndex].Fsm, stateName);
                }
            }

            if (currentClock && snapshot.HasExtraInts && data.Types.Contains(EntityHostFsmData.Type.Ints)) {
                for (var i = hostFsm.FsmVariables.IntVariables.Length; i < snapshot.Ints.Length; i++)
                    if (data.Ints.TryGetValue((byte)i, out var value)) snapshot.Ints[i] = value;
            }
            var fsms = new[] { hostFsm, _fsms.Client[fsmIndex] };

            void CondUpdateVars<TFsm, TBase>(
                EntityHostFsmData.Type type,
                Dictionary<byte, TBase> dataDict,
                TFsm[] fsmVarArray,
                Action<byte, TFsm, TBase> setValueAction
            ) {
                if ((NegotiatedBossPart || snapshot.HasExtraInts) && type == EntityHostFsmData.Type.Ints && !currentClock) return;
                if (data.Types.Contains(type)) {
                    foreach (var pair in dataDict) {
                        if (fsmVarArray.Length <= pair.Key) {
                            if (snapshot.HasExtraInts && type == EntityHostFsmData.Type.Ints && pair.Key < snapshot.Ints.Length) continue;
                            Logger.Warn($"Tried to update host FSM var ({typeof(TBase)}) for unknown index: {pair.Key}");
                        } else {
                            setValueAction.Invoke(pair.Key, fsmVarArray[pair.Key], pair.Value);
                        }
                    }
                }
            }

            foreach (var fsm in fsms) {
                CondUpdateVars(
                    EntityHostFsmData.Type.Floats,
                    data.Floats,
                    fsm.FsmVariables.FloatVariables,
                    (index, fsmVar, value) => {
                        fsmVar.Value = value;
                        snapshot.Floats[index] = value;
                    }
                );
                CondUpdateVars(
                    EntityHostFsmData.Type.Ints,
                    data.Ints,
                    fsm.FsmVariables.IntVariables,
                    (index, fsmVar, value) => {
                        fsmVar.Value = value;
                        snapshot.Ints[index] = value;
                    }
                );
                CondUpdateVars(
                    EntityHostFsmData.Type.Bools,
                    data.Bools,
                    fsm.FsmVariables.BoolVariables,
                    (index, fsmVar, value) => {
                        fsmVar.Value = value;
                        snapshot.Bools[index] = value;
                    }
                );
                CondUpdateVars(
                    EntityHostFsmData.Type.Strings,
                    data.Strings,
                    fsm.FsmVariables.StringVariables,
                    (index, fsmVar, value) => {
                        fsmVar.Value = value;
                        snapshot.Strings[index] = value;
                    }
                );
                CondUpdateVars(
                    EntityHostFsmData.Type.Vector2s,
                    data.Vec2s,
                    fsm.FsmVariables.Vector2Variables,
                    (index, fsmVar, value) => {
                        fsmVar.Value = (UnityEngine.Vector2) value;
                        snapshot.Vector2s[index] = (UnityEngine.Vector2) value;
                    }
                );
                CondUpdateVars(
                    EntityHostFsmData.Type.Vector3s,
                    data.Vec3s,
                    fsm.FsmVariables.Vector3Variables,
                    (index, fsmVar, value) => {
                        fsmVar.Value = (Vector3) value;
                        snapshot.Vector3s[index] = (Vector3) value;
                    }
                );
            }
        }
    }

    private void RetireReplicaActions() {
        foreach (var component in _fsms.Client) {
            // A destroyed Unity wrapper still owns its managed PlayMaker
            // machine. Its getter reattaches Owner, which OnDestroy cleared.
            if (component is null) continue;
            var fsm = component.Fsm;
            if (!component) fsm.Owner = null;
            EntityFsmActions.RegisterStateChange(fsm, null);
        }
    }

    /// <summary>
    /// Destroys the entity.
    /// </summary>
    public void Destroy() {
        RetireReplicaFollowers();
        RetireReplicaActions();
        foreach (var type in _hookedTypes) FsmActionHooks.Unregister(type, OnActionEntered);
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdate;
        Unbind(_animator.Host);
        Unbind(_animator.Client);
        Unbind(Object.Host);
        Unbind(Object.Client);

        foreach (var component in _components.Values.Distinct()) {
            component.Destroy();
        }
    }

    /// <summary>
    /// Get the list of client FSMs.
    /// </summary>
    /// <returns>A list containing the client FSM instances.</returns>
    public List<PlayMakerFSM> GetClientFsms() {
        return _fsms.Client;
    }
}
