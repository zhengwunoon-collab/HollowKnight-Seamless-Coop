using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Entity.Action;
using Hkmp.Game.Client.Entity.Component;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using HutongGames.PlayMaker.Actions;
using Modding;
using UnityEngine;
using UnityEngine.SceneManagement;
using FindGameObject = On.HutongGames.PlayMaker.Actions.FindGameObject;
using GetDistance = On.HutongGames.PlayMaker.Actions.GetDistance;
using Logger = Hkmp.Logging.Logger;
using Object = UnityEngine.Object;

namespace Hkmp.Game.Client.Entity;

/// <summary>
/// Manager class that handles entity creation, updating, networking and destruction.
/// </summary>
internal class EntityManager {
    /// <summary>
    /// The net client for networking.
    /// </summary>
    private readonly NetClient _netClient;

    /// <summary>
    /// Dictionary mapping entity IDs to their respective entity instances.
    /// </summary>
    private readonly Dictionary<ushort, Entity> _entities;
    internal readonly Dictionary<Object, Entity> HookOwners = new();
    private readonly PooledTrail.Capture _trails;
    internal bool HasLiveActor(ushort id) => _entities.TryGetValue(id, out var entity) &&
        entity.Health != null && !entity.Health.IsTerminal;


    /// <summary>
    /// Whether the scene host is determined for this scene locally.
    /// </summary>
    public bool IsSceneHostDetermined { get; private set; }

    /// <summary>
    /// Whether the client user is the scene host.
    /// </summary>
    public bool IsSceneHost { get; private set; }

    /// <summary>
    /// Queue of entity updates that have not been applied yet because of a missing entity.
    /// Usually this occurs because the entities are loaded later than the updates are received when the local player
    /// enters a new scene.
    /// </summary>
    private readonly Queue<(BaseEntityUpdate Update, bool AlreadyInScene, bool LoadingHistory)> _receivedUpdates;
    private bool _applyingReceivedUpdates;
    private bool _registeredDuringReplay;

    private readonly PlayerManager _playerManager;
    internal IEnumerable<ClientPlayerData> Players => _playerManager.Players;
    private readonly OrdinaryTargets _targets;
    internal BossSpectator Boss { get; }
    internal ushort LocalPeer { get; set; }
    internal bool CanFightMyla(ushort peer) => _playerManager.CanFightMyla(peer);
    internal RoomStamp LocalRoom => _netClient.UpdateManager.Room;
    internal uint LocalVisit => LocalRoom.Visit;
    internal int LocalRtt => _netClient.UpdateManager.AverageRtt;
    internal readonly HazardSync Hazards = new();
    internal OrdinaryArena Arena { get; private set; }
    private readonly OrdinarySpawns _spawns = new();
    private readonly BenchSeating _benchSeating = new();
    internal BenchSeating Seat => _benchSeating;
    internal void NoteBlock(string action, MoveBlock reason) =>
        _netClient.UpdateManager.TraceSession(action, room: LocalRoom, context: " reason=" + reason);
    private PartnerSpiderBench _spiderBench;
    internal PartnerStorySeat StorySeat { get; private set; }
    private bool _restBurst;
    private BoxCollider2D _activeRegion;
    private float _nextWakeCheck;

    internal SharedShades Shades { get; }
    internal StoryChoice Decisions { get; }

    public EntityManager(NetClient netClient, PlayerManager playerManager, Hkmp.Menu.Keybinds keybinds) {
        _netClient = netClient;
        _playerManager = playerManager;
        var players = playerManager.Players;
        Shades = new SharedShades(netClient, this, players);
        Decisions = new StoryChoice(netClient, this);
        Boss = new BossSpectator(netClient, players, () => LocalPeer, () => Arena, keybinds) { Party = Shades.Gifts };
        _targets = new OrdinaryTargets(this, players);
        _entities = new Dictionary<ushort, Entity>();
        _trails = new PooledTrail.Capture(HookOwners);
        _receivedUpdates = new Queue<(BaseEntityUpdate, bool, bool)>();
    }

    /// <summary>
    /// Initialize the entity manager by initializing the processor and action hooks.
    /// </summary>
    public void Initialize() {
        EntityProcessor.Initialize(_entities, _netClient, _targets, Boss, this);
        // Hook before native TakeDamage is first compiled. Revive.InstallHooks (MIT).
        On.HeroController.Die += Boss.HeroDie;
    }

    /// <summary>
    /// Register the hooks for entity-related operations.
    /// </summary>
    public void RegisterHooks() {
        Shades.Register();
        OwnedContacts.Register(_netClient.UpdateManager);
        _targets.Register();
        ObservationClient.Instance?.Partners.AttachDialogue();
        IL.HeroController.Update += PartnerTools.FilterSignalLook;
        On.GameManager.PlayerDead += Boss.PlayerDead;
        On.GameManager.AwardAchievement += Boss.AwardAchievement;
        On.GameManager.CheckAllAchievements += Boss.CheckAllAchievements;
        On.BossSceneController.EndSceneDelayed += Boss.EndGodhome;
        On.HealthManager.Start += HealthManagerComponent.StartChallenge;
        On.PersistentBoolItem.Start += OnEnemyItemStart;
        On.ScuttlerControl.Hit += OnScuttlerHit;
        On.HealthCocoon.OnTriggerEnter2D += OnCocoonHit;
        ModHooks.BeforePlayerDeadHook += Boss.StopWatching;
        On.CameraController.LockToArea += Boss.LockToArea;
        On.HutongGames.PlayMaker.FsmState.OnEnter += OnBenchState;
        On.HutongGames.PlayMaker.Actions.ActivateAllChildren.OnEnter += OnWarriorActivation;
        MonoBehaviourUtil.Instance.OnUpdateEvent += UpdateBenchSeating;
        On.GameManager.ResetSemiPersistentItems += OnNativeReset;
        EntityFsmActions.ResolveKnight = _targets.TryHero;
        MonoBehaviourUtil.Instance.OnUpdateEvent += UpdateArena;
        Entity.PooledEffect += OnPooledEffect;
        Entity.BossDeathDelivered += Boss.Finish;
        On.ObjectPool.CreatePool += PreparePool;
        On.ObjectPool.Recycle_GameObject += OnRecycle;
        On.tk2dSpriteAnimator.Play_tk2dSpriteAnimationClip_float_float += OnAnimationPlayed;
        On.ObjectPool.Spawn_GameObject_Transform_Vector3_Quaternion += Boss.PoolSpawn;
        On.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPoolOverTimeV2.OnUpdate += Boss.TrailUpdate;
        IL.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPoolOverTime.OnUpdate += _trails.AfterSpawn;
        On.HutongGames.PlayMaker.Actions.SendEventByName.OnEnter += OnArenaBroadcast;
        On.HutongGames.PlayMaker.Fsm.ProcessEvent += OnGateEvent;
        On.HutongGames.PlayMaker.Actions.Trigger2dEvent.DoTriggerEnter2D += OnNativeTrigger;
        On.HutongGames.PlayMaker.Actions.ActivateGameObject.DoActivateGameObject += OnArenaCamera;
        FsmActionHooks.RegisterHooks();
        NativeWaitSnapshot.Register();
        MusicComponent.RegisterHooks();
        On.NailSlash.OnTriggerEnter2D += BreakableShot.Contact;
        On.FSMActivator.ActivateStaggered += OnNativeWake;
        MonoBehaviourUtil.Instance.OnUpdateEvent += WakeNearbyEntities;
        GetDistance.DoGetDistance += GetCameraWakeDistance;
        
        EntityFsmActions.EntitySpawnEvent += OnGameObjectSpawned;
        UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChanged;
        
        FindGameObject.Find += OnFindGameObject;
    }

    /// <summary>
    /// Deregister the hooks for entity-related operations.
    /// </summary>
    public void DeregisterHooks() {
        Boss.CancelReturn();
        Boss.Bars.Clear();
        Shades.Unregister();
        OwnedContacts.Deregister();
        On.GameManager.PlayerDead -= Boss.PlayerDead;
        On.GameManager.AwardAchievement -= Boss.AwardAchievement;
        On.GameManager.CheckAllAchievements -= Boss.CheckAllAchievements;
        Boss.ForgetDefeats();
        On.BossSceneController.EndSceneDelayed -= Boss.EndGodhome;
        On.HealthManager.Start -= HealthManagerComponent.StartChallenge;
        On.PersistentBoolItem.Start -= OnEnemyItemStart;
        On.ScuttlerControl.Hit -= OnScuttlerHit;
        On.HealthCocoon.OnTriggerEnter2D -= OnCocoonHit;
        ModHooks.BeforePlayerDeadHook -= Boss.StopWatching;
        On.CameraController.LockToArea -= Boss.LockToArea;
        _targets.Deregister();
        IL.HeroController.Update -= PartnerTools.FilterSignalLook;
        ObservationClient.Instance?.Partners.DetachDialogue();
        On.HutongGames.PlayMaker.FsmState.OnEnter -= OnBenchState;
        On.HutongGames.PlayMaker.Actions.ActivateAllChildren.OnEnter -= OnWarriorActivation;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= UpdateBenchSeating;
        TramWaits.Update(null);
        _benchSeating.CentreAndClear();
        On.GameManager.ResetSemiPersistentItems -= OnNativeReset;
        EntityFsmActions.ResolveKnight = null;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= UpdateArena;
        Entity.PooledEffect -= OnPooledEffect;
        Entity.BossDeathDelivered -= Boss.Finish;
        On.ObjectPool.CreatePool -= PreparePool;
        On.ObjectPool.Recycle_GameObject -= OnRecycle;
        On.tk2dSpriteAnimator.Play_tk2dSpriteAnimationClip_float_float -= OnAnimationPlayed;
        On.ObjectPool.Spawn_GameObject_Transform_Vector3_Quaternion -= Boss.PoolSpawn;
        On.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPoolOverTimeV2.OnUpdate -= Boss.TrailUpdate;
        IL.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPoolOverTime.OnUpdate -= _trails.AfterSpawn;
        On.HutongGames.PlayMaker.Actions.SendEventByName.OnEnter -= OnArenaBroadcast;
        On.HutongGames.PlayMaker.Fsm.ProcessEvent -= OnGateEvent;
        On.HutongGames.PlayMaker.Actions.Trigger2dEvent.DoTriggerEnter2D -= OnNativeTrigger;
        On.HutongGames.PlayMaker.Actions.ActivateGameObject.DoActivateGameObject -= OnArenaCamera;
        FsmActionHooks.DeregisterHooks();
        NativeWaitSnapshot.Deregister();
        MusicComponent.DeregisterHooks();
        On.NailSlash.OnTriggerEnter2D -= BreakableShot.Contact;
        On.FSMActivator.ActivateStaggered -= OnNativeWake;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= WakeNearbyEntities;
        GetDistance.DoGetDistance -= GetCameraWakeDistance;
        
        EntityFsmActions.EntitySpawnEvent -= OnGameObjectSpawned;
        UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChanged;
        
        FindGameObject.Find -= OnFindGameObject;

        ClearEntities();
    }

    private void OnWarriorActivation(On.HutongGames.PlayMaker.Actions.ActivateAllChildren.orig_OnEnter orig,
        HutongGames.PlayMaker.Actions.ActivateAllChildren action) {
        if (!Boss.WarriorActivation(action, IsSceneHost)) orig(action);
    }

    // HKMultiplayerMOD FsmStateSync, MIT. The Knight owning this local
    // conversation can lose its target to another player's rescue.
    private PlayMakerFSM _activeDreamDialogue;

    private void TrackDreamDialogue(HutongGames.PlayMaker.Fsm fsm, string toState) {
        if (fsm.Name != "npc_dream_dialogue") {
            return;
        }

        if (toState == "Take Control") {
            _activeDreamDialogue = fsm.FsmComponent;
        } else if (toState is "Relinquish Control" or "Idle" && _activeDreamDialogue == fsm.FsmComponent) {
            _activeDreamDialogue = null;
        }
    }

    // HKMultiplayerMOD FsmStateSync (MIT). Only the FSM losing its
    // presentation owns the corresponding box and the Knight's control.
    internal static void CancelDialoguePage() {
        var dialogueText = HutongGames.PlayMaker.FsmVariables.GlobalVariables.FindFsmGameObject("DialogueText")?.Value;
        var pageControl = dialogueText != null ? PlayMakerFSM.FindFsmOnGameObject(dialogueText, "Dialogue Page Control") : null;
        if (pageControl != null) {
            pageControl.SendEvent("CONVO CANCEL");
        }
    }

    private void CheckInterruptedDreamDialogue() {
        if (ReferenceEquals(_activeDreamDialogue, null)) {
            return;
        }

        if (_activeDreamDialogue != null && _activeDreamDialogue.isActiveAndEnabled) {
            return;
        }

        _activeDreamDialogue = null;
        var gm = global::GameManager.instance;
        if (gm == null || gm.IsInSceneTransition) {
            return;
        }

        CancelDialoguePage();

        var dialogueManager = HutongGames.PlayMaker.FsmVariables.GlobalVariables.FindFsmGameObject("DialogueManager")?.Value;
        var boxOpenDream = dialogueManager != null ? PlayMakerFSM.FindFsmOnGameObject(dialogueManager, "Box Open Dream") : null;
        if (boxOpenDream != null && boxOpenDream.ActiveStateName == "Box Up") {
            boxOpenDream.SendEvent("BOX DOWN DREAM");
        }

        PlayMakerFSM.BroadcastEvent("DREAM AREA DISABLE");
        PlayMakerFSM.BroadcastEvent("DREAM DIALOGUE END");

        var hero = HeroController.instance;
        if (hero != null) {
            var dreamNail = PlayMakerFSM.FindFsmOnGameObject(hero.gameObject, "Dream Nail");
            var dreamConvo = dreamNail?.FsmVariables.FindFsmBool("Dream Convo");
            if (dreamConvo != null) {
                dreamConvo.Value = false;
            }

            if (!hero.cState.dead && PlayerData.instance is { health: > 0 } pd) {
                pd.disablePause = false;
                hero.RegainControl();
                hero.StartAnimationControl();
            }
        }
    }

    private void OnBenchState(On.HutongGames.PlayMaker.FsmState.orig_OnEnter orig, HutongGames.PlayMaker.FsmState state) {
        if (state.Name == "Pause" && state.Fsm.Name == "Emerge" &&
            state.Fsm.GameObject.scene.name == PartnerData.ClothRoom && state.Fsm.GameObject.name == "Cloth NPC 1")
            ObservationClient.Instance?.Partners.ClothEmerged(state.Fsm.FsmComponent);
        if (state.Name == "Charm?" && state.Fsm.Name == "Shiny Control")
            Shades.Purchase.PrepareReturn(state.Fsm.FsmComponent);
        if (state.Name == "Get King" && state.Fsm.Name == "Shiny Control" &&
            state.Fsm.GameObject.scene.name == "White_Palace_09" && PlayerData.instance.royalCharmState is 2 or 3 or 4) {
            // A matched Palace half is not a Palace clear. Preserve the native
            // bench, receipt and ending here. Msg Control's King switch handles
            // only state 0 or 1 and would otherwise wait forever for a duplicate.
            foreach (var action in state.Actions) {
                if (action is CreateObject or SetFsmBool) action.Enabled = false;
            }
            var next = state.Transitions.First(t => t.EventName == "FINISHED");
            next.ToState = "Hero Up";
            next.ToFsmState = state.Fsm.GetState("Hero Up");
        }
        if (state.Name == "Offer Type" && Shades.Purchase.FinishOffer(state.Fsm.FsmComponent)) return;
        if (state.Name is "Spark 2" or "Take Control" or "Yes" or "Box Up" && Decisions.Intercept(state)) return;
        if (TramWaits.Intercept(state)) return;
        TramWaits.Enter(state);
        TrackDreamDialogue(state.Fsm, state.Name);
        if (state.Name == "Box Up" && state.Fsm.Name is "Box Open" or "Box Open YN" or "Box Open Dream" &&
            state.Fsm.GameObject.name == "DialogueManager")
            ObservationClient.Instance?.Partners.NoteOpenBox(state.Fsm.FsmComponent);
        if (state.Name == "Init" && state.Fsm.Name is "Initial Scene" or "Conversation Control" &&
            ObservationClient.Instance?.Partners is { } partners) {
            var actor = state.Fsm.GameObject;
            if (state.Fsm.Name == "Initial Scene" && actor.scene.name == BossRoster.Tent && actor.name == "Grimm Scene")
                partners.Tent = state.Fsm.FsmComponent;
            if (state.Fsm.Name == "Conversation Control" && actor.scene.name == ShadeRoster.RitualRoom &&
                actor.name == "Jiji NPC") partners.WatchRitual(state.Fsm.FsmComponent);
        }
        if (state.Name == "Open Window" && state.Fsm.Name == "shop_control" && state.Fsm.GameObject.name == "Shop Menu")
            ConversationSubtitle.Shop = state.Fsm.FsmComponent;
        if (state.Name == "Init" && state.Fsm.Name == "Msg Control" &&
            state.Fsm.GameObject.name.StartsWith("UI Msg Get ", System.StringComparison.Ordinal))
            ConversationSubtitle.ItemCard = state.Fsm.GameObject;
        if (state.Name == "Ready" && state.Fsm.Name == "Conversation Control") Boss.WarriorStart(state.Fsm);
        if (state.Fsm.Name == "Bench Control") _benchSeating.EnterState(state);
        if (state.Name != "Rest Burst" || state.Fsm.Name != "Bench Control") {
            orig(state);
            return;
        }
        _restBurst = true;
        try { orig(state); } finally { _restBurst = false; }
    }

    private void UpdateBenchSeating() {
        TramWaits.Update(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        _spiderBench?.Update(Players);
        StorySeat?.Update(LocalPeer, Players);
        _benchSeating.Update(LocalPeer, Players);
        if (Shades.Gifts.Match is { } match) match.Resting = _benchSeating.Resting;
    }

    private void OnNativeReset(On.GameManager.orig_ResetSemiPersistentItems orig, global::GameManager game) {
        orig(game);
        if (!_restBurst || !_netClient.IsConnected) return;
        _restBurst = false;
        _netClient.UpdateManager.CommitRest();
    }

    internal void ApplySpawns(SpawnBaseline baseline, bool initial) {
        var updates = _netClient.UpdateManager;
        var previous = updates.SpawnLives;
        // A reliable rest broadcast can be overtaken by its successor.
        if (!initial && previous.Any(p => p.Value.Epoch > (baseline.Lives.TryGetValue(p.Key, out var life) ? life.Epoch : 0))) return;
        updates.SpawnLives = baseline.Lives;
        foreach (var pair in baseline.Lives) {
            var id = pair.Key;
            if (!_spawns.Has(id)) continue;
            previous.TryGetValue(id, out var before);
            if (!pair.Value.Dead && pair.Value.Epoch > 0 && (initial || pair.Value.Epoch > before.Epoch)) {
                _spawns.ClearNativeDeath(id);
            }
            if (initial && pair.Value.Hp > 0 && _entities.TryGetValue(id, out var wounded)) wounded.RestoreLivingHp(pair.Value.Hp, pair.Value.Progress);
            var suppress = initial && pair.Value.Dead;
            var refresh = !initial && pair.Value.Epoch > before.Epoch;
            if (!suppress && !refresh) continue;
            if (_entities.TryGetValue(id, out var old)) {
                if (refresh && !pair.Value.Dead && old.RestoreLivingHp(_spawns.FullHp(id))) {
                    // A living actor keeps its native simulation, but the
                    // refreshed epoch needs a new snapshot for late entrants.
                    if (IsSceneHost) old.Health.InitializeHost();
                    continue;
                }
                RetireActor(old);
            }
            Logger.Info($"[T18] scene={UnityEngine.SceneManagement.SceneManager.GetActiveScene().name} id={id} epoch={pair.Value.Epoch} suppressed={pair.Value.Dead}");
            if (pair.Value.Dead) continue;
            var objToSpawn = _spawns.Materialize(id);
            var fresh = new EntityProcessor { GameObject = objToSpawn, SpawnedId = id }.Process();
            foreach (var entity in fresh.Entities) {
                if (IsSceneHost) entity.InitializeHost();
                else entity.InitializeClient();
            }
        }
        if (!initial) CheckReceivedUpdates();
    }

    private void RetireActor(Entity actor) {
        _targets.Unbind(actor);
        actor.Destroy();
        foreach (var obj in new[] { actor.Object.Host, actor.Object.Client }) {
            if (!obj) continue;
            obj.SetActive(false);
            Object.Destroy(obj);
        }
        _entities.Remove(actor.Id);
    }

    internal void RestoreWaitingBattle(PersistentItemKey key) {
        if (!_netClient.UpdateManager.BossRetry || !Boss.RestoreWaitingBattle(key)) return;
        foreach (var id in Boss.Members) {
            EntityProcessor.LocalSlots.Add(id);
            if (_entities.TryGetValue(id, out var actor)) RetireActor(actor);
        }
        Boss.Members.Clear();
    }

    private bool AwaitIncarnation(BaseEntityUpdate update, bool baseline, bool loadingHistory = false) {
        if (update.Id < OrdinarySpawnCatalog.Authored) return false;
        _netClient.UpdateManager.SpawnLives.TryGetValue(update.Id, out var life);
        if (update.Epoch > life.Epoch) _receivedUpdates.Enqueue((update, baseline, loadingHistory));
        return update.Epoch != life.Epoch || (life.Dead && !_entities.ContainsKey(update.Id));
    }

    private void UpdateArena() {
        CheckInterruptedDreamDialogue();
        ObservationClient.Instance?.Publish(Players, this);
        Boss.UpdateWatch();
        if (!IsSceneHostDetermined) return;
        Arena?.RetireClearedWaves(_entities);
        var inFinale = Boss.LocalEpilogue;
        Boss.Update(IsSceneHost);
        if (!inFinale && Boss.LocalEpilogue) Boss.ReleaseFinale(_entities, _targets, IsSceneHost);
        Arena?.Update(Players, IsSceneHost, _netClient.UpdateManager);
        if (IsSceneHost) _targets.RefreshBindings();
    }

    internal void ForgetParticipant(ushort id) => Arena?.Leave(id);
    private void OnPooledEffect(ushort id, GameObject shot) {
        Arena?.TrackShot(id, shot);
        Boss.TrackShot(id, shot);
    }
    // Native CreatePool builds every existing sprite too. Unloading a previous scene can
    // leave destroyed entries in the inactive list (observed on trial Geo and dream actors).
    private void PreparePool(On.ObjectPool.orig_CreatePool orig, GameObject prefab, int size, bool initialise) {
        if (prefab && _netClient.IsConnected) {
            var bank = ReflectionHelper.GetField<ObjectPool, Dictionary<GameObject, List<GameObject>>>(
                ObjectPool.instance, "pooledObjects");
            if (bank.TryGetValue(prefab, out var pool)) pool.RemoveAll(item => !item);
        }
        orig(prefab, size, initialise);
    }

    private void OnAnimationPlayed(On.tk2dSpriteAnimator.orig_Play_tk2dSpriteAnimationClip_float_float orig,
        tk2dSpriteAnimator self, tk2dSpriteAnimationClip clip, float start, float fps) {
        if (HookOwners.TryGetValue(self, out var actor)) actor.OnAnimationPlayed(orig, self, clip, start, fps);
        else orig(self, clip, start, fps);
    }

    private void OnRecycle(On.ObjectPool.orig_Recycle_GameObject orig, GameObject shot) {
        if (shot && HookOwners.TryGetValue(shot, out var actor) && shot == actor.Object.Client) return;
        Boss.Recycled(shot);
        Arena?.Recycled(shot);
        orig(shot);
    }
    internal void RetryArena(EncounterProgress progress, bool host) {
        if (_netClient.UpdateManager.BossRetry && BossRoster.SupportsAdmission(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name))
            Boss.Restart(progress, _entities, _targets, host);
        else Arena?.Restart(progress, _entities, _targets, host);
    }

    private void OnNativeTrigger(On.HutongGames.PlayMaker.Actions.Trigger2dEvent.orig_DoTriggerEnter2D orig,
        Trigger2dEvent action, Collider2D body) {
        if (!Boss.LocalIntroTrigger(action, body)) return;
        if (action.Fsm.Name == "Initial Scene" &&
            ObservationClient.Instance?.Partners.WatchingIntroduction(action) == true) return;

        // Adapt HKMultiplayerMOD FsmStateSync.IsStruckQuestObject (MIT).
        // Keep shared switches. A witnessed strike isn't a personal pickup
        // or the witness's own deed in a later conversation.
        // M15. The cliff choice is a child trigger, before the parent Kill
        // FSM awards the achievement and saves. Only the owner can choose.
        var cliffChoice = action.Fsm.Name == "Hit Detect" &&
                          action.Owner.transform.parent is { name: "Nailsmith Cliff NPC" };
        if ((cliffChoice || action.sendEvent?.Name == "NAIL HIT" && action.Fsm.Name == "Control") &&
            action.collideTag?.Value is "Nail Attack" or "Hero Spell" &&
            body.CompareTag(action.collideTag.Value) && _playerManager.FindRemoteAttacker(body.transform).HasValue) {
            if (cliffChoice) return;
            if (action.collideTag.Value == "Nail Attack" &&
                action.Fsm.States.Any(state => state.Actions.Any(step => step is SetPlayerDataInt write &&
                    write.intName?.Value is "quakeLevel" or "fireballLevel" or "screamLevel"))) return;

            // Hit also plays native movement, sound and shake. Mask only
            // the personal writer during this trigger, not the reaction.
            var credit = action.Fsm.States.FirstOrDefault(state => state.Name == "Hit")?.Actions
                .OfType<SetPlayerDataBool>().FirstOrDefault(write =>
                    write.Enabled && write.boolName?.Value == nameof(PlayerData.bigCatHitTail));
            if (credit != null) {
                credit.Enabled = false;
                try {
                    orig(action, body);
                } finally {
                    credit.Enabled = true;
                }
                return;
            }
        }

        orig(action, body);
    }

    // The Spa is a personal rest opportunity. The remote nail and spell
    // colliders must not spend it on the way to another player's bench.
    private void OnCocoonHit(On.HealthCocoon.orig_OnTriggerEnter2D orig, HealthCocoon self, Collider2D other) {
        if (self.gameObject.scene.name == SaveDataMapping.SpaCocoon.SceneName &&
            _playerManager.FindRemoteAttacker(other.transform).HasValue) return;
        orig(self, other);
    }

    // HKMultiplayerMOD E14 / BreakableSync: ordinary cocoons break together.
    // Lifeseeds are native personal drops. A remote swing has a real hitbox
    // here and would otherwise run Heal and journal credit for the witness.
    private void OnScuttlerHit(On.ScuttlerControl.orig_Hit orig, ScuttlerControl self, HitInstance hit) {
        if (self.healthScuttler && hit.Source && _playerManager.FindRemoteAttacker(hit.Source.transform).HasValue)
            return;

        orig(self, hit);
    }

    private void OnEnemyItemStart(On.PersistentBoolItem.orig_Start orig, PersistentBoolItem item) {
        if (_spawns.AmbiguousDeath(item) || Arena?.KeepArenaRestartable(item) == true) return;
        orig(item);
        if (!item || !item.gameObject.activeInHierarchy || item.semiPersistent ||
            item.gameObject.scene.name != "Crossroads_10_boss_defeated" ||
            !item.TryGetComponent<HealthManager>(out var body)) return;
        var key = new PersistentItemKey { SceneName = SaveDataMapping.PrayerRoom, Id = item.GetId() };
        if (!SaveDataMapping.IsMaggot(key)) return;
        // A remote slash cannot spend an opportunity on a body which is
        // already gone for the attacker. Live deaths use WitnessMaggots.
        EntityProcessor.PersonalTargets.Add(body);
        var index = SaveDataMapping.Instance.PersistentBoolIndices[key];
        body.OnDeath += () => {
            if (LocalRoom.Lease == 0) return;
            _netClient.UpdateManager.AddRoomCommand(new EncounterProgress {
                Room = LocalRoom, State = SaveDataMapping.PrayerSlug, Revision = 1,
                Retired = [index], Activated = _witnessingMaggot
            });
        };
    }

    private bool _witnessingMaggot;

    // Use the original one-HP body and its native Journal callback. Re-entry
    // has no live signal and a previously collected body no longer exists.
    internal void WitnessMaggots(ushort[] retired) {
        foreach (var index in retired) {
            if (!SaveDataMapping.Instance.PersistentBoolIndices.TryGetValue(index, out var key) ||
                !SaveDataMapping.IsMaggot(key) || SaveDataMapping.BattleCleared(key)) continue;
            var target = GameObject.Find(key.Id);
            if (!target || target.scene.name != "Crossroads_10_boss_defeated" ||
                !target.TryGetComponent<HealthManager>(out var body) || body.isDead) continue;
            _witnessingMaggot = true;
            try {
                body.Die(null, AttackTypes.Nail, true);
            } finally {
                _witnessingMaggot = false;
            }
        }
    }

    // The attacking Revek is one room entity. Only the conversation and
    // final Dream Nail belong to the local character. A late replay can
    // retire the idle actor, but must never initiate or restart the chase.
    internal void PresentGlade(bool alarm) {
        var guard = _entities.Values.FirstOrDefault(e => e.Type == EntityType.Revek);
        if (alarm) {
            if (IsSceneHost) {
                var control = guard?.Object.Host.LocateMyFSM("Control");
                if (control && control.ActiveStateName is "Dejected" or "Killed")
                    control.SetState("Dormant");
            }
            PlayMakerFSM.BroadcastEvent(SaveDataMapping.GladeAlarm);
        } else if (guard?.RevekAttacking() != true) {
            // Only the simulator runs None Remaining?. Use the local receipt
            // set for the follower's native conversation.
            if (PlayerData.instance.hasDreamNail && SaveDataMapping.Instance.GladeCleared())
                PlayMakerFSM.BroadcastEvent("REVEK DEJECTED");
            return;
        }

        // Remove is visit-only, unlike Kill. The native broadcast ignores
        // this actor when the local player can already absorb the guard.
        var idle = GameObject.Find(SaveDataMapping.GladeGuard)?.LocateMyFSM("ghost_npc_death");
        if (idle && idle.ActiveStateName == "Idle") idle.SetState("Remove");
    }

    private void OnArenaBroadcast(On.HutongGames.PlayMaker.Actions.SendEventByName.orig_OnEnter orig, SendEventByName action) {
        if (Boss.IntroWake(action) || Boss.DeferClose(action) || Boss.LocalTrialEvent(action, IsSceneHost)) return;
        if (Arena == null) orig(action);
        else Arena.SendClose(orig, action);
        if (action.sendEvent.Value == "DREAM WAKE" && action.Fsm.Name == "Dream Return" &&
            action.State.Name == "Get Up") {
            Boss.DeliverDreamWake();
            // Prostrate normally owns animation through Get Up. If the door
            // reclaimed it, Idle can replace Prostrate Rise before its native
            // FINISHED event. Keep the wake, Save and Regain Control intact.
            var hero = HeroController.instance;
            if (hero && action.Fsm.GameObject == hero.gameObject && action.Fsm.ActiveState == action.State)
                hero.StopAnimationControl();
        }
        // A late entrant can find the key on the permanent corpse even
        // while the first party is still behind the hatch. Only the host
        // can release it, after terminal health and an actual personal claim.
        if (action.sendEvent.Value == "SHINY PICKED UP" && action.Fsm.Name == "Shiny Control" &&
            action.Fsm.GameObject.scene.name == OrdinaryArenaScenes.LurkerRoom && PlayerData.instance.gotLurkerKey)
            _netClient.UpdateManager.AddRoomCommand(new EncounterProgress {
                Room = _netClient.UpdateManager.Room, State = action.sendEvent.Value, Activated = true, Revision = 1
            });
        if (action.sendEvent.Value == SaveDataMapping.GladeAlarm && action.Fsm.Name == "ghost_npc_death") {
            var ghost = action.Fsm.GameObject;
            var map = SaveDataMapping.Instance;
            // All 26 spirits signal Impact before native Kill. Joni isn't
            // active at scene initialization. Keep one personal writer and
            // let PlayerDataIntAdd alone decide the Essence balance.
            var key = new PersistentItemKey { SceneName = ghost.scene.name, Id = ghost.name };
            if (action.State.Name == "Impact" && map.PersistentBoolIndices.TryGetValue(key, out var index) &&
                map.EssenceGhosts.Contains(index)) _netClient.UpdateManager.SetSaveUpdate(index, [1]);

            // An assault still wakes just the Glade attacker. A witness
            // never runs Impact or receives this Knight's removal.
            if (ghost.scene.name == SaveDataMapping.Glade && !map.GladeCleared())
                _netClient.UpdateManager.AddRoomCommand(new EncounterProgress {
                    Room = LocalRoom, State = SaveDataMapping.GladeAlarm, Revision = 1
                });
        }
        Boss.RememberBattleStart(action, _entities.Values);
        Boss.SanctumSignal(action, IsSceneHost);
        if (Boss.HornetSignal(action, IsSceneHost))
            foreach (var id in Boss.Members)
                if (_entities.TryGetValue(id, out var entity)) entity.RetireDetachedParts(false);
    }

    // HKMultiplayerMOD FsmStateSync.DissipateUnstartedXeroSword, MIT.
    private static bool DissipateUnstartedXeroSword(HutongGames.PlayMaker.Fsm fsm, HutongGames.PlayMaker.FsmEvent fsmEvent) {
        if (fsm.Started || fsmEvent == null || fsmEvent.Name != "GHOST DEAD" || fsm.Name != "xero_nail") {
            return false;
        }

        var owner = fsm.GameObject;
        if (owner == null) {
            return false;
        }

        var renderer = owner.GetComponent<MeshRenderer>();
        if (renderer != null) {
            renderer.enabled = false;
        }

        var collider = owner.GetComponent<PolygonCollider2D>();
        if (collider != null) {
            collider.enabled = false;
        }

        var idle = owner.transform.Find("Idle Pt");
        var particles = idle != null ? idle.GetComponent<ParticleSystem>() : null;
        if (particles != null) {
            particles.Stop();
        }

        return true;
    }

    private void OnGateEvent(On.HutongGames.PlayMaker.Fsm.orig_ProcessEvent orig, HutongGames.PlayMaker.Fsm fsm,
        HutongGames.PlayMaker.FsmEvent evt, HutongGames.PlayMaker.FsmEventData data) {
        if (evt?.Name == "FINISHED" && TramWaits.DeferStation(fsm)) return;
        if (!IsSceneHost && Boss.ReplicaOrdealEvent(fsm, evt?.Name)) return;
        if (evt?.Name == "GHOST DEAD" && DissipateUnstartedXeroSword(fsm, evt)) return;
        if (evt == null || !Boss.DeferGate(fsm, evt, data) && Arena?.DeferGate(fsm, evt) != true) orig(fsm, evt, data);
    }

    private void OnArenaCamera(On.HutongGames.PlayMaker.Actions.ActivateGameObject.orig_DoActivateGameObject orig,
        ActivateGameObject action) {
        var target = action.Fsm.GetOwnerDefaultTarget(action.gameObject);
        if (target && HookOwners.TryGetValue(target, out var actor) && actor.DeferActivation(target, action.activate.Value)) return;
        // A mirrored summon may play its entrance. Only the simulator
        // releases the AI. HKMP already activates the synchronized body.
        if (!IsSceneHost && action.Fsm.Name == "summon" && action.activate.Value &&
            Arena?.Retry.IsPreparedSummon(action.Fsm.GameObject.transform) == true) return;
        if (Arena?.DeferCamera(action) != true && !Boss.DeferEntryPlatform(action) &&
            (IsSceneHost || !Boss.LocalMimic(action))) orig(action);
    }

    // Unity cancels a partially run wake when the provisional host is hidden.
    // Give the same native iterator to the chosen host before running its first step.
    private IEnumerator OnNativeWake(On.FSMActivator.orig_ActivateStaggered orig, FSMActivator activator) {
        var wake = orig(activator);
        if (!IsSceneHostDetermined) {
            foreach (var entity in _entities.Values) {
                if (entity.WakeActivator != activator) continue;
                entity.PendingWake ??= wake;
                return Array.Empty<object>().GetEnumerator();
            }
        }
        return wake;
    }

    // Adapted from HKMultiplayerMOD EnemySync.UpdateActivators (MIT). Only the room
    // authority wakes the native enemy. The remote Knight supplies the region center.
    private void WakeNearbyEntities() {
        if (!IsSceneHostDetermined || !IsSceneHost || Time.unscaledTime < _nextWakeCheck) return;
        _nextWakeCheck = Time.unscaledTime + 0.25f;
        _targets.RefireWakeRegions();
        foreach (var player in Players) {
            if (!player.AliveInScene || !player.PlayerContainer) continue;
            if (!_activeRegion) {
                var region = Object.FindObjectOfType<ActiveRegion>();
                if (!region || !region.TryGetComponent(out _activeRegion)) return;
            }
            var bounds = _activeRegion.bounds;
            var center = player.PlayerContainer.transform.position;
            foreach (var enemy in _entities.Values) {
                var activator = enemy.WakeActivator;
                if (!activator || !activator.isActiveAndEnabled) continue;
                var offset = activator.transform.position - center;
                if (Mathf.Abs(offset.x) <= bounds.extents.x && Mathf.Abs(offset.y) <= bounds.extents.y &&
                    !ReflectionHelper.GetField<FSMActivator, bool>(activator, "activated")) {
                    activator.Activate();
                }
            }
        }
    }

    // After the camera region enables the FSM, Initialise separately compares its
    // distance to the main camera before choosing a flight direction.
    private void GetCameraWakeDistance(GetDistance.orig_DoGetDistance orig,
        HutongGames.PlayMaker.Actions.GetDistance action) {
        orig(action);
        if (!IsSceneHostDetermined || !IsSceneHost || !action.target.Value) return;
        if (action.target.Name == "Hero") {
            _targets.IncludeWakeDistance(action);
            return;
        }
        if (!action.target.Value.CompareTag("MainCamera") || !EntityInitializer.IsInitState(action.State.Name)) return;
        var owner = action.Fsm.GameObject;
        // Galien's summoned blades also use the native Initialise camera
        // distance but have no FSMActivator. Keep the native limit and
        // depth, including when only a partner is close to the blade.
        if (!_entities.Values.Any(entity => entity.Object.Host == owner &&
            (entity.OrdinaryTarget || entity.WakeActivator || entity.Type == EntityType.GalienMiniScythe))) return;
        var position = owner.transform.position;
        var cameraDepth = action.target.Value.transform.position.z;
        foreach (var player in Players) {
            if (!player.AliveInScene || !player.PlayerContainer) continue;
            var center = player.PlayerContainer.transform.position;
            center.z = cameraDepth;
            action.storeResult.Value = Mathf.Min(action.storeResult.Value, Vector3.Distance(position, center));
        }
    }

    /// <summary>
    /// Initializes the entity manager if we are the scene host.
    /// </summary>
    public void InitializeSceneHost() {
        Logger.Info($"[Seamless Phase0] scene={UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}; " +
                    $"role=host; registeredEntities={_entities.Count}");

        IsSceneHost = true;

        Arena?.Update(Players, true, _netClient.UpdateManager);
        foreach (var entity in _entities.Values) {
            entity.InitializeHost();
        }
        
        IsSceneHostDetermined = true;
        
        CheckReceivedUpdates();
    }

    /// <summary>
    /// Initializes the entity manager if we are a scene client.
    /// </summary>
    public void InitializeSceneClient() {
        Logger.Info($"[Seamless Phase0] scene={UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}; " +
                    $"role=client; registeredEntities={_entities.Count}");

        IsSceneHost = false;

        foreach (var entity in _entities.Values) {
            entity.InitializeClient();
        }
        
        IsSceneHostDetermined = true;
        
        CheckReceivedUpdates();
    }

    /// <summary>
    /// Updates the entity manager if we become the scene host.
    /// </summary>
    public void BecomeSceneHost() {
        Logger.Info($"[Seamless Phase0] scene={UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}; " +
                    $"role=becoming-host; registeredEntities={_entities.Count}");

        IsSceneHost = true;
        // Wave groups must be live before PlayMaker restores their children. A group
        // activated afterwards would put an already fighting mage back to sleep.
        Boss.PreparePromotion(_entities, _targets);
        var trial = Boss.TrialController;
        // Restored FSMs can synchronously register projectiles. EntityProcessor
        // already initializes those as hosts. Only promote the incoming replicas.
        var replicas = _entities.Values.ToArray();
        Arena?.RestoreReleasedChildren(_entities);
        if (trial != null) _targets.Promote(trial);
        foreach (var entity in replicas) {
            if (entity != trial) _targets.Promote(entity);
        }
        // Both native bodies must be active before restoring their pair.
        foreach (var entity in replicas) {
            if (entity.SpawnOwner != null) entity.RestoreSpawnOwner();
        }
        Boss.PromoteOrdeal(replicas);
        Boss.ResumeRadianceRise();
        _targets.QueuePromotedSensors();
        Logger.Info($"[Seamless Phase1] scene={UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}; " +
                    $"role=promoted; registeredEntities={_entities.Count}");
    }

    // HKMP pre-instantiates authored Ooma corpses during scene discovery. For a
    // summoned Ooma reserve the following slot in the same spawn on both peers.
    // The corpse stays dormant until native death and creates the actual homing core.
    private void BindSpawnedCorpse(Entity body) {
        var effects = body.Object.Host.GetComponent<EnemyDeathEffects>();
        effects.PreInstantiate();
        var corpse = ReflectionHelper.GetField<EnemyDeathEffects, GameObject>(effects, "corpse");
        var child = new EntityProcessor {
            GameObject = corpse,
            SpawnedId = (ushort)(body.Id + 1)
        }.Process();
        if (!child.Success) return;
        if (IsSceneHost) child.Entities[0].InitializeHost();
        else child.Entities[0].InitializeClient();
    }

    // The native Init chain stores the spawn, briefly parents it and reads
    // the owner back before detaching. Keep both references on late entry so
    // promotion can resume the current orbit without a second harmful prefab.
    private void BindOrbit(GameObject owner, GameObject orbit) {
        var attack = owner.LocateMyFSM("Shield Attack");
        var create = attack.GetFirstAction<CreateObject>("Init");
        // HKMultiplayerMOD EnemySync.OnSpawn (MIT). A cold native start may already
        // have detached a shield before admission. Retire only this creator's unowned copy.
        var own = create.storeObject.Value;
        if (own && own != orbit && own.scene == owner.scene && !own.transform.IsChildOf(owner.transform) &&
            !_entities.Values.Any(entity => entity.Object.Host == own || entity.Object.Client == own)) {
            own.SetActive(false);
            Object.Destroy(own);
        }
        create.storeObject.Value = orbit;
        create.Enabled = false;
        attack.GetFirstAction<SetParent>("Init").Enabled = false;
        var source = orbit.LocateMyFSM("Control").GetFirstAction<GetParent>("Init");
        source.storeResult.Value = owner;
        source.Enabled = false;
    }

    /// <summary>
    /// Spawn an entity with the given ID and type, that was spawned from the given entity type.
    /// </summary>
    /// <param name="id">The ID of the entity.</param>
    /// <param name="spawningType">The type of the entity that spawned the new entity.</param>
    /// <param name="spawnedType">The type of the spawned entity.</param>
    public void SpawnEntity(ushort id, EntityType spawningType, EntityType spawnedType, bool arenaMember) {
        Logger.Info($"Trying to spawn entity with ID {id} with types: {spawningType}, {spawnedType}");

        // If an entity with the new ID already exists, we return
        if (_entities.ContainsKey(id)) {
            Logger.Info($"  Entity with ID {id} already exists, assuming it has been spawned by action");
            return;
        }

        // Both mage phases have a spinner. Registration order differs,
        // and only the HS Orb event recipient rotates the summoned set.
        GameObject spinner = null;
        if (spawningType == EntityType.SoulMasterOrbSpinner) {
            var mage = _entities.Values.FirstOrDefault(e =>
                e.Type is EntityType.SoulMaster or EntityType.SoulTyrant)?.Object.Host;
            if (mage) {
                var send = mage.LocateMyFSM("Mage Lord").GetFirstAction<SendEventByName>("HS Orb");
                spinner = send.Fsm.GetOwnerDefaultTarget(send.eventTarget.gameObject);
            }
        }
        var spawningEntity = _entities.Values.FirstOrDefault(
            e => e.Type == spawningType && (!spinner || e.Object.Host == spinner)
        );

        // Jars only store the simulator's selection. Its prefab and health
        // bindings belong to the Collector in this scene, even on late join.
        var source = spawningType == EntityType.CollectorJar
            ? _entities.Values.FirstOrDefault(e => e.Type == EntityType.TheCollector)
            : spawningEntity;
        if (spawningEntity == null || source == null) {
            Logger.Warn("Could not find entity with same type for spawning");
            return;
        }

        var spawnedObject = EntitySpawner.SpawnEntityGameObject(
            spawningType,
            spawnedType,
            spawningEntity.Object.Client,
            source.GetClientFsms()
        );
        if (!spawnedObject) return;

        var processor = new EntityProcessor {
            GameObject = spawnedObject,
            EncounterSpawn = arenaMember,
            IsSceneHost = IsSceneHost,
            IsSceneHostDetermined = IsSceneHostDetermined,
            LateLoad = true,
            SpawnedId = id
        }.Process();

        if (!processor.Success) {
            Logger.Warn($"Could not process game object of spawned entity: {spawnedObject.name}");
        } else {
            if (spawningType == EntityType.JellyfishSpawner && spawnedType == EntityType.Ooma)
                BindSpawnedCorpse(processor.Entities[0]);
            // All three InfectedBalloon factories run EnemyPusherIgnore
            // immediately after spawning from their unique scene owner.
            if (spawnedType == EntityType.InfectedBalloon || (spinner && spawnedType == EntityType.SoulOrb))
                processor.Entities[0].SpawnOwner = spawningEntity.Object;
            if (spinner && spawnedType == EntityType.SoulOrb)
                processor.Entities[0].Launch = new NativeWaitSnapshot();
            if (spawnedType == EntityType.MarkothShield) {
                var shield = processor.Entities[0].Object;
                BindOrbit(spawningEntity.Object.Host, shield.Host);
                BindOrbit(spawningEntity.Object.Client, shield.Client);
            }
            if (arenaMember) foreach (var entity in processor.Entities) Arena?.AddSpawn(entity);
            CheckReceivedUpdates();
        }
    }
    
    /// <summary>
    /// Method for handling received entity updates.
    /// </summary>
    /// <param name="entityUpdate">The entity update to handle.</param>
    /// <param name="alreadyInSceneUpdate">Whether this is the update from the already in scene packet.</param>
    public bool HandleEntityUpdate(EntityUpdate entityUpdate, bool alreadyInSceneUpdate = false) {
        if (EntityProcessor.LocalSlots.Contains(entityUpdate.Id)) return true;
        if (AwaitIncarnation(entityUpdate, alreadyInSceneUpdate)) return false;
        if (IsSceneHost && !ShadeHistory(entityUpdate.Id, alreadyInSceneUpdate)) {
            return true;
        }

        if (!_entities.TryGetValue(entityUpdate.Id, out var entity) || !IsSceneHostDetermined) {
            if (IsSceneHostDetermined) {
                Logger.Debug($"Could not find entity ({entityUpdate.Id}) to apply update for; storing update for now");
            } else {
                Logger.Debug("Scene host is not determined yet to apply update; storing update for now");
            }

            _receivedUpdates.Enqueue((entityUpdate, alreadyInSceneUpdate, false));
            
            return false;
        }

        if (Boss.Finished(entity.Type)) {
            if (!alreadyInSceneUpdate) Boss.FollowLanding(entityUpdate);
            return true;
        }
        if (entity.Positions.Accept(entityUpdate)) {
            entity.UpdatePosition(entityUpdate.Position);
        }

        if (entityUpdate.UpdateTypes.Contains(EntityUpdateType.Scale)) {
            entity.UpdateScale(entityUpdate.Scale);
        }
            
        if (entityUpdate.UpdateTypes.Contains(EntityUpdateType.Animation)) {
            entity.UpdateAnimation(
                entityUpdate.AnimationId, 
                (tk2dSpriteAnimationClip.WrapMode) entityUpdate.AnimationWrapMode,
                alreadyInSceneUpdate
            );
        }

        return true;
    }

    /// <summary>
    /// Method for handling received reliable entity updates.
    /// </summary>
    /// <param name="entityUpdate">The reliable entity update to handle.</param>
    /// <param name="alreadyInSceneUpdate">Whether this is the update from the already in scene packet.</param>
    public bool HandleReliableEntityUpdate(ReliableEntityUpdate entityUpdate, bool alreadyInSceneUpdate = false, bool loadingHistory = false) {
        if (EntityProcessor.LocalSlots.Contains(entityUpdate.Id)) return true;
        if (AwaitIncarnation(entityUpdate, alreadyInSceneUpdate, loadingHistory)) return false;
        if (!_entities.TryGetValue(entityUpdate.Id, out var entity) || !IsSceneHostDetermined) {
            if (IsSceneHostDetermined) {
                Logger.Debug($"Could not find entity ({entityUpdate.Id}) to apply update for; storing update for now");
            } else {
                Logger.Debug("Scene host is not determined yet to apply update; storing update for now");
            }
            
            _receivedUpdates.Enqueue((entityUpdate, alreadyInSceneUpdate, loadingHistory));

            return false;
        }

        if (Boss.Finished(entity.Type)) return true;
        // Check if we are not the scene host for processing this data, active state and host FSM data should only
        // be applied if we not the scene host, while data type below should always be applied
        if (!IsSceneHost || ShadeHistory(entityUpdate.Id, alreadyInSceneUpdate)) {
            if (entityUpdate.UpdateTypes.Contains(EntityUpdateType.Target)) {
                var target = entityUpdate.Target;
                // Bootstrap revalidates the same selection against current room membership.
                if (target.Revision > entity.Target.Revision ||
                    alreadyInSceneUpdate && target.Revision == entity.Target.Revision) entity.Target = target;
            }
            if (entityUpdate.UpdateTypes.Contains(EntityUpdateType.Active)) {
                entity.UpdateIsActive(entityUpdate.IsActive);
            }
            
            if (entityUpdate.UpdateTypes.Contains(EntityUpdateType.HostFsm)) {
                entity.UpdateHostFsmData(entityUpdate.HostFsmData);
            }
        }

        if (entityUpdate.UpdateTypes.Contains(EntityUpdateType.Data)) {
            entity.UpdateData(entityUpdate.GenericData, alreadyInSceneUpdate, loadingHistory);
        }

        return true;
    }

    /// <summary>
    /// Callback method for when a game object is spawned from an existing entity.
    /// </summary>
    /// <param name="details">The entity spawn details containing how the entity was spawned.</param>
    /// <returns>Whether an entity was registered from this spawn.</returns>
    private bool OnGameObjectSpawned(EntitySpawnDetails details) {
        var existing = _entities.Values.FirstOrDefault(entity => entity.Object.Host == details.GameObject);
        if (existing != null) {
            // Pool reuse keeps the entity and revision, not its old launch.
            if (details.Action != null) existing.Launch?.BindLaunch(details.Action, details.GameObject);
            Logger.Debug("Spawned object was already a registered entity");
            return true;
        }

        var arenaMember = Arena?.OwnsEmitter(details.Action?.Fsm.GameObject ?? details.Emitter) == true;
        var processor = new EntityProcessor {
            GameObject = details.GameObject,
            EncounterSpawn = arenaMember,
            IsSceneHost = IsSceneHost,
            IsSceneHostDetermined = IsSceneHostDetermined,
            LateLoad = true
        }.Process();

        if (!processor.Success) {
            return false;
        }

        if (!IsSceneHost) {
            Logger.Warn("Game object was spawned while not scene host, this shouldn't happen");
            return false;
        }
        
        string spawningObjectName;
        EntityType spawningType;
        var topLevelEntity = processor.Entities[0];

        if (details.Type == EntitySpawnType.FsmAction) {
            spawningObjectName = details.Action.Fsm.GameObject.name;
            if (EntityRegistry.TryGetEntry(details.Action.Fsm.GameObject, out var entry)) {
                spawningType = entry.Type;
            } else {
                Logger.Warn("Could not find registry entry for spawning type of object");
                return false;
            }
        } else if (details.Type == EntitySpawnType.EnemySpawnerComponent) {
            spawningObjectName = "Vengefly Summon";
            spawningType = EntityType.VengeflySummon;
        } else if (details.Type == EntitySpawnType.SpawnJarComponent) {
            spawningObjectName = "Spawn Jar";
            spawningType = EntityType.CollectorJar;
        } else {
            Logger.Error($"Invalid EntitySpawnDetails type: {details.Type}");
            return false;
        }

        Logger.Info(
            $"Notifying server of entity ({spawningObjectName}, {spawningType}) spawning entity ({details.GameObject.name}, {topLevelEntity.Type}) with ID {topLevelEntity.Id}");
        if (arenaMember) foreach (var entity in processor.Entities) Arena.AddSpawn(entity);
        if (spawningType == EntityType.SoulMasterOrbSpinner && topLevelEntity.Type == EntityType.SoulOrb) {
            topLevelEntity.Launch = new NativeWaitSnapshot();
            topLevelEntity.Launch.BindLaunch(details.Action, details.GameObject);
        }
        if (spawningType == EntityType.JellyfishSpawner && topLevelEntity.Type == EntityType.Ooma)
            BindSpawnedCorpse(topLevelEntity);
        _netClient.UpdateManager.SetEntitySpawn(
            topLevelEntity.Id, 
            spawningType, 
            topLevelEntity.Type, arenaMember
        );

        return true;
    }

    /// <summary>Queued updates for unresolved entities belong to the previous bootstrap.</summary>
    public void DiscardPendingUpdates() => _receivedUpdates.Clear();

    /// <summary>Apply queued updates as their entities become available.</summary>
    internal void CheckReceivedUpdates() {
        if (!IsSceneHostDetermined) {
            return;
        }
        // Applying an FSM update can synchronously register the child that an earlier item needs.
        if (_applyingReceivedUpdates) {
            _registeredDuringReplay = true;
            return;
        }
        _applyingReceivedUpdates = true;
        try {
            do {
                _registeredDuringReplay = false;
                for (var remaining = _receivedUpdates.Count; remaining > 0 && _receivedUpdates.Count > 0; remaining--) {
                    var pending = _receivedUpdates.Dequeue();
                    if (EntityProcessor.LocalSlots.Contains(pending.Update.Id)) continue;
                    if (pending.Update.Id >= OrdinarySpawnCatalog.Authored && _netClient.UpdateManager.SpawnLives.TryGetValue(pending.Update.Id, out var life) &&
                        (pending.Update.Epoch < life.Epoch || (life.Dead && pending.Update.Epoch == life.Epoch && !_entities.ContainsKey(pending.Update.Id)))) continue;
                    if (!_entities.ContainsKey(pending.Update.Id)) {
                        _receivedUpdates.Enqueue(pending);
                    } else if (pending.Update is EntityUpdate movement) {
                        HandleEntityUpdate(movement, pending.AlreadyInScene);
                    } else if (pending.Update is ReliableEntityUpdate state) {
                        HandleReliableEntityUpdate(state, pending.AlreadyInScene, pending.LoadingHistory);
                    }
                }
            } while (_registeredDuringReplay && IsSceneHostDetermined);
        } finally {
            _applyingReceivedUpdates = false;
        }
    }

    /// <summary>
    /// Callback method for when the scene changes. Will clear existing entities and start checking for
    /// new entities.
    /// </summary>
    /// <param name="oldScene">The old scene.</param>
    /// <param name="newScene">The new scene.</param>
    private void OnSceneChanged(Scene oldScene, Scene newScene) {
        Logger.Info("Scene changed, clearing registered entities");
            
        ClearEntities();

        if (!_netClient.IsConnected) {
            return;
        }

        IsSceneHostDetermined = false;
        IsSceneHost = false;
        _playerManager.MinerVisitors = Array.Empty<ushort>();
        // When the main room unloads first Unity briefly promotes its
        // additive scene. Its actors (including active tweens) already had
        // their slots, and this is not a new gameplay visit.
        if (newScene.name == oldScene.name + "_boss") return;
        if (newScene.name == "Deepnest_Spider_Town" && GameObject.Find("RestBench Spider") is { } trap)
            _spiderBench = new PartnerSpiderBench(trap);
        if (newScene.name == "Crossroads_50" && GameObject.Find("Quirrel Lakeside") is { } lake &&
            lake.transform.Find("Sit Region/Knight Sit") is { } seat)
            StorySeat = new PartnerStorySeat(seat.GetComponent<MeshRenderer>());
        Arena = OrdinaryArena.Bind(newScene);
        if (newScene.name is Finale.Core or Finale.Dream) Boss.BindFinale(newScene);
        if (BossRoster.Godhome(newScene.name)) Boss.BindGodhome(newScene);
        if (BossRoster.DreamRematch(newScene.name)) Boss.BindDream(newScene);
        if (newScene.name == BossRoster.Nightmare) Boss.BindTroupe(newScene.name, newScene);
        _spawns.Capture(newScene, Arena);
        if (newScene.name == BossRoster.VesselRoom || BossRoster.NativeBattle(newScene.name)) Boss.BindSingle(newScene.name, newScene);
        if (newScene.name == BossRoster.EnragedRoom) Boss.BindGuardian(newScene);
        if (BossRoster.Trial(newScene.name)) Boss.CaptureTrial(newScene);
        FindEntitiesInScene(newScene, false);
        if (BossRoster.Trial(newScene.name)) Boss.BindTrial(newScene, _entities.Values);
        Boss.BindRematch(_entities, newScene);
        Arena?.Retry.Bind(_entities);
        
        // Since we have tried finding entities in the scene, we also check whether there are un-applied updates for
        // those entities
        CheckReceivedUpdates();
    }

    /// <summary>
    /// Clears all the registered entities, and resets static components.
    /// </summary>
    internal void RetireShade(Entity entity) {
        _targets.Unbind(entity);
        _entities.Remove(entity.Id);
        entity.Destroy();
        if (entity.Object.Host) Object.Destroy(entity.Object.Host);
        if (entity.Object.Client) Object.Destroy(entity.Object.Client);
    }

    // When an arriving Knight takes over an occupied room, the baseline
    // precedes the roster which creates the actual Shade. Keep its movement
    // and health together until that same generation can be promoted.
    private bool ShadeHistory(ushort id, bool baseline) =>
        baseline && _netClient.ShadeRecovery && ShadeRoster.Contains(id);

    internal bool InheritShade(ushort id) => IsSceneHost &&
        _receivedUpdates.Any(p => p.AlreadyInScene && p.Update.Id == id);

    internal void PromoteShade(Entity entity) {
        entity.InitializeClient();
        CheckReceivedUpdates();
        _targets.Promote(entity);
    }

    internal void ApplyShades(ShadeRoster roster) {
        Shades.Apply(roster);
        CheckReceivedUpdates();
    }

    private void ClearEntities() {
        Hazards.Clear();
        _activeDreamDialogue = null;
        Shades.LeaveRoom();
        KnightCombat.Instance.LeaveRoom();
        Boss.Clear();
        _spiderBench?.Clear();
        _spiderBench = null;
        StorySeat?.Clear();
        StorySeat = null;
        _spawns.Clear();
        Arena?.Dispose();
        Arena = null;
        _targets.Clear();
        foreach (var entity in _entities.Values) {
            entity.Destroy();
        }

        // Clear the list of entities and the queue of received updates that have not been applied yet
        _entities.Clear();
        HookOwners.Clear();
        _receivedUpdates.Clear();
        
        MusicComponent.ClearInstance();
    }

    /// <summary>
    /// Callback method for when a scene is loaded.
    /// </summary>
    /// <param name="scene">The scene that is loaded.</param>
    /// <param name="mode">The load scene mode.</param>
    private void OnSceneLoaded(Scene scene, LoadSceneMode mode) {
        var currentSceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        // Use the native subscene contract. A distinct exit may share the
        // prefix (Ruins1_31 → Ruins1_31b) and will register on activeSceneChanged.
        if (mode != LoadSceneMode.Additive || scene.name == currentSceneName ||
            global::GameManager.GetBaseSceneName(scene.name) != currentSceneName) {
            return;
        }

        Logger.Info($"Additional scene loaded ({scene.name}), looking for entities");

        Boss.Bind(currentSceneName, scene);
        FindEntitiesInScene(scene, true);
        Boss.BindMembers(scene, _entities.Values);

        // Since we have tried finding entities in the scene, we also check whether there are un-applied updates for
        // those entities
        CheckReceivedUpdates();
    }

    /// <summary>
    /// Find entities to register in the given scene.
    /// </summary>
    /// <param name="scene">The scene to find entities in.</param>
    /// <param name="lateLoad">Whether this scene was loaded late.</param>
    private void FindEntitiesInScene(Scene scene, bool lateLoad) {
        Hazards.Scan(scene);
        // Find all EnemyDeathEffects components
        var objectsToCheck = Object.FindObjectsOfType<EnemyDeathEffects>()
            // Filter out EnemyDeathEffects components not in the current scene
            .Where(e => e.gameObject.scene == scene)
            // Project each death effect to their GameObject and the corpse of the pre-instantiated EnemyDeathEffects
            // component
            .SelectMany(enemyDeathEffects => {
                try {
                    enemyDeathEffects.PreInstantiate();
                } catch (Exception) {
                    // If we get an exception it might not be possible to pre-instantiate the enemy death effects
                    // This can happen when the object uses a PersonalObjectPool, which can't be pre-instantiated
                    // this early, so we return only the original gameobject
                    return new[] { enemyDeathEffects.gameObject };
                }

                var corpse = ReflectionHelper.GetField<EnemyDeathEffects, GameObject>(
                    enemyDeathEffects, 
                    "corpse"
                );

                return new[] { enemyDeathEffects.gameObject, corpse };
            })
            // Concatenate all GameObjects for PlayMakerFSM components in the current scene, and check whether it is the
            // FSM for a Colosseum Cage, in which case we pre-instantiate the enemy inside and concatenate it as well
            .Concat(Object.FindObjectsOfType<PlayMakerFSM>(true)
                .Where(fsm => fsm.gameObject.scene == scene && !_spawns.IsTemplate(fsm.gameObject) && !Boss.IsTemplate(fsm.gameObject) && Arena?.Retry.IsTemplate(fsm.gameObject) != true)
                .SelectMany(fsm => {
                    var name = fsm.name;
                    if (!name.StartsWith("Colosseum Cage Small") &&
                        !name.StartsWith("Colosseum Cage Large") &&
                        !name.StartsWith("Colosseum Cage Zote")) {
                        return new[] { fsm.gameObject };
                    }
                
                    if (!fsm.Fsm.Name.Equals("Spawn") &&
                        !fsm.Fsm.Name.Equals("Control")
                    ) {
                        return new[] { fsm.gameObject };
                    }
                    
                    var createdObject = PrepareCage(fsm);
                    if (!createdObject) return new[] { fsm.gameObject };
                    Boss.BindTrialCage(fsm, createdObject);
                    return new[] { fsm.gameObject, createdObject }.Concat(createdObject
                        .GetComponentsInChildren<HealthManager>(true).Select(enemy => enemy.gameObject)).ToArray();
                })
            )
            // Project each GameObject into its children including itself
            .SelectMany(obj => obj == null ? Array.Empty<GameObject>() : obj.GetChildren().Prepend(obj))
            // Concatenate all GameObjects for Climber components (Tiktiks)
            .Concat(Object.FindObjectsOfType<Climber>(true).Select(climber => climber.gameObject))
            // Concatenate all GameObjects for Walker components (Amblooms)
            .Concat(Object.FindObjectsOfType<Walker>(true).Select(walker => walker.gameObject))
            // Concatenate all GameObjects for BigCentipede components (Garpedes)
            .Concat(Object.FindObjectsOfType<BigCentipede>(true).Select(centipede => centipede.gameObject))
            // Concatenate all GameObjects for CameraLockArea components
            .Concat(Object.FindObjectsOfType<CameraLockArea>(true).Select(cameraLockArea => cameraLockArea.gameObject))
            // Concatenate all GameObjects for FlipPlatform components
            .Concat(Object.FindObjectsOfType<FlipPlatform>(true).Select(flipPlatform => flipPlatform.gameObject))
            // Concatenate all GameObjects for DreamPlatform components
            .Concat(Object.FindObjectsOfType<DreamPlatform>(true).Select(dreamPlatform => dreamPlatform.gameObject))
            // Filter out GameObjects not in the current scene
            .Where(obj => obj.scene == scene && !_spawns.IsTemplate(obj) && !Boss.IsTemplate(obj) && Arena?.Retry.IsTemplate(obj) != true && Arena?.OwnsCamera(obj) != true)
            .Distinct();

        var replacements = lateLoad ? Boss.ReplacementSlots(scene) : null;
        var clearedBattle = _netClient.UpdateManager.BossRetry &&
            SaveDataMapping.BattleCleared(SaveDataMapping.BattleKey(global::GameManager.GetBaseSceneName(scene.name)));
        foreach (var obj in objectsToCheck) {
            new EntityProcessor {
                GameObject = obj,
                IsSceneHost = IsSceneHost,
                IsSceneHostDetermined = IsSceneHostDetermined,
                SpawnedId = _spawns.Binding(obj),
                ReplacementIds = replacements,
                ClearedBattle = clearedBattle,
                LateLoad = lateLoad
            }.Process();
        }
    }

    internal static GameObject PrepareCage(PlayMakerFSM fsm, GameObject battle = null) {
        var createAction = fsm.GetFirstAction<CreateObject>(battle ? fsm.Fsm.StartState : "Init");
        if (!createAction.Enabled) return createAction.storeObject.Value;
        EntityFsmActions.ApplyNetworkDataFromAction(null, createAction);

        createAction.Enabled = false;

        var createdObject = createAction.storeObject.Value;
        if (createdObject == null) {
            return null;
        }

        var fsmTransform = fsm.gameObject.transform;

        createdObject.transform.position = fsmTransform.position;
        createdObject.transform.rotation = Quaternion.Euler(fsmTransform.eulerAngles);
        createdObject.SetActive(false);
        // Promotion in a running wave must retain the native death counter
        // without replaying the release, its animation or its transform.
        if (battle) createdObject.GetComponent<HealthManager>().SetBattleScene(battle);

        return createdObject;
    }

    /// <summary>
    /// Callback method for when the find method of FindGameObject is called. This is to look for objects that are
    /// normally not found by the action due to our entity system making certain objects inactive. If we notice that
    /// the find failed, but the name to look for was one of our host objects in the entity system, we set that object
    /// instead.
    /// </summary>
    private void OnFindGameObject(FindGameObject.orig_Find orig, HutongGames.PlayMaker.Actions.FindGameObject self) {
        if (EntityFsmActions.BindTaggedKnight(self)) return;
        orig(self);

        // If the object was found after the method executed, we skip
        if (self.store.Value != null) {
            return;
        }
        
        // Check for specific instances where we don't want to manually find the entity, because it messes
        // with the logic of the FSM
        if (self.State.Name.Equals("Can Roller?") && self.Fsm.Name.Equals("Blocker Control")) {
            return;
        }
        
        Logger.Debug($"OnFindGameObject, find failed: looking for '{self.objectName.Value}'");
        
        // If the object to find is tagged we skip, since this doesn't happen in our case
        if (self.withTag.Value != "Untagged") {
            return;
        }

        // After a retry the native Init lookup can run while the local camera lock is inactive.
        // It was excluded from entity registration and retains its authored reference.
        if (Arena?.FindLocalCamera(self) is { } area) {
            self.store.Value = area;
            return;
        }

        // Check if the name we are looking for is one of our registered entity's host objects
        foreach (var entity in _entities.Values) {
            var obj = entity.Object.Host;
            if (obj != null && obj.name == self.objectName.Value) {
                // The host object of the entity matches the name the action was looking for, so we set the variable
                self.store.Value = obj;
                
                Logger.Debug($"  Name matches host object of entity: ({entity.Id}, {entity.Type})");
                return;
            }
        }
        
        Logger.Debug("  Name did not match any entity");
    }
}
