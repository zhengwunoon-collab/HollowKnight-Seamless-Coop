using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using GlobalEnums;
using Hkmp.Collection;
using Hkmp.Game.Client.Entity;
using Hkmp.Game.Server.Save;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Serialization;
using Hkmp.Util;
using Modding;
using UnityEngine;
using UnityEngine.SceneManagement;
using Logger = Hkmp.Logging.Logger;
using MapZone = GlobalEnums.MapZone;
using Object = UnityEngine.Object;

namespace Hkmp.Game.Client.Save;

/// <summary>
/// Class that manages save data synchronisation.
/// </summary>
internal partial class SaveManager {
    /// <summary>
    /// The save data instance that contains mappings for what to sync and their indices.
    /// </summary>
    private static SaveDataMapping SaveDataMapping => SaveDataMapping.Instance;

    /// <summary>
    /// The net client instance to send save updates.
    /// </summary>
    private readonly NetClient _netClient;
    private bool _watchCloak;
    internal readonly ProgressCheck Progress = new();

    /// <summary>
    /// The entity manager to check whether we are scene host.
    /// </summary>
    private readonly EntityManager _entityManager;

    /// <summary>
    /// The save changes instance to apply immediate in-world changes from received save data.
    /// </summary>
    private readonly SaveChanges _saveChanges;
    internal readonly SharedCutscenes Cutscenes;
    internal readonly GodhomeEntry Challenges;
    internal readonly KeyDoors Doors;
    private readonly ColosseumEntry _trials = new();
    internal AbsentEssence Essence;
    internal bool PersonalJournal;

    /// <summary>
    /// List of data classes for each FSM that has a persistent int/bool or geo rock attached to it.
    /// </summary>
    private readonly List<PersistentFsmData> _persistentFsmData;

    /// <summary>
    /// Dictionary of BossSequenceDoor.Completion structs in the PlayerData for comparing changes against.
    /// </summary>
    private readonly Dictionary<string, BossSequenceDoor.Completion> _bsdCompHashes;

    /// <summary>
    /// Dictionary of BossStatue.Completion structs in the PlayerData for comparing changes against.
    /// </summary>
    private readonly Dictionary<string, BossStatue.Completion> _bsCompHashes;
    
    /// <summary>
    /// Dictionary of hash codes for list variables in the PlayerData for comparing changes against.
    /// </summary>
    private readonly Dictionary<string, int> _listHashes;

    /// <summary>
    /// List of FieldInfo for fields in PlayerData that are simple values that should be synced. Used for looping
    /// over to check for changes and network those changes.
    /// </summary>
    private readonly List<FieldInfo> _playerDataSimpleSyncFields;

    /// <summary>
    /// Compound fields copied when resetting the last synced values.
    /// </summary>
    private readonly List<FieldInfo> _playerDataCompoundSyncFields;

    // Poll the original lists in their declared order. Unlike the reset
    // above, change detection runs before the per-field Sync check.
    private FieldInfo[] _stringLists, _sequenceDoors, _statues, _vectorLists, _intLists;

    /// <summary>
    /// PlayerData instance that contains the last values of the currently used PlayerData for comparison checking.
    /// </summary>
    private PlayerData _lastPlayerData;
    // A new character is only committed on the first accepted gameplay visit.
    // Until then leave the comparison copies intact, including pickup receipts.
    internal bool AwaitingAdmission;

    private Action<PlayerData, PlayerData> _pollSimpleFields;

    /// <summary>
    /// Whether the player is hosting the server, which means that player specific save data is not networked
    /// to the server.
    /// </summary>
    public bool IsHostingServer { get; set; }
    
    public SaveManager(NetClient netClient, EntityManager entityManager) {
        _netClient = netClient;
        _entityManager = entityManager;
        _saveChanges = new SaveChanges();
        Doors = new KeyDoors(netClient);
        Cutscenes = new SharedCutscenes(netClient, entityManager.Boss);
        Challenges = new GodhomeEntry(netClient, entityManager.Boss);

        _persistentFsmData = [];
        _bsdCompHashes = new Dictionary<string, BossSequenceDoor.Completion>();
        _bsCompHashes = new Dictionary<string, BossStatue.Completion>();
        _listHashes = new Dictionary<string, int>();
        _playerDataSimpleSyncFields = [];
        _playerDataCompoundSyncFields = [];
    }

    /// <summary>
    /// Initializes the save manager by loading the save data json.
    /// </summary>
    public void Initialize() {
        static FieldInfo[] Resolve(List<string> names) =>
            names.Select(name => typeof(PlayerData).GetField(name)).ToArray();

        _stringLists = Resolve(SaveDataMapping.StringListVariables);
        _sequenceDoors = Resolve(SaveDataMapping.BossSequenceDoorCompletionVariables);
        _statues = Resolve(SaveDataMapping.BossStatueCompletionVariables);
        _vectorLists = Resolve(SaveDataMapping.VectorListVariables);
        _intLists = Resolve(SaveDataMapping.IntListVariables);

        foreach (var field in typeof(PlayerData).GetFields()) {
            var fieldName = field.Name;

            if (!SaveDataMapping.PlayerDataVarProperties.TryGetValue(fieldName, out var varProps) 
                || !varProps.Sync
            ) {
                continue;
            }
            
            var compoundField = SaveDataMapping.StringListVariables.Contains(fieldName) ||
                                SaveDataMapping.BossSequenceDoorCompletionVariables.Contains(fieldName) ||
                                SaveDataMapping.BossStatueCompletionVariables.Contains(fieldName) ||
                                SaveDataMapping.VectorListVariables.Contains(fieldName) ||
                                SaveDataMapping.IntListVariables.Contains(fieldName);

            if (compoundField) {
                _playerDataCompoundSyncFields.Add(field);
            } else {
                _playerDataSimpleSyncFields.Add(field);
            }
        }

        // Adapted from HKMultiplayerMOD SharedProgress.Getter (a0dfef8, MIT).
        // Compare live bools and ints without boxing on every frame. Keep the
        // original field order since one change can affect a later field.
        var current = Expression.Parameter(typeof(PlayerData));
        var previous = Expression.Parameter(typeof(PlayerData));
        var check = Expression.Constant((Action<PlayerData, FieldInfo>) CheckSimpleField);
        var checks = _playerDataSimpleSyncFields.Select(field => {
            Expression poll = Expression.Invoke(check, current, Expression.Constant(field, typeof(FieldInfo)));
            if (field.FieldType == typeof(bool) || field.FieldType == typeof(int)) {
                var changed = Expression.NotEqual(Expression.Field(current, field), Expression.Field(previous, field));
                poll = Expression.IfThen(changed, poll);
            }
            return poll;
        });
        _pollSimpleFields = Expression.Lambda<Action<PlayerData, PlayerData>>(
            Expression.Block(checks), current, previous
        ).Compile();
    }

    /// <summary>
    /// Register the relevant hooks for save-related operations.
    /// </summary>
    public void RegisterHooks() {
        ModHooks.SetPlayerVariableHook += RecordGodhome;
        On.HutongGames.PlayMaker.Fsm.ProcessEvent += Doors.Confirm;
        On.DeactivateIfPlayerdataTrue.OnEnable += _saveChanges.OnEnableVisitToggle;
        On.DeactivateIfPlayerdataFalse.OnEnable += _saveChanges.OnEnableAfterDefeat;
        On.HutongGames.PlayMaker.Actions.PlayerDataBoolTest.OnEnter += _saveChanges.NoteBranchReader;
        On.HutongGames.PlayMaker.Actions.DestroySelf.OnEnter += _saveChanges.KeepBranchReader;
        On.HutongGames.PlayMaker.Actions.SetPlayerDataInt.OnEnter += OnNativeDeathPosition;
        On.HutongGames.PlayMaker.Actions.IncrementPlayerDataInt.OnEnter += OnProgressIncrement;
        if (Essence?.Graves == true) {
            _entityManager.Boss.Essence = Essence;
            On.SceneAdditiveLoadConditional.OnEnable += Essence.LoadGrave;
            On.HutongGames.PlayMaker.Actions.GetPlayerDataInt.OnEnter += Essence.ReadGrave;
        }
        if (Essence != null) On.HutongGames.PlayMaker.Actions.PlayerDataIntAdd.OnEnter += Essence.OnNativeGet;
        On.HutongGames.PlayMaker.Actions.SetPlayerDataBool.OnEnter += OnNativeNpcGrant;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChanged;

        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdatePlayerData;
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdatePersistents;
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdateCompounds;
    }

    /// <summary>
    /// Deregister the relevant hooks for save-related operations.
    /// </summary>
    public void DeregisterHooks() {
        ModHooks.SetPlayerVariableHook -= RecordGodhome;
        Progress.Clear();
        Cutscenes.Disconnect();
        _entityManager.Decisions.Disconnect();
        PersonalJournal = false;
        On.HutongGames.PlayMaker.Fsm.ProcessEvent -= Doors.Confirm;
        Doors.Disconnect();
        _trials.Reset();
        Challenges.Disconnect();
        _pendingQuestDecision = null;
        _pendingQuestFlags.Clear();
        _pendingRewards.Clear();
        _saveChanges.ClearQuestPresentation();
        On.DeactivateIfPlayerdataTrue.OnEnable -= _saveChanges.OnEnableVisitToggle;
        On.DeactivateIfPlayerdataFalse.OnEnable -= _saveChanges.OnEnableAfterDefeat;
        On.HutongGames.PlayMaker.Actions.PlayerDataBoolTest.OnEnter -= _saveChanges.NoteBranchReader;
        On.HutongGames.PlayMaker.Actions.DestroySelf.OnEnter -= _saveChanges.KeepBranchReader;
        On.HutongGames.PlayMaker.Actions.SetPlayerDataInt.OnEnter -= OnNativeDeathPosition;
        On.HutongGames.PlayMaker.Actions.IncrementPlayerDataInt.OnEnter -= OnProgressIncrement;
        if (Essence?.Graves == true) {
            _entityManager.Boss.Essence = null;
            On.SceneAdditiveLoadConditional.OnEnable -= Essence.LoadGrave;
            On.HutongGames.PlayMaker.Actions.GetPlayerDataInt.OnEnter -= Essence.ReadGrave;
        }
        if (Essence != null) On.HutongGames.PlayMaker.Actions.PlayerDataIntAdd.OnEnter -= Essence.OnNativeGet;
        Essence = null;
        On.HutongGames.PlayMaker.Actions.SetPlayerDataBool.OnEnter -= OnNativeNpcGrant;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChanged;

        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdatePlayerData;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdatePersistents;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdateCompounds;
    }

    private void OnNativeNpcGrant(On.HutongGames.PlayMaker.Actions.SetPlayerDataBool.orig_OnEnter orig,
        HutongGames.PlayMaker.Actions.SetPlayerDataBool action) {
        var owner = action.Fsm?.GameObject;
        var field = action.boolName?.Value;
        // Scope the actual writer, before the local flag can affect a save
        // or publish a clear. The pooled corpse can live outside this scene.
        if (_netClient.IsConnected && _netClient.UpdateManager.BossRetry &&
            BossRoster.IsGodhomeCampaignWrite(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name, field)) {
            action.Finish();
            return;
        }
        // Let the committed entrance or rescue play on a witness without
        // a second proposal from the native Take Control or Cut writer.
        if (_netClient.IsConnected && owner &&
            (field == "openedBlackEggDoor" && owner.name == "Final Boss Door" && PlayerData.instance.openedBlackEggDoor ||
             field == nameof(PlayerData.zoteRescuedDeepnest) && owner.name == "Zote Deepnest" &&
             PlayerData.instance.zoteRescuedDeepnest) && action.value.Value) {
            action.Finish();
            return;
        }
        // Authored teaching reward, after the native conversation and cinematic.
        var grant = _netClient.IsConnected && owner && action.Fsm.Name == "Conversation Control" &&
                    action.State?.Name == "Get Msg" && action.value.Value
            ? Array.Find(NpcGrant.FreeNailArts, entry => entry.Ability == field &&
                entry.Actor == owner.name && entry.Key.SceneName == owner.scene.name)
            : null;
        var publish = grant != null && !PlayerData.instance.GetBool(field);
        if (_netClient.IsConnected && owner && action.value.Value && !AwaitingAdmission &&
            field is "heartPieceCollected" or "vesselFragmentCollected" or "dreamReward5" or "dreamReward7") {
            ushort? index = null;
            if (owner.scene.name == "RestingGrounds_07" && owner.name == "Dream Moth" &&
                field is "dreamReward5" or "dreamReward7" && !PlayerData.instance.GetBoolInternal(field))
                index = SaveDataMapping.PlayerDataIndices[field];
            else if (action.State?.Name == "Get" && action.Fsm.Name is "Heart Container Control" or "Vessel Fragment Control") {
                var item = new PersistentItemKey { SceneName = owner.scene.name, Id = owner.name };
                if (item.SceneName == "Cliffs_03" && item.Id == "Vessel Fragment Stagnest (1)")
                    index = SaveDataMapping.PlayerDataIndices["vesselFragStagNest"];
                else if (SaveDataMapping.PersistentBoolIndices.TryGetValue(item, out var id) &&
                         SaveDataMapping.FragmentPickups.Contains(id)) index = id;
            }
            if (index is { } source) {
                var mask = field is "heartPieceCollected" or "dreamReward7";
                var pd = PlayerData.instance;
                _fragment = (source, mask, mask ? pd.maxHealthBase : pd.MPReserveMax,
                    mask ? pd.heartPieces : pd.vesselFragments);
            }
        }
        orig(action);
        if (_netClient.IsConnected && owner && action.value.Value && _entityManager.Shades.Purchase.MixedQuests) {
            if (owner.scene.name == BossRoster.Tent && field == GrimmchildGift.GotCharm &&
                action.Fsm.Name == "Initial Scene" && action.State?.Name == "Get Charm") {
                PlayerData.instance.CountCharms();
                _pendingQuestFlags.Add("metGrimm");
            }
            if (field == NpcGrant.Oro.Ability && owner.scene.name == NpcGrant.Oro.Key.SceneName &&
                owner.name == NpcGrant.Oro.Actor && action.Fsm.Name == "Conversation Control" &&
                action.State?.Name == "Get Msg") _entityManager.Shades.Purchase.LessonTaught();
            if (owner.scene.name == "Grimm_Divine" && action.State?.Name == "Poo 1")
                _entityManager.Shades.Purchase.DivinePaid(field);
            if (owner.scene.name == "Town" && PlayerData.instance.destroyedNightmareLantern) {
                var pd = PlayerData.instance;
                if (action.State?.Name == "Get Charm") {
                    if (field == GrimmchildGift.GotCharm && owner.name == "Nymm NPC") {
                        // The first charm for someone who arrived after banishment.
                        pd.hasCharm = true;
                        pd.CountCharms();
                    }
                    // Only unpaid returns still follow the ordinary Charm route.
                    foreach (var job in NailEconomy.Divine)
                        if (field == job.Owned && pd.GetBool(job.Held)) pd.SetBool(job.Held, false);
                } else if (action.State?.Name is "G Heart" or "G Greed" or "G Strength" &&
                    owner.transform.parent?.name == "Divine Charm" && field.StartsWith("gotCharm_")) {
                    // Banishment recounted without the charm in custody. The
                    // authored gold route grants it without updating this cache.
                    pd.CountCharms();
                }
            }
        }
        if (field == nameof(PlayerData.zoteRescuedBuzzer) && action.value.Value && _netClient.IsConnected) {
            _pendingQuestDecision = (field, EncodeSaveDataValue(true));
        }
        if (_netClient.IsConnected && action.value.Value && owner &&
            SaveDataMapping.NativeQuestFlagScenes(field)?.Contains(owner.scene.name) == true) {
            _pendingQuestFlags.Add(field);
        }
        if (publish && PlayerData.instance.GetBool(field)) {
            _netClient.UpdateManager.SetSaveUpdate(SaveDataMapping.PersistentBoolIndices[grant.Key], [1]);
        }
    }

    // Native Get consumes Activated before Wait. The Seer similarly writes a
    // dialogue cursor before the gift. Do not send that half of a pickup alone.
    private (ushort Source, bool Mask, int Cap, int Pieces)? _fragment;

    private void PublishFragment(PlayerData pd) {
        if (_fragment is not { } item || !_netClient.IsConnected) return;
        var cap = item.Mask ? pd.maxHealthBase : pd.MPReserveMax;
        var rest = item.Mask ? pd.heartPieces : pd.vesselFragments;
        if (!_netClient.UpdateManager.TrySetFragment(item.Source, item.Mask, item.Cap, item.Pieces, cap, rest)) return;
        _fragment = null;
        if (SaveDataMapping.PlayerDataIndices.TryGetValue(item.Source, out var field))
            _lastPlayerData.SetBoolInternal(field, true);
        if (item.Mask) {
            _lastPlayerData.maxHealthBase = cap;
            _lastPlayerData.heartPieces = rest;
        } else {
            _lastPlayerData.MPReserveMax = cap;
            _lastPlayerData.vesselFragments = rest;
        }
    }

    // A native scene-entry action may finish before HKMP has accepted the room visit.
    // Keep the native choice until the normal bootstrap has installed that visit.
    private (string Field, byte[] Value)? _pendingQuestDecision;
    private readonly HashSet<string> _pendingQuestFlags = [];
    private readonly HashSet<string> _pendingRewards = [];

    private static int SealCount(PlayerData pd) =>
        (pd.lurienDefeated ? 1 : 0) + (pd.hegemolDefeated ? 1 : 0) + (pd.monomonDefeated ? 1 : 0);

    // A peer can finish the same absorption before this FSM gets to PlayerData.
    // Its next GetPlayerDataInt must see the distinct count, even before the echo.
    // The authority can publish the new difficulty before the local corpse
    // reaches IncrementPlayerDataInt. Both represent the same victory.
    private (string Field, int Wins) _rematch;

    private void OnProgressIncrement(On.HutongGames.PlayMaker.Actions.IncrementPlayerDataInt.orig_OnEnter orig,
        HutongGames.PlayMaker.Actions.IncrementPlayerDataInt action) {
        // The persistent bottle is the rescue proposal. Both the local and the
        // copied Shatter get their count from the same committed host response.
        if (_rematch.Field != null && action.intName.Value == _rematch.Field &&
            PlayerData.instance.GetIntInternal(_rematch.Field) > _rematch.Wins) {
            action.Finish();
            return;
        }

        if (PersonalJournal && action.Fsm.Name == "Bottle Control" && action.State?.Name == "Shatter" &&
            action.intName.Value == nameof(PlayerData.grubsCollected)) {
            action.Finish();
            return;
        }
        // QuestNpcSync.AlreadyAdvanced (MIT). The world may have advanced
        // during Box Up. Keep the authored line and propose its successor,
        // never increment a newer counter on this machine.
        if (Cutscenes.Enabled && action.intName.Value == "mrMushroomState" &&
            action.State?.Name == "Convo" && action.Fsm.Name == "Conversation Control" &&
            action.Owner.LocateMyFSM("Control")?.FsmVariables.FindFsmInt("Mushroom State") is { } station) {
            action.Fsm.Variables.GetFsmInt("Mushroom State").Value = station.Value;
            if (PlayerData.instance.mrMushroomState == station.Value)
                _netClient.UpdateManager.SetSaveUpdate(SaveDataMapping.PlayerDataIndices["mrMushroomState"],
                    EncodeSaveDataValue(station.Value + 1));
            action.Finish();
            return;
        }
        // Only the host can tell which absorption was the third. In particular
        // a late second actor must never increment Bretta a second time.
        if (Cutscenes.Enabled && action.State?.Name == "All Guardians Defeated" &&
            action.intName.Value == nameof(PlayerData.brettaState)) {
            action.Finish();
            return;
        }
        orig(action);
        if (Cutscenes.Enabled && action.intName.Value == nameof(PlayerData.guardiansDefeated) &&
            action.Fsm.Name == "Control" && action.Owner.name == "Dreamer NPC") {
            var pd = PlayerData.instance;
            pd.guardiansDefeated = SealCount(pd);
        }
    }

    private void OnNativeDeathPosition(On.HutongGames.PlayMaker.Actions.SetPlayerDataInt.orig_OnEnter orig,
        HutongGames.PlayMaker.Actions.SetPlayerDataInt action) {
        if (Cutscenes.Enabled && action.State?.Name == "All Guardians Defeated" &&
            action.intName.Value == nameof(PlayerData.mrMushroomState)) {
            action.Finish();
            return;
        }
        // A second conversation can happen after the first new flame. The
        // native level-up and counter reset belong only to the original upgrade.
        if (_netClient.IsConnected && _lastPlayerData?.grimmChildLevel >= 3 &&
            action.State?.Name == "Level Up To 3" && action.Fsm.GameObject.scene.name == BossRoster.Tent &&
            action.Fsm.GameObject.name == "Defeated NPC" &&
            action.intName.Value is "grimmChildLevel" or "flamesCollected" or "flamesRequired") {
            action.Finish();
            return;
        }
        orig(action);
        Essence?.OnCollected(action);
        if (action.intName.Value == nameof(PlayerData.zoteDeathPos) && _netClient.IsConnected &&
            PlayerData.instance.zoteDead && PlayerData.instance.zoteDeathPos > 0) {
            _pendingQuestDecision = (action.intName.Value, EncodeSaveDataValue(PlayerData.instance.zoteDeathPos));
        }
    }

    internal void RestoreLocalNpcGrants(ModSaveFile.SaveData character) {
        foreach (var entry in character.PlayerDataEntries) {
            if ((NpcGrant.IsEntitlement(entry.Name) || entry.Name == GrimmchildGift.GotCharm) && entry.Value is true)
                ApplyNpcGrant(entry.Name);
        }
        if (NpcGrant.HasAll(field => character.PlayerDataEntries.Exists(entry =>
                entry.Name == field && entry.Value is true)))
            ApplyNpcGrant(NpcGrant.AllNailArts);
    }

    // Native NPC choice actions read PlayerData again on interaction. Applying the
    // member flag leaves an already-running conversation and its input ownership alone.
    private void ApplyNpcGrant(string field) {
        _lastPlayerData?.SetBoolInternal(field, true);
        if (PlayerData.instance.GetBoolInternal(field)) return;
        if (field == GrimmchildGift.GotCharm) {
            GrimmchildGift.Grant(PlayerData.instance);
            GrimmchildGift.RestoreMelody(PlayerData.instance);
        } else PlayerData.instance.SetBoolInternal(field, true);
        Logger.Info($"[T53] applied personal NPC entitlement: {field}");
    }

    /// <summary>
    /// Resets the PlayerData instance that stores the last values of all synchronised fields.
    /// </summary>
    private bool _closedFlower;

    internal void ResetLastPlayerData(Dictionary<ushort, byte[]> snapshot) {
        _watchCloak = false;
        _fragment = null;
        // Include a late member who now hosts a copied campaign. The owner
        // loads the native save instead of applying the guest overlay below.
        _closedFlower = snapshot?.ContainsKey(SaveDataMapping.ClosedFlower) == true;
        _saveChanges.MansionPiece = _closedFlower && Server.MatchProgress.CanRestoreMansionPiece(snapshot);
        _bsdCompHashes.Clear();
        _bsCompHashes.Clear();
        var pd = PlayerData.instance;

        var pdConstructor = typeof(PlayerData).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.CreateInstance | BindingFlags.Instance,
            null,
            [],
            null
        );
        if (pdConstructor == null) {
            Logger.Error("Could not find protected constructor of PlayerData");
            return;
        }
        
        _lastPlayerData = (PlayerData) pdConstructor.Invoke([]);

        foreach (var field in _playerDataSimpleSyncFields) {
            var value = field.GetValue(pd);
            field.SetValue(_lastPlayerData, value);
        }

        foreach (var field in _playerDataCompoundSyncFields) {
            var value = field.GetValue(pd);
            field.SetValue(_lastPlayerData, GetCompoundCopy(value));
        }
    }
    
    internal static bool CanSettleReward() {
        var hero = HeroController.instance;
        var gm = global::GameManager.instance;
        return hero && !hero.cState.dead && PlayerData.instance.health > 0 && gm &&
               gm.HasFinishedEnteringScene && !gm.IsInSceneTransition;
    }

    /// <summary>
    /// Update hook to check for changes in the PlayerData instance.
    /// </summary>
    private void OnUpdatePlayerData() {
        if (_watchCloak) {
            var hero = HeroController.instance;
            var interrupted = !hero || hero.cState.dead || SceneUtil.GetCurrentSceneName() != "Abyss_10";
            if (interrupted || !hero.controlReqlinquished) {
                _watchCloak = false;
                _netClient.UpdateManager.TraceSession(interrupted ? "cloak-interrupted" : "cloak-control");
            }
        }
        var pd = PlayerData.instance;
        if (_lastPlayerData == null) {
            return;
        }

        var gm = global::GameManager.instance;
        if (!gm) {
            return;
        }

        if (gm.gameState == GameState.MAIN_MENU) {
            return;
        }

        if ((_pendingRewards.Count != 0 || Essence != null) && CanSettleReward()) {
            // Spectators retain the native dead state until the accepted revival.
            foreach (var reward in _pendingRewards) {
                if (ServerSaveData.IsCampaignStatue(reward)) {
                    if (!pd.unlockedBossScenes.Contains(reward)) {
                        pd.unlockedBossScenes.Add(reward);
                        if (SceneUtil.GetCurrentSceneName() is "GG_Atrium" or "GG_Workshop")
                            _saveChanges.QueueStoryPresentation(reward);
                    }
                } else {
                    ApplyNpcGrant(reward);
                }
            }
            _pendingRewards.Clear();
            Essence?.Settle(pd);
        }

        Doors.Update(_entityManager.IsSceneHost, _entityManager.Players);
        Cutscenes.Update();
        _entityManager.Decisions.Update(_saveChanges);
        if (_entityManager.Shades.Purchase.MixedQuests) _trials.Update(_netClient, _entityManager.Shades.Gifts.Login);
        _saveChanges.RecheckQuestPresentation(_entityManager);
        if (_pendingQuestDecision is { } decision && _entityManager.IsSceneHostDetermined) {
            // Older v25 servers expect the native Boolean as well. A branch-aware
            // server consumes the location as the complete death proposal.
            if (decision.Field == nameof(PlayerData.zoteDeathPos)) {
                _netClient.UpdateManager.SetSaveUpdate(SaveDataMapping.PlayerDataIndices[nameof(PlayerData.zoteDead)], [1]);
            }
            _netClient.UpdateManager.SetSaveUpdate(SaveDataMapping.PlayerDataIndices[decision.Field], decision.Value);
            _pendingQuestDecision = null;
        }
        if (_pendingQuestFlags.Count != 0 && _entityManager.IsSceneHostDetermined) {
            foreach (var field in _pendingQuestFlags) {
                _netClient.UpdateManager.SetSaveUpdate(SaveDataMapping.PlayerDataIndices[field], [1]);
            }
            _pendingQuestFlags.Clear();
        }

        if (!AwaitingAdmission) {
            if (_fragment.HasValue) PublishFragment(pd);
            _pollSimpleFields(pd, _lastPlayerData);
        }
    }

    private void CheckSimpleField(PlayerData pd, FieldInfo field) {
        var currentValue = field.GetValue(pd);
        var lastValue = field.GetValue(_lastPlayerData);

        if (currentValue.Equals(lastValue)) {
            return;
        }

        if (_fragment is { } item && (SaveDataMapping.PlayerDataIndices[field.Name] == item.Source ||
            (item.Mask ? field.Name is "maxHealthBase" or "heartPieces" or "heartPieceMax"
                       : field.Name is "MPReserveMax" or "vesselFragments" or "vesselFragmentMax"))) return;

        // Native room-entry FSMs can set a world flag before the room
        // elects its simulator. Consuming that edge here makes the normal
        // host check below drop it forever. Personal data still flows now.
        if (currentValue is true && !_entityManager.IsSceneHostDetermined &&
            SaveDataMapping.PlayerDataVarProperties[field.Name] is {
                SyncType: SaveDataMapping.SyncType.Server, IgnoreSceneHost: false
            }) return;

        Logger.Debug($"PlayerData value changed from: {lastValue} to {currentValue}");

        field.SetValue(_lastPlayerData, currentValue);
        if (currentValue is true && field.Name == nameof(PlayerData.hasShadowDash) &&
            SceneUtil.GetCurrentSceneName() == "Abyss_10") {
            _netClient.UpdateManager.TraceSession(IsHostingServer ? "cloak-host" : "cloak-guest");
            _watchCloak = HeroController.instance && HeroController.instance.controlReqlinquished;
        }

        // Bootstrap and incoming save updates have already set both copies.
        // Only a new spell level earned in this campaign repairs its shortcut.
        if (field.Name is "fireballLevel" or "quakeLevel" or "screamLevel" && (int) currentValue > (int) lastValue) {
            pd.falseKnightWallRepaired = true;
        }

        // Capture values only after detecting a change.
        if (field.FieldType == typeof(int)) {
            var value = currentValue;
            var previous = lastValue;
            CheckSendSaveUpdate(
                field.Name,
                () => EncodeSaveDataValue(value),
                () => EncodeSaveDataValue((int) value - (int) previous)
            );
        } else {
            var value = currentValue;
            CheckSendSaveUpdate(field.Name, () => EncodeSaveDataValue(value));
        }
    }

    /// <summary>
    /// Callback method for when the scene changes. Used to check for GeoRock, PersistentInt and PersistentBool
    /// instances in the scene.
    /// </summary>
    /// <param name="oldScene">The old scene.</param>
    /// <param name="newScene">The new scene.</param>
    private void OnSceneChanged(Scene oldScene, Scene newScene) {
        _fragment = null;
        _rematch = _netClient.UpdateManager.BossRetry ? newScene.name switch {
            BossRoster.White => (nameof(PlayerData.whiteDefenderDefeats), PlayerData.instance.whiteDefenderDefeats),
            BossRoster.Prince => (nameof(PlayerData.greyPrinceDefeats), PlayerData.instance.greyPrinceDefeats),
            _ => default
        } : default;

        if (_entityManager.Shades.Purchase.MixedQuests &&
            PlayerData.instance.scenesFlameCollected.Contains(newScene.name)) {
            // Spawn Control reads the PersistentBool before native START.
            SceneData.instance.SaveMyState(new PersistentBoolData {
                sceneName = newScene.name, id = "Flamebearer Spawn", activated = true
            });
        }
        if (newScene.name == SaveDataMapping.Joni.SceneName && _entityManager.Shades.Purchase.MixedQuests) {
            // Quitting between SHINY PICKED UP and the exit trigger loses
            // Ready. The stand will destroy itself on return. Restore only
            // this Knight's access. The ghost's own death still wins.
            SceneData.instance.SaveMyState(new PersistentBoolData {
                sceneName = newScene.name, id = SaveDataMapping.Joni.Id, activated = PlayerData.instance.gotCharm_27
            });
        }
        if (_closedFlower && newScene.name == "Room_Mansion") {
            var xun = GameObject.Find("Xun NPC");
            if (xun) xun.SetActive(false);
        }
        // The floor may already be open in the campaign. The mirror only checks
        // for a previous conversion, so it also admitted Knights with no halves.
        if (newScene.name == "Abyss_15" && _entityManager.Shades.Purchase.MixedQuests &&
            PlayerData.instance.royalCharmState < 3) {
            var entry = GameObject.Find("Dream Enter Abyss");
            if (entry) entry.SetActive(false);
        }

        Doors.ClearScene();
        Cutscenes.ClearScene(newScene.name);
        Challenges.RoomChanged(newScene.name);
        _saveChanges.ClearQuestPresentation();
        if (newScene.name == SaveDataMapping.Glade ||
            newScene.name == "Crossroads_01" && PlayerData.instance.menderSignBroken)
            _saveChanges.QueueQuestPresentation();
        if (newScene.name == BossRoster.Tent && SaveDataMapping.BattleCleared(SaveDataMapping.GrimmAudience))
            _saveChanges.QueueStoryPresentation("grimmChildLevel");
        _persistentFsmData.Clear();

        foreach (var geoRock in Object.FindObjectsOfType<GeoRock>()) {
            var geoRockObject = geoRock.gameObject;

            if (geoRockObject.scene != newScene) {
                continue;
            }

            var persistentItemData = new PersistentItemKey {
                Id = geoRockObject.name,
                SceneName = global::GameManager.GetBaseSceneName(geoRockObject.scene.name)
            };

            Logger.Info($"Found Geo Rock in scene: {persistentItemData}");

            var fsm = geoRock.GetComponent<PlayMakerFSM>();
            if (!fsm) {
                Logger.Info("  Could not find FSM belonging to Geo Rock object, skipping");
                continue;
            }

            var fsmInt = fsm.FsmVariables.GetFsmInt("Hits");

            var persistentFsmData = new PersistentFsmData {
                PersistentItemKey = persistentItemData,
                GetCurrentInt = () => fsmInt.Value,
                SetCurrentInt = value => fsmInt.Value = value,
                LastIntValue = fsmInt.Value
            };

            _persistentFsmData.Add(persistentFsmData);
        }

        // Prizes can start inactive until a conversation, payment or puzzle.
        // Use the same personal sources as the receipt writer, without enabling them.
        var includeRewards = SaveDataMapping.RewardScenes.Contains(newScene.name);
        foreach (var persistentBoolItem in Object.FindObjectsOfType<PersistentBoolItem>(includeRewards)) {
            var itemObject = persistentBoolItem.gameObject;

            if (itemObject.scene != newScene) {
                continue;
            }

            // PersistentBoolItem.SetMyID honors a serialized scene before
            // deriving one from the object's physical scene (e.g. Ruins1_31b).
            var storedScene = persistentBoolItem.persistentBoolData.sceneName;
            var persistentItemData = new PersistentItemKey {
                Id = itemObject.name,
                SceneName = string.IsNullOrEmpty(storedScene)
                    ? global::GameManager.GetBaseSceneName(itemObject.scene.name)
                    : storedScene
            };

            // These use the actual Impact event, including actors dormant on load.
            if (SaveDataMapping.EssenceGhost(persistentItemData)) continue;
            if (!itemObject.activeInHierarchy && !SaveDataMapping.IsPersonalReward(persistentItemData)) continue;
            Logger.Info($"Found persistent bool in scene: {persistentItemData}");

            Func<bool> getCurrentBoolFunc = null;
            Action<bool> setCurrentBoolAction = null;

            var fsm = FSMUtility.FindFSMWithPersistentBool(itemObject.GetComponents<PlayMakerFSM>());
            if (fsm) {
                var fsmBool = fsm.FsmVariables.GetFsmBool("Activated");
                getCurrentBoolFunc = () => fsmBool.Value;
                setCurrentBoolAction = value => fsmBool.Value = value;
                if (SaveDataMapping.PersistentBoolVarProperties.TryGetValue(persistentItemData, out var properties) &&
                    properties.SharedActivation) {
                    setCurrentBoolAction = SaveDataMapping.IsGrub(persistentItemData)
                        ? _ => SaveChanges.FreeGrub(fsm)
                        : _ => SaveChanges.RestoreSharedActivation(fsm);
                }
            }

            var vinePlatform = itemObject.GetComponent<VinePlatform>();
            if (vinePlatform) {
                getCurrentBoolFunc = () => ReflectionHelper.GetField<VinePlatform, bool>(vinePlatform, "activated");
                // HKMultiplayerMOD BreakableSync uses the native Cut. The landing
                // owns activated. Setting it on receipt would skip acid settling.
                setCurrentBoolAction = value => {
                    if (!value || !vinePlatform || getCurrentBoolFunc()) return;
                    var vine = vinePlatform.GetComponentInChildren<VinePlatformCut>();
                    if (vine && !ReflectionHelper.GetField<VinePlatformCut, bool>(vine, "activated")) vine.Cut();
                };
            }

            var breakable = itemObject.GetComponent<Breakable>();
            if (breakable) {
                getCurrentBoolFunc = () => ReflectionHelper.GetField<Breakable, bool>(breakable, "isBroken");
                setCurrentBoolAction = value => {
                    if (!breakable) return;
                    ReflectionHelper.SetField(breakable, "isBroken", value);
                    // Apply the loaded state without replaying a local hit or spawning debris.
                    ReflectionHelper.CallMethod(breakable, "SetStaticPartsActivation", value);
                };
            }

            var dreamPlant = itemObject.GetComponent<DreamPlant>();
            if (dreamPlant) {
                getCurrentBoolFunc = () => ReflectionHelper.GetField<DreamPlant, bool>(dreamPlant, "completed");
                setCurrentBoolAction = value => ReflectionHelper.SetField(dreamPlant, "completed", value);
            }
            
            var dreamPlantOrb = itemObject.GetComponent<DreamPlantOrb>();
            if (dreamPlantOrb) {
                getCurrentBoolFunc = () => ReflectionHelper.GetField<DreamPlantOrb, bool>(dreamPlantOrb, "pickedUp");
                setCurrentBoolAction = value => ReflectionHelper.SetField(dreamPlantOrb, "pickedUp", value);
            }

            if (getCurrentBoolFunc == null) {
                continue;
            }
            
            var persistentFsmData = new PersistentFsmData {
                PersistentItemKey = persistentItemData,
                GetCurrentBool = getCurrentBoolFunc,
                SetCurrentBool = setCurrentBoolAction,
                LastBoolValue = getCurrentBoolFunc.Invoke()
            };

            _persistentFsmData.Add(persistentFsmData);
        }

        foreach (var persistentIntItem in Object.FindObjectsOfType<PersistentIntItem>()) {
            var itemObject = persistentIntItem.gameObject;

            if (itemObject.scene != newScene) {
                continue;
            }

            var persistentItemData = new PersistentItemKey {
                Id = itemObject.name,
                SceneName = global::GameManager.GetBaseSceneName(itemObject.scene.name)
            };

            Logger.Info($"Found persistent int in scene: {persistentItemData}");

            var fsm = FSMUtility.FindFSMWithPersistentBool(itemObject.GetComponents<PlayMakerFSM>());
            if (!fsm) {
                Logger.Info("  Could not find FSM belonging to persistent int object, skipping");
                continue;
            }

            var fsmInt = fsm.FsmVariables.GetFsmInt("Value");

            var persistentFsmData = new PersistentFsmData {
                PersistentItemKey = persistentItemData,
                GetCurrentInt = () => fsmInt.Value,
                SetCurrentInt = value => fsmInt.Value = value,
                LastIntValue = fsmInt.Value
            };

            _persistentFsmData.Add(persistentFsmData);
        }
    }

    /// <summary>
    /// Checks if a save update should be sent and send it using the encode function to encode the value of the
    /// changed variable.
    /// </summary>
    /// <param name="name">The name of the variable that was changed.</param>
    /// <param name="encodeFunc">Function to encode the value of the variable to a byte array.</param>
    /// <param name="deltaEncodeFunc">Function to encode the delta value of the variable of the type is applicable.
    /// </param>
    private void CheckSendSaveUpdate(string name, Func<byte[]> encodeFunc, Func<byte[]> deltaEncodeFunc = null) {
        // If we are not connected or the 'permadeathMode' is 2, meaning we have broken/lost Steel Soul
        if (!_netClient.IsConnected || PlayerData.instance.GetInt("permadeathMode") == 2) {
            return;
        }
        
        if (Doors.Enabled && (PaidDoor.IsKey(name) || PaidDoor.Find(name) != null)) return;
        if (PersonalJournal && name is "grubsCollected" or "scenesGrubRescued") return;
        if (_entityManager.Shades.Purchase.MixedQuests && name == "flamesCollected") return;
        if (Essence != null && (name == WarriorEssence.Balance || DreamWake.Personal(name, Essence.GhostClaims) ||
            WarriorEssence.Warriors.ContainsKey(name) && PlayerData.instance.GetInt(name) == WarriorEssence.Absorbed)) return;

        if (!SaveDataMapping.PlayerDataVarProperties.TryGetValue(name, out var varProps)) {
            Logger.Info($"Not in save data values, not sending save update ({name})");
            return;
        }

        if (!varProps.Sync) {
            Logger.Info($"Value should not sync, not sending save update ({name})");
            return;
        }
        
        // If we should do the scene host check and the player is not scene host, skip sending
        if (!varProps.IgnoreSceneHost && !_entityManager.IsSceneHost &&
            !(name == "menderSignBroken" && PlayerData.instance.menderSignBroken) &&
            !(Essence != null && (name == "dungDefenderAwoken" ||
                name == "dungDefenderLeft" && SceneUtil.GetCurrentSceneName() == DreamWake.Defender.Room))) {
            Logger.Info($"Not scene host, but required, not sending save update ({name})");
            return;
        }

        if (!SaveDataMapping.PlayerDataIndices.TryGetValue(name, out var index)) {
            Logger.Info($"Cannot find save data index, not sending save update ({name})");
            return;
        }

        // Never give an older host an absolute value for an additive journal field.
        if (!PersonalJournal && SaveDataMapping.RequiresJournalOffer(index, name)) return;
        // The location and death flag form one native choice. Publishing both
        // independently lets an old death race a committed rescue.
        if (name is nameof(PlayerData.zoteDead) or nameof(PlayerData.zoteDeathPos) or nameof(PlayerData.zoteRescuedBuzzer)) return;
        if (name == BossRoster.OrdealReward || SaveDataMapping.NativeQuestFlagScenes(name) != null) return;
        if (Cutscenes.Enabled &&
            name is "guardiansDefeated" or "maskBrokenHegemol" or "maskBrokenLurien" or "maskBrokenMonomon") return;
        if (_netClient.ShadeRecovery && (ShadeChange.PersonalField(name) ||
            name == "rancidEggs" && SceneUtil.GetCurrentSceneName() == ShadeRoster.RitualRoom)) return;
        if (_entityManager.Shades.Purchase.Enabled && NailEconomy.IsField(name)) return;
        if (NailEconomy.IsBoard(name)) return;
        if (_entityManager.Shades.Purchase is { Enabled: true, MixedQuests: true } &&
            (name == NpcGrant.Oro.Ability || NailEconomy.MachineFlag(name) ||
             name == "stationsOpened" && NailEconomy.Station(SceneUtil.GetCurrentSceneName()) != null)) return;
        // The server consumes all task flowers with the grave commit. An
        // independent carrier clear could otherwise arrive before that proposal.
        if (name is "hasXunFlower" or "xunFlowerBroken" && PlayerData.instance.xunFlowerGiven &&
            !PlayerData.instance.extraFlowerAppear && _entityManager.Shades.Purchase.MixedQuests) return;
        if (!_entityManager.Shades.Purchase.MixedQuests && SaveDataMapping.MixedFields.Contains(index)) return;
        if (_entityManager.Shades.Purchase is { Enabled: true, MixedQuests: true } &&
            name is "pooedFragileHeart" or "pooedFragileGreed" or "pooedFragileStrength") return;
        if (_netClient.UpdateManager.BossRetry && BossRoster.IsClearFlag(name)) return;
        if (name == ServerSaveData.FalseKnightClear && _netClient.UpdateManager.BossRetry) {
            if (encodeFunc()[0] == 1) _entityManager.Boss.Publish(true);
            return;
        }

        if (name is nameof(PlayerData.respawnScene) or nameof(PlayerData.respawnMarkerName) or nameof(PlayerData.respawnType)) {
            var pd = PlayerData.instance;
            _netClient.UpdateManager.SetRespawn(pd.respawnScene, pd.respawnMarkerName, pd.respawnType, (byte) pd.mapZone);
            _lastPlayerData.respawnScene = pd.respawnScene;
            _lastPlayerData.respawnMarkerName = pd.respawnMarkerName;
            _lastPlayerData.respawnType = pd.respawnType;
            _lastPlayerData.mapZone = pd.mapZone;
            return;
        }

        Func<byte[]> toUseEncodeFunc;
        // Previous v25 hosts still consume these two counters as deltas.
        var additive = varProps.Additive || !Cutscenes.Enabled && name is ("guardiansDefeated" or "mrMushroomState");
        if (additive && deltaEncodeFunc != null) {
            toUseEncodeFunc = deltaEncodeFunc;
            
            Logger.Debug($"Sending \"{name}\" as save update (additive)");
        } else {
            toUseEncodeFunc = encodeFunc;
            
            Logger.Debug($"Sending \"{name}\" as save update");
        }

        _netClient.UpdateManager.SetSaveUpdate(
            index,
            toUseEncodeFunc.Invoke()
        );
        if (name == nameof(PlayerData.hasShadowDash) && PlayerData.instance.hasShadowDash)
            _netClient.UpdateManager.TraceSession("cloak-queued", _entityManager.LocalPeer, _netClient.UpdateManager.Room);
    }

    /// <summary>
    /// Called every unity update. Used to check for changes in the GeoRock/PersistentInt/PersistentBool FSMs.
    /// </summary>
    private void OnUpdatePersistents() {
        if (AwaitingAdmission) return;
        using var enumerator = _persistentFsmData.GetEnumerator();

        while (enumerator.MoveNext()) {
            var persistentFsmData = enumerator.Current;
            if (persistentFsmData == null) {
                continue;
            }

            if (persistentFsmData.IsInt) {
                var value = persistentFsmData.GetCurrentInt.Invoke();
                if (value == persistentFsmData.LastIntValue) {
                    continue;
                }

                persistentFsmData.LastIntValue = value;

                var itemData = persistentFsmData.PersistentItemKey;

                Logger.Info($"Value for {itemData} changed to: {value}");

                if (!_netClient.IsConnected) {
                    continue;
                }

                if (SaveDataMapping.GeoRockBools.TryGetValue(itemData, out var shouldSync) && shouldSync) {
                    if (!_entityManager.IsSceneHost) {
                        Logger.Info(
                            $"Not scene host, not sending geo rock save update ({itemData.Id}, {itemData.SceneName})");
                        continue;
                    }
                    
                    if (!SaveDataMapping.GeoRockIndices.TryGetValue(itemData, out var index)) {
                        Logger.Info(
                            $"Cannot find geo rock save data index, not sending save update ({itemData.Id}, {itemData.SceneName})");
                        continue;
                    }

                    Logger.Info($"Sending geo rock ({itemData.Id}, {itemData.SceneName}) as save update");

                    _netClient.UpdateManager.SetSaveUpdate(
                        index,
                        [(byte) value]
                    );
                } else if (
                    SaveDataMapping.PersistentIntVarProperties.TryGetValue(itemData, out var varProps) && 
                    varProps.Sync
                ) {
                    // If we should do the scene host check and the player is not scene host, skip sending
                    if (!varProps.IgnoreSceneHost && !_entityManager.IsSceneHost) {
                        Logger.Info(
                            $"Not scene host, not sending persistent int save update ({itemData.Id}, {itemData.SceneName})");
                        continue;
                    }

                    if (!SaveDataMapping.PersistentIntIndices.TryGetValue(itemData, out var index)) {
                        Logger.Info(
                            $"Cannot find persistent int save data index, not sending save update ({itemData.Id}, {itemData.SceneName})");
                        continue;
                    }

                    Logger.Info($"Sending persistent int ({itemData.Id}, {itemData.SceneName}) as save update");

                    _netClient.UpdateManager.SetSaveUpdate(
                        index,
                        [(byte) value]
                    );
                } else {
                    Logger.Info("Cannot find persistent int/geo rock data bool, not sending save update");
                }
            } else {
                var value = persistentFsmData.GetCurrentBool.Invoke();
                if (value == persistentFsmData.LastBoolValue) {
                    continue;
                }

                persistentFsmData.LastBoolValue = value;

                var itemData = persistentFsmData.PersistentItemKey;

                Logger.Info($"Value for {itemData} changed to: {value}");
                
                if (!_netClient.IsConnected) {
                    continue;
                }

                if (!SaveDataMapping.PersistentBoolVarProperties.TryGetValue(itemData, out var varProps) ||
                    !varProps.Sync) {
                    Logger.Info(
                        $"Not in persistent bool save data values or false in sync props, not sending save update ({itemData.Id}, {itemData.SceneName})");
                    continue;
                }

                if (varProps.SharedActivation && !value) {
                    continue;
                }
                
                // If we should do the scene host check and the player is not scene host, skip sending
                if (!varProps.IgnoreSceneHost && !_entityManager.IsSceneHost) {
                    Logger.Info(
                        $"Not scene host, not sending persistent bool save update ({itemData.Id}, {itemData.SceneName})");
                    continue;
                }

                if (_entityManager.Shades.Purchase is { Enabled: true, MixedQuests: true } &&
                    NailEconomy.IsPaidMachine(itemData.SceneName, itemData.Id)) continue;

                if (!SaveDataMapping.PersistentBoolIndices.TryGetValue(itemData, out var index)) {
                    Logger.Info(
                        $"Cannot find persistent bool save data index, not sending save update ({itemData.Id}, {itemData.SceneName})");
                    continue;
                }

                if (_fragment?.Source == index) continue;
                Logger.Info($"Sending persistent bool ({itemData.Id}, {itemData.SceneName}) as save update");

                _netClient.UpdateManager.SetSaveUpdate(
                    index,
                    BitConverter.GetBytes(value)
                );
            }
        }
    }

    /// <summary>
    /// Called every unity update. Used to check for changes in non-primitive variables in the PlayerData.
    /// </summary>
    private void OnUpdateCompounds() {
        if (AwaitingAdmission) return;
        void CheckUpdates<TVar, TCheck>(
            FieldInfo[] fields,
            Dictionary<string, TCheck> checkDict,
            Func<TVar, TCheck> newCheckFunc,
            Func<TCheck, TCheck, bool> changeFunc,
            Func<object, object, byte[]> deltaEncodeFunc = null,
            Func<TCheck, TCheck> snapshot = null
        ) {
            foreach (var field in fields) {
                var varName = field.Name;
                var currentValue = (TVar) field.GetValue(PlayerData.instance);
                // Get the value with which to check whether this current value is new or not
                // In some cases this is the same value, in others this is a hash of the value
                var currentCheckValue = newCheckFunc.Invoke(currentValue);

                // Check if the dictionary contains the last value to check against
                if (!checkDict.TryGetValue(varName, out var lastCheckValue)) {
                    // If not, we put the value in the dictionary and continue
                    checkDict[varName] = snapshot == null ? currentCheckValue : snapshot(currentCheckValue);
                    continue;
                }

                // Invoke the change function to check whether there is a difference between the current and last value
                if (!changeFunc(currentCheckValue, lastCheckValue)) {
                    continue;
                }

                Logger.Debug($"Compound variable ({varName}) changed value");

                // Since the value changed, we update it in the dictionary
                checkDict[varName] = snapshot == null ? currentCheckValue : snapshot(currentCheckValue);

                if (deltaEncodeFunc == null) {
                    var value = currentValue;
                    CheckSendSaveUpdate(varName, () => EncodeSaveDataValue(value));
                } else {
                    var value = currentValue;
                    var encodeDelta = deltaEncodeFunc;
                    var lastValue = _lastPlayerData.GetVariableInternal<TVar>(varName);

                    CheckSendSaveUpdate(
                        varName,
                        () => EncodeSaveDataValue(value),
                        () => encodeDelta.Invoke(value, lastValue)
                    );

                    // Also update the current value in the PlayerData instance for last values
                    // We copy the value, because otherwise it will be updated whenever the list is updated
                    _lastPlayerData.SetVariableInternal(varName, (TVar) GetCompoundCopy(currentValue));
                }
            }
        }

        CheckUpdates<List<string>, int>(
            _stringLists,
            _listHashes,
            GetListHashCode,
            (hash1, hash2) => hash1 != hash2,
            (currentValue, lastValue) => {
                var currentList = currentValue as List<string>;
                var lastList = lastValue as List<string>;

                // TODO: also allow for negative updates, where something is deleted from the list
                // this also holds for the other two lambdas below
                var deltaList = currentList!.Except(lastList!).ToList();
                
                Logger.Debug($"String list var updated, currentList: {string.Join(", ", currentList)}, lastList: {string.Join(", ", lastList)}, deltaList: {string.Join(", ", deltaList)}");

                return EncodeSaveDataValue(deltaList);
            }
        );

        CheckUpdates<BossSequenceDoor.Completion, BossSequenceDoor.Completion>(
            _sequenceDoors,
            _bsdCompHashes,
            bsdComp => bsdComp,
            (b1, b2) =>
                b1.canUnlock != b2.canUnlock ||
                b1.unlocked != b2.unlocked ||
                b1.completed != b2.completed ||
                b1.allBindings != b2.allBindings ||
                b1.noHits != b2.noHits ||
                b1.boundNail != b2.boundNail ||
                b1.boundShell != b2.boundShell ||
                b1.boundCharms != b2.boundCharms ||
                b1.boundSoul != b2.boundSoul ||
                (b1.viewedBossSceneCompletions?.Count ?? 0) != b2.viewedBossSceneCompletions.Count,
            snapshot: DoorSnapshot
        );

        CheckUpdates<BossStatue.Completion, BossStatue.Completion>(
            _statues,
            _bsCompHashes,
            bsComp => bsComp,
            (b1, b2) =>
                b1.hasBeenSeen != b2.hasBeenSeen ||
                b1.isUnlocked != b2.isUnlocked ||
                b1.completedTier1 != b2.completedTier1 ||
                b1.completedTier2 != b2.completedTier2 ||
                b1.completedTier3 != b2.completedTier3 ||
                b1.seenTier3Unlock != b2.seenTier3Unlock ||
                b1.usingAltVersion != b2.usingAltVersion
        );
        
        CheckUpdates<List<Vector3>, int>(
            _vectorLists,
            _listHashes,
            GetListHashCode,
            (hash1, hash2) => hash1 != hash2,
            (currentValue, lastValue) => {
                var currentList = currentValue as List<Vector3>;
                var lastList = lastValue as List<Vector3>;

                var deltaList = currentList!.Except(lastList!).ToList();
                
                Logger.Debug($"Vector3 list var updated, currentList: {string.Join(", ", currentList)}, lastList: {string.Join(", ", lastList)}, deltaList: {string.Join(", ", deltaList)}");

                return EncodeSaveDataValue(deltaList);
            }
        );
        
        CheckUpdates<List<int>, int>(
            _intLists,
            _listHashes,
            GetListHashCode,
            (hash1, hash2) => hash1 != hash2,
            (currentValue, lastValue) => {
                var currentList = currentValue as List<int>;
                var lastList = lastValue as List<int>;

                var deltaList = currentList!.Except(lastList!).ToList();
                
                Logger.Debug($"Integer list var updated, currentList: {string.Join(", ", currentList)}, lastList: {string.Join(", ", lastList)}, deltaList: {string.Join(", ", deltaList)}");

                return EncodeSaveDataValue(deltaList);
            }
        );
    }

    /// <summary>
    /// Callback method for when a save update is received.
    /// </summary>
    /// <param name="saveUpdate">The save update that was received.</param>
    public void UpdateSaveWithData(SaveUpdate saveUpdate) {
        Logger.Info($"Received save update for index: {saveUpdate.SaveDataIndex}");

        var index = saveUpdate.SaveDataIndex;
        var value = saveUpdate.Value;
        if (index == CharacterRecord.Index) { _entityManager.Shades.AcceptCharacter(value); return; }
        if (index == GodhomeDoor.Index) { Challenges.Receive(value); return; }
        if (index == StoryBallot.Index) { _entityManager.Decisions.Receive(value, _lastPlayerData); return; }
        Progress.Observe(index, value);
        if (index == NailEconomy.TrialDoor) {
            if (_entityManager.Shades.Purchase.MixedQuests)
                _trials.Receive(value, _entityManager.Shades.Gifts.Login, _netClient.UpdateManager.Room);
            return;
        }
        if (index == Finale.Offer) { Cutscenes.Receive(value); return; }
        if (_entityManager.Shades.Purchase.MixedQuests && value is [1] &&
            index == SaveDataMapping.PlayerDataIndices["destroyedNightmareLantern"]) {
            _pendingRewards.Remove(GrimmchildGift.GotCharm);
            if (!PlayerData.instance.destroyedNightmareLantern && PlayerData.instance.gotCharm_40)
                GrimmchildGift.Revoke(PlayerData.instance);
            if (!PlayerData.instance.gotCharm_40) PlayerData.instance.newCharm_40 = false;
            PlayerData.instance.divineInTown = false;
            if (!_entityManager.Decisions.OwnPresentation(StoryBallot.Choice.Banish))
                _saveChanges.QueueStoryPresentation("destroyedNightmareLantern");
        }
        if (_entityManager.Shades.Purchase.MixedQuests && value is [1] &&
            index == SaveDataMapping.PlayerDataIndices["xunFlowerGiven"]) {
            if (PlayerData.instance.xunFlowerGiven) return;
            PlayerData.instance.hasXunFlower = PlayerData.instance.xunFlowerBroken = false;
            if (_lastPlayerData != null) _lastPlayerData.hasXunFlower = _lastPlayerData.xunFlowerBroken = false;
        }
        if (_entityManager.Shades.Purchase.MixedQuests && SaveDataMapping.PlayerDataIndices.TryGetValue(index, out var troupe)) {
            if (troupe == GrimmchildGift.Flames) {
                var scenes = (List<string>) DecodeSaveDataValue(troupe, value);
                value = EncodeSaveDataValue(PlayerData.instance.scenesFlameCollected.Union(scenes).ToList());
            }
            if (troupe is "metGrimm" or "defeatedNightmareGrimm" or "nymmInTown" && value is [1] ||
                troupe == "troupeInTown" && value is [0] ||
                troupe == "nightmareLanternLit" && value is [1] && !PlayerData.instance.nightmareLanternLit ||
                troupe == "brummBrokeBrazier" && value is [1] && !PlayerData.instance.brummBrokeBrazier ||
                troupe == "grimmChildLevel" && value.Length == sizeof(int))
                _saveChanges.QueueStoryPresentation(troupe);
        }
        if (PersonalJournal && SaveDataMapping.PlayerDataIndices.TryGetValue(index, out var progress)) {
            if (progress == "grubsCollected") {
                if (value.Length != sizeof(int) || BitConverter.ToInt32(value, 0) <= PlayerData.instance.grubsCollected) return;
                _saveChanges.QueueStoryPresentation(progress);
            }
            if (progress == "gladeDoorOpened" && value is [1] && !PlayerData.instance.gladeDoorOpened)
                _saveChanges.QueueStoryPresentation(progress);
            if (progress == "scenesGrubRescued") {
                var scenes = (List<string>) DecodeSaveDataValue(progress, value);
                value = EncodeSaveDataValue(PlayerData.instance.scenesGrubRescued.Union(scenes).ToList());
            }
        }
        if (Cutscenes.Enabled && SaveDataMapping.PlayerDataIndices.TryGetValue(index, out var story)) {
            // Reliable batches can be split, coalesced or delivered out of order.
            // Derive immediately on each identity. Bootstrap uses the host snapshot.
            if (story == "guardiansDefeated") return;
            var seal = story is "lurienDefeated" or "hegemolDefeated" or "monomonDefeated";
            if (seal || story is "openedBlackEggDoor" or "crossroadsInfected" or "summonedMonomon" or
                "abyssGateOpened" or "openedBlackEggPath" or "blueVineDoor" or "abyssLighthouse" or "savedCloth" or
                "deepnestBridgeCollapsed" or
                "slyRescued" or "brettaRescued" or "openedMapperShop" or "openedTownBuilding" or
                "tisoEncounteredTown" or "tisoEncounteredBench" or "tisoEncounteredLake" or "zoteRescuedDeepnest" or
                "givenGodseekerFlower" or "whitePalaceSecretRoomVisited" or
                "whitePalaceOrb_1" or "whitePalaceOrb_2" or "whitePalaceOrb_3") {
                if (value is not [1]) return;
                var pd = PlayerData.instance;
                if (!pd.GetBoolInternal(story) &&
                    (story != "givenGodseekerFlower" || !_entityManager.Decisions.OwnPresentation(StoryBallot.Choice.Flower)))
                    _saveChanges.QueueStoryPresentation(story);
                UpdateSaveWithData(index, value);
                if (seal) {
                    pd.guardiansDefeated = SealCount(pd);
                    if (_lastPlayerData != null) _lastPlayerData.guardiansDefeated = pd.guardiansDefeated;
                }
                return;
            }
        }
        if (index == MatchLevel.Index) {
            _entityManager.Shades.Gifts.Match?.Receive(value, ApplyMatch);
            return;
        }
        if (index == GeoGift.Index) { _entityManager.Shades.Gifts.Receive(value); return; }
        if (index == WarriorEssence.OfferIndex) {
            if (Essence?.Graves == true && value is [0]) AbsentEssence.GraveRetry();
            return;
        }
        if (index == WarriorEssence.ReceiptIndex) { Essence?.Receive(value); return; }
        if (Doors.Enabled) {
            if (index == KeyPayments.UpdateIndex) { Doors.Receive(value); return; }
            if (index == KeyPayments.ReplyIndex) { Doors.Denied(value); return; }
            if (SaveDataMapping.PlayerDataIndices.TryGetValue(index, out var flag) && PaidDoor.Find(flag) != null) {
                if (value is [1] && !PlayerData.instance.GetBoolInternal(flag)) {
                    PlayerData.instance.SetBoolInternal(flag, true);
                    _lastPlayerData?.SetBoolInternal(flag, true);
                    if (flag == "openedWaterwaysManhole") _saveChanges.QueueStoryPresentation(flag);
                    Doors.Committed(flag);
                }
                return;
            }
        }

        if (value.Length == 1 && value[0] == 1 &&
            SaveDataMapping.PlayerDataIndices.TryGetValue(index, out var entitlement) &&
            (NpcGrant.IsEntitlement(entitlement) || entitlement == GrimmchildGift.GotCharm)) {
            // The server sends these permanent fields only to the entitled member.
            // This also reaches the campaign host, who otherwise owns their native save.
            _pendingRewards.Add(entitlement);
            return;
        }

        if (index == SaveDataMapping.PlayerDataIndices[ServerSaveData.BossSceneList]) {
            // A newer local unlock may still be unsent. This live access
            // notification must not replace it with an older full snapshot.
            foreach (var name in ServerSaveData.BossScenes(value))
                if (ServerSaveData.IsCampaignStatue(name)) _pendingRewards.Add(name);
            return;
        }
        UpdateSaveWithData(index, value, live: true);
        if (ServerSaveData.StatueFor(index, value) is { } statue) _pendingRewards.Add(statue);
    }

    /// <summary>
    /// Set the save data from the given CurrentSave by overriding all values.
    /// </summary>
    /// <param name="currentSave">The save data to set.</param>
    public void SetSaveWithData(CurrentSave currentSave) {
        PlayableHero.Current?.ProgressChanged();
        if (IsHostingServer && !Server.Save.CampaignFiles.Hosting) {
            Logger.Info("Received current save, but player is hosting, not updating");
            return;
        }
        
        Logger.Info("Received current save, updating...");

        GrimmchildGift.RestoreFlames(currentSave.SaveData);
        foreach (var keyValuePair in currentSave.SaveData) {
            var index = keyValuePair.Key;
            var value = keyValuePair.Value;
            Progress.Observe(index, value);

            UpdateSaveWithData(index, value);
        }
        var pd = PlayerData.instance;
        // A legacy v25 host may send the shared victory but no BossScene
        // name. Merge after the personal list, before native door activation.
        foreach (var name in ServerSaveData.CampaignStatues(currentSave.SaveData))
            if (!pd.unlockedBossScenes.Contains(name)) pd.unlockedBossScenes.Add(name);
        // Also covers a native host image or reconnect before a campaign reload.
        if (!pd.hasMap && Server.MatchProgress.HasRegion(pd.GetBoolInternal)) pd.hasMap = true;
        if (IsHostingServer) ServerSaveData.RetrySeerRewards(pd.GetBoolInternal, name => pd.SetBoolInternal(name, false));
        RestoreRoyalCost(pd);
        RestoreFragmentDisplay(pd);
        // The ritual can remove Divine for this Knight only. Banishment closes
        // the tent globally and leaves the native Town return available.
        if (pd.destroyedNightmareLantern) {
            pd.divineInTown = false;
            pd.nymmInTown = true;
            GrimmchildGift.RestoreMelody(pd);
        }
        // An offline member's stored percentage predates shared victories.
        if (pd.bossDoorStateTier1.completed || pd.bossDoorStateTier2.completed ||
            pd.bossDoorStateTier3.completed || pd.bossDoorStateTier4.completed)
            pd.CountGameCompletion();
    }

    // Inventory selects its "none" description from these first-pickup
    // indicators even when the Knight already has partial pieces. Derive
    // them locally so old receipts and campaigns use the same reader.
    private static void RestoreFragmentDisplay(PlayerData pd) {
        if (pd.heartPieces > 0 || pd.maxHealthBase > 5) pd.heartPieceCollected = true;
        if (pd.vesselFragments > 0 || pd.MPReserveMax > 0) pd.vesselFragmentCollected = true;
    }

    // Native Set Full and Dream_Abyss derive this cost. It is not a mapped
    // field, so apply the same derivation on both receipt and bootstrap.
    private static void RestoreRoyalCost(PlayerData pd) {
        if (pd.royalCharmState == 3) pd.charmCost_36 = 5;
        if (pd.royalCharmState == 4) {
            pd.charmCost_36 = 0;
            pd.gotShadeCharm = true;
        }
    }

    internal void RestoreOwnerMatch(Server.Save.ModSaveFile.SaveData pending, Dictionary<ushort, byte[]> owner) {
        if (pending == null) return;
        var delta = EncodeUtil.ConvertToServerSaveData(pending);
        if (delta.Any(e => !Server.MatchProgress.SelectedGain(e.Key, e.Value, MatchCategory.All) ||
            !owner.TryGetValue(e.Key, out var durable) || !durable.SequenceEqual(e.Value))) return;
        delta.Remove(SaveDataMapping.MatchedMap);
        delta.Remove(SaveDataMapping.MatchedCharms);
        foreach (var pair in delta) ApplyMatch(pair.Key, pair.Value);
        Server.Save.CampaignFiles.OwnerApplied();
    }

    private void ApplyMatch(ushort index, byte[] value) {
        PlayableHero.Current?.ProgressChanged();
        var pd = PlayerData.instance;
        if (SaveDataMapping.PlayerDataIndices.TryGetValue(index, out var field)) {
            if (field is "scenesMapped" or "scenesVisited") {
                // Keep unsent local discoveries out of the server baseline. One
                // room encodes to four bytes too, so merge before comparing ints.
                var local = pd.GetVariableInternal<List<string>>(field);
                UpdateSaveWithData(index, value, approvedMatch: true);
                var received = pd.GetVariableInternal<List<string>>(field);
                pd.SetVariableInternal(field, received.Union(local).ToList());
                return;
            }
            if (value.Length == sizeof(int) && field is not ("heartPieces" or "vesselFragments") &&
                pd.GetIntInternal(field) > BitConverter.ToInt32(value, 0)) return;
        }
        var oldBase = pd.maxHealthBase;
        UpdateSaveWithData(index, value, approvedMatch: true);
        if (field is "heartPieces" or "vesselFragments" or "maxHealthBase" or "MPReserveMax")
            RestoreFragmentDisplay(pd);
        if (index == SaveDataMapping.PlayerDataIndices["royalCharmState"]) RestoreRoyalCost(pd);
        if (pd.maxHealthBase > oldBase) {
            pd.maxHealth += pd.maxHealthBase - oldBase;
            PlayMakerFSM.BroadcastEvent("UPDATE MAX HEALTH");
        }
        if (index == SaveDataMapping.PlayerDataIndices["nailDamage"]) PlayMakerFSM.BroadcastEvent("UPDATE NAIL DAMAGE");
        if (index == SaveDataMapping.PlayerDataIndices["MPReserveMax"]) PlayMakerFSM.BroadcastEvent("MP RESERVE UP");
    }

    /// <summary>
    /// Update the local save with the given data (index and encoded value).
    /// </summary>
    /// <param name="index">The index of the save data.</param>
    /// <param name="encodedValue">A byte array containing the encoded value of the save data.</param>
    /// <param name="live">Only a live change can start a one-time scene performance.</param>
    /// <exception cref="NotImplementedException">Thrown when the type belonging to the save data cannot be decoded
    /// due to a missing implementation.</exception>
    private void UpdateSaveWithData(ushort index, byte[] encodedValue, bool live = false, bool approvedMatch = false) {
        if (index == SaveDataMapping.ClosedFlower) {
            // First-room admission can cross the world delivery after the
            // preview. Only the server's new-member boundary sends this live.
            if (live && !_closedFlower && encodedValue is [1, 0, 0, 0]) {
                _closedFlower = true;
                _saveChanges.MansionPiece = true;
            }
            return;
        }
        if (index == GeoGift.Index || index == GeoGift.ReceiptIndex) return;
        if (index == WarriorEssence.ReceiptIndex) return;
        if (index == KeyPayments.UpdateIndex || KeyPayments.IsReceipt(index)) return;
        if (Doors.Enabled && SaveDataMapping.PlayerDataIndices.TryGetValue(index, out var bootstrapKey) &&
            PaidDoor.IsKey(bootstrapKey)) return; // Personal keys were restored as one receipt before bootstrap.
        if (index == NailEconomy.OfferIndex) {
            if (_entityManager.Shades.Purchase.Enabled && encodedValue is [var grade])
                _entityManager.Shades.Purchase.Acknowledge(grade);
            return;
        }
        if (FixedLootCatalog.Legacy.Contains(index)) {
            if (encodedValue.Length == 1) _entityManager.Shades.Loot.Admit(index, encodedValue[0]);
            return;
        }
        if (FixedLootCatalog.Receipts.ContainsKey(index)) {
            if (_entityManager.Shades.Loot.Enabled && encodedValue.Length == 1)
                _entityManager.Shades.Loot.Acknowledge(index, encodedValue[0]);
            return;
        }
        var pd = PlayerData.instance;
        var sceneData = SceneData.instance;

        if (SaveDataMapping.PlayerDataIndices.TryGetValue(index, out var name)) {
            // The host also receives this personal receipt from its server.
            // Unlock is the game's own idempotent menu action. Never infer
            // eligibility from a room's current score on late admission.
            if (name == BossRoster.OrdealReward) {
                if (encodedValue is [1] && (live || !IsHostingServer)) {
                    pd.ordealAchieved = true;
                    if (_lastPlayerData != null) _lastPlayerData.ordealAchieved = true;
                    MenuStyleUnlock.Unlock("eternalOrdealMenu");
                }
                return;
            }

            if (!(live && SaveDataMapping.BossStatueCompletionVariables.Contains(name)) &&
                CheckPlayerSpecificHosting(SaveDataMapping.PlayerDataVarProperties, name)) {
                return;
            }

            Logger.Info($"Received save update ({index}, {name})");

            var decodedObject = DecodeSaveDataValue(name, encodedValue);

            if (Essence != null) {
                if (name == "greyPrinceDefeats" && decodedObject is int wins) {
                    if (wins < pd.greyPrinceDefeats) return;
                    if (wins > pd.greyPrinceDefeats && SceneUtil.GetCurrentSceneName() == DreamWake.Prince.Room)
                        _saveChanges.QueueStoryPresentation(name);
                }
                if (name == "dungDefenderAwoken" && decodedObject is true && !pd.dungDefenderAwoken &&
                    SceneUtil.GetCurrentSceneName() == DreamWake.Defender.Room)
                    _saveChanges.QueueStoryPresentation(name);
            }
            if ((name is "zoteRescuedBuzzer" or "zoteDead") && decodedObject is bool b && pd.GetBoolInternal(name) != b ||
                name == "zoteDeathPos" && decodedObject is int n && pd.zoteDeathPos != n) {
                _saveChanges.QueueQuestPresentation();
            }
            if (decodedObject is bool decodedBool) {
                if (live && Array.IndexOf(SaveDataMapping.GodhomeUnlocks, name) >= 0) {
                    if (!decodedBool || pd.GetBoolInternal(name)) return;
                    _saveChanges.QueueStoryPresentation(name);
                }
                // Recheck one-shot readers even if this is a reconnect
                // snapshot in an already loaded downstream room.
                if (decodedBool && !pd.GetBoolInternal(name) &&
                    name is "city2_sewerDoor" or "deepnest26b_switch" or "shamanPillar" or
                        "brokenMageWindow" or "openedWaterwaysManhole")
                    _saveChanges.QueueStoryPresentation(name);
                _lastPlayerData?.SetBoolInternal(name, decodedBool);
                pd.SetBoolInternal(name, decodedBool);
            } else if (decodedObject is float decodedFloat) {
                _lastPlayerData?.SetFloatInternal(name, decodedFloat);
                pd.SetFloatInternal(name, decodedFloat);
            } else if (decodedObject is int decodedInt) {
                if (name == "mrMushroomState" && decodedInt > 1 && decodedInt == pd.mrMushroomState + 1)
                    ObservationClient.Instance?.Partners.WitnessMushroom(decodedInt - 1);
                _lastPlayerData?.SetIntInternal(name, decodedInt);
                pd.SetIntInternal(name, decodedInt);
            } else if (decodedObject is string decodedString) {
                _lastPlayerData?.SetStringInternal(name, decodedString);
                pd.SetStringInternal(name, decodedString);
            } else if (decodedObject is Vector3 decodedVec3) {
                _lastPlayerData?.SetVector3Internal(name, decodedVec3);
                pd.SetVector3Internal(name, decodedVec3);
            } else if (decodedObject is List<string> decodedStringList) {
                // First set the new string list hash, so we don't trigger an update and subsequently a feedback loop
                _listHashes[name] = GetListHashCode(decodedStringList);
                _lastPlayerData?.SetVariableInternal(name, (List<string>) GetCompoundCopy(decodedStringList));
                pd.SetVariableInternal(name, decodedStringList);
            } else if (decodedObject is BossSequenceDoor.Completion decodedBsdComp) {
                if (live) decodedBsdComp = MergeDoor(name, decodedBsdComp);
                var recount = live && decodedBsdComp.completed && name != nameof(PlayerData.bossDoorStateTier5) &&
                    !pd.GetVariableInternal<BossSequenceDoor.Completion>(name).completed;
                // First set the new bsdComp obj in the dict, so we don't trigger an update and subsequently a
                // feedback loop
                _bsdCompHashes[name] = DoorSnapshot(decodedBsdComp);
                _lastPlayerData?.SetVariableInternal(name, (BossSequenceDoor.Completion) GetCompoundCopy(decodedBsdComp));
                pd.SetVariableInternal(name, decodedBsdComp);
                if (recount) pd.CountGameCompletion();
            } else if (decodedObject is BossStatue.Completion decodedBsComp) {
                if (live) decodedBsComp = MergeStatue(pd.GetVariableInternal<BossStatue.Completion>(name), decodedBsComp);
                // First set the new bsComp obj in the dict, so we don't trigger an update and subsequently a
                // feedback loop
                _bsCompHashes[name] = decodedBsComp;
                _lastPlayerData?.SetVariableInternal(name, (BossStatue.Completion) GetCompoundCopy(decodedBsComp));
                pd.SetVariableInternal(name, decodedBsComp);
                if (live && SceneUtil.GetCurrentSceneName() == "GG_Workshop") _saveChanges.QueueStoryPresentation(name);
            } else if (decodedObject is List<Vector3> decodedVec3List) {
                // First set the new string list hash, so we don't trigger an update and subsequently a feedback loop
                _listHashes[name] = GetListHashCode(decodedVec3List);
                _lastPlayerData?.SetVariableInternal(name, (List<Vector3>) GetCompoundCopy(decodedVec3List));
                pd.SetVariableInternal(name, decodedVec3List);
            } else if (decodedObject is MapZone decodedMapZone) {
                _lastPlayerData?.SetVariableInternal(name, decodedMapZone);
                pd.SetVariableInternal(name, decodedMapZone);
            } else if (decodedObject is List<int> decodedIntList) {
                // First set the new string list hash, so we don't trigger an update and subsequently a feedback loop
                _listHashes[name] = GetListHashCode(decodedIntList);
                _lastPlayerData?.SetVariableInternal(name, (List<int>) GetCompoundCopy(decodedIntList));
                pd.SetVariableInternal(name, decodedIntList);
            } else {
                throw new ArgumentException($"Could not decode type: {decodedObject.GetType()}");
            }
            
            if (!Doors.Enabled || PaidDoor.Find(name) == null) _saveChanges.ApplyPlayerDataSaveChange(name, live);
        }

        if (SaveDataMapping.GeoRockIndices.TryGetValue(index, out var itemData)) {
            if (encodedValue.Length != 1) return;
            var value = encodedValue[0];
            var saved = sceneData.FindMyState(new GeoRockData { id = itemData.Id, sceneName = itemData.SceneName });
            // HKMultiplayerMOD SharedProgress.KeepRockHits: reliable duplicates and
            // reordered updates must not put native hits back into a fixed deposit.
            if (saved != null && saved.hitsLeft < value) return;

            Logger.Info($"Received geo rock save update: {itemData.Id}, {itemData.SceneName}, {value}");

            foreach (var persistentFsmData in _persistentFsmData) {
                var existingItemData = persistentFsmData.PersistentItemKey;

                if (existingItemData.Id == itemData.Id && existingItemData.SceneName == itemData.SceneName) {
                    if (persistentFsmData.GetCurrentInt.Invoke() < value) continue;
                    persistentFsmData.SetCurrentInt.Invoke(value);
                    persistentFsmData.LastIntValue = value;
                }
            }

            sceneData.SaveMyState(new GeoRockData {
                id = itemData.Id,
                sceneName = itemData.SceneName,
                hitsLeft = value
            });
        } else if (SaveDataMapping.PersistentBoolIndices.TryGetValue(index, out itemData)) {
            // As with the Grimm audience, an older committed disappearance
            // can predate the host's local image. Never re-open a native claim.
            // ProjectGrubRewards restores only the released pickup controller.
            // Never grant the item itself or replay a payout at bootstrap.
            if (itemData != SaveDataMapping.GrimmAudience &&
                !(encodedValue is [1] && (SaveDataMapping.Instance.EssenceGhosts.Contains(index) ||
                    SaveDataMapping.IsMaggot(itemData) ||
                    (!live && itemData.SceneName == "Crossroads_38" && itemData.Id is "Reward 5" or "Reward 10" or "Reward 46"))) &&
                CheckPlayerSpecificHosting(SaveDataMapping.PersistentBoolVarProperties, itemData)) {
                return;
            }

            if (SaveDataMapping.PersistentBoolVarProperties[itemData].SharedActivation &&
                (encodedValue.Length != 1 || encodedValue[0] != 1)) {
                return;
            }

            var value = encodedValue[0] == 1;

            Logger.Info($"Received persistent bool save update: {itemData.Id}, {itemData.SceneName}, {value}");

            // A switch that has not started yet reads this from its native PersistentBoolItem.
            sceneData.SaveMyState(new PersistentBoolData {
                id = itemData.Id,
                sceneName = itemData.SceneName,
                activated = value
            });

            if (live && value && itemData.Id == "Battle Scene") _entityManager.RestoreWaitingBattle(itemData);
            if (itemData == CampaignCityVisit.Key) _saveChanges.QueueQuestPresentation();

            foreach (var persistentFsmData in _persistentFsmData) {
                var existingItemData = persistentFsmData.PersistentItemKey;

                if (existingItemData.Id == itemData.Id && existingItemData.SceneName == itemData.SceneName) {
                    Logger.Debug($"Setting last bool value for {existingItemData} to {value}");
                    persistentFsmData.SetCurrentBool.Invoke(value);
                    persistentFsmData.LastBoolValue = value;
                }
            }

            _saveChanges.ApplyPersistentValueSaveChange(itemData);
        } else if (SaveDataMapping.PersistentIntIndices.TryGetValue(index, out itemData)) {
            if (CheckPlayerSpecificHosting(SaveDataMapping.PersistentIntVarProperties, itemData)) {
                return;
            }

            var value = (int) encodedValue[0];
            // Add a special case for the -1 value that some persistent ints might have
            // 255 is never used in the byte space, so we use it for compact networking
            if (value == 255) {
                value = -1;
            }

            Logger.Info($"Received persistent int save update: {itemData.Id}, {itemData.SceneName}, {value}");

            foreach (var persistentFsmData in _persistentFsmData) {
                var existingItemData = persistentFsmData.PersistentItemKey;

                if (existingItemData.Id == itemData.Id && existingItemData.SceneName == itemData.SceneName) {
                    persistentFsmData.SetCurrentInt.Invoke(value);
                    persistentFsmData.LastIntValue = value;
                }
            }

            sceneData.SaveMyState(new PersistentIntData {
                id = itemData.Id,
                sceneName = itemData.SceneName,
                value = value
            });
            
            _saveChanges.ApplyPersistentValueSaveChange(itemData);
        }

        // Do the checks for whether the player is hosting and the received save data is player specific and should
        // thus be ignored. Returns true if the data should be ignored, false otherwise.
        bool CheckPlayerSpecificHosting<TKey>(Dictionary<TKey, SaveDataMapping.VarProperties> dict, TKey value) {
            if (!IsHostingServer || approvedMatch) {
                return false;
            }

            if (!dict.TryGetValue(value, out var varProps)) {
                return true;
            }

            if (varProps.SyncType != SaveDataMapping.SyncType.Player) {
                return false;
            }

            Logger.Info($"Received player specific save update ({index}, {name}), but player is hosting");
            return true;
        }
    }

    /// <summary>
    /// Encode a save data value by first recasting HK/Unity internal types to HKMP types and then using the EncodeUtil.
    /// </summary>
    /// <param name="value">The object to encode, which should be part of save data.</param>
    /// <returns>A byte array containing the encoded data.</returns>
    private static byte[] EncodeSaveDataValue(object value) {
        // First cast HK or Unity internal types to HKMP types, this is to make sure we can use our internal
        // EncodeUtil to encode all types. This util is also used on the server side, where (in the case of the
        // standalone server) we have no reference of HK or Unity internal types
        if (value is Vector3 vector3) {
            value = (Math.Vector3) vector3;
        } else if (value is MapZone mapZone) {
            value = (Serialization.MapZone) mapZone;
        } else if (value is BossStatue.Completion bsCompletion) {
            value = (BossStatueCompletion) bsCompletion;
        } else if (value is BossSequenceDoor.Completion bsdCompletion) {
            value = (BossSequenceDoorCompletion) bsdCompletion;
        } else if (value is List<Vector3> vector3List) {
            value = vector3List.Select(v => (Math.Vector3) v).ToList();
        }

        return EncodeUtil.EncodeSaveDataValue(value);
    }

    /// <summary>
    /// Decode a save data value by first using the EncodeUtil and then recasting HKMP types to HK/Unity internal types. 
    /// </summary>
    /// <param name="name">The name of the save data variable.</param>
    /// <param name="encodedValue">A byte array containing the encoded data.</param>
    /// <returns>The decoded object.</returns>
    private static object DecodeSaveDataValue(string name, byte[] encodedValue) {
        var decodedValue = EncodeUtil.DecodeSaveDataValue(name, encodedValue);
        
        // Now we cast HKMP types to HK or Unity internal types, this is to make sure we can use our internal
        // EncodeUtil to decode all types. This util is also used on the server side, where (in the case of the
        // standalone server) we have no reference of HK or Unity internal types
        if (decodedValue is Math.Vector3 vector3) {
            decodedValue = (Vector3) vector3;
        } else if (decodedValue is Serialization.MapZone mapZone) {
            decodedValue = (MapZone) mapZone;
        } else if (decodedValue is BossStatueCompletion bsCompletion) {
            decodedValue = (BossStatue.Completion) bsCompletion;
        } else if (decodedValue is BossSequenceDoorCompletion bsdCompletion) {
            decodedValue = (BossSequenceDoor.Completion) bsdCompletion;
        } else if (decodedValue is List<Math.Vector3> vector3List) {
            decodedValue = vector3List.Select(v => (Vector3) v).ToList();
        }

        return decodedValue;
    }

    /// <summary>
    /// Get the current save data as a dictionary with mapped indices and encoded values. This returns the global save
    /// data if the <paramref name="server"/> boolean is set. Otherwise, it returns the player save data.
    /// </summary>
    /// <returns>A dictionary with mapped indices and byte-encoded values.</returns>
    public static Dictionary<ushort, byte[]> GetCurrentSaveData(bool server) =>
        Extract(server, PlayerData.instance, SceneData.instance);

    internal static Dictionary<ushort, byte[]> Extract(bool server, PlayerData pd, SceneData sd) {

        var saveData = new Dictionary<ushort, byte[]>();

        void AddToSaveData<TCollection, TLookup>(
            IEnumerable<TCollection> enumerable,
            Func<TCollection, TLookup> keyFunc,
            object syncMapping,
            BiLookup<TLookup, ushort> indexMapping,
            Func<TCollection, object> valueFunc
        ) {
            foreach (var collectionValue in enumerable) {
                var key = keyFunc.Invoke(collectionValue);

                if (syncMapping is Dictionary<TLookup, bool> boolMapping) {
                    if (!boolMapping.TryGetValue(key, out var shouldSync) || !shouldSync) {
                        continue;
                    }

                    // Since all geo rocks are server data, we need to check whether we are actually trying to get
                    // server data or not and continue appropriately
                    if (!server) {
                        continue;
                    }
                } else if (syncMapping is Dictionary<TLookup, SaveDataMapping.VarProperties> syncPropMapping) {
                    if (!syncPropMapping.TryGetValue(key, out var varProps)) {
                        continue;
                    }

                    // Skip values that are not supposed to be synced, or ones that have the property that it is
                    // server data. Since we will not require the hosting player's save data on the server.
                    if (!varProps.Sync) {
                        continue;
                    }

                    // Check whether the sync type corresponds with the server parameter. If it is server data, but
                    // we are trying to get player data, we continue
                    if ((varProps.SyncType == SaveDataMapping.SyncType.Server) != server &&
                        !(key is string name && SaveDataMapping.BossSequenceDoorCompletionVariables.Contains(name))) {
                        continue;
                    }
                }

                if (!indexMapping.TryGetValue(key, out var index)) {
                    continue;
                }

                var value = valueFunc.Invoke(collectionValue);
                if (value is BossSequenceDoor.Completion door) {
                    var part = new BossSequenceDoorCompletion();
                    if (server) part.IncludeWorld((BossSequenceDoorCompletion) door);
                    else part.IncludePersonal((BossSequenceDoorCompletion) door);
                    value = part;
                }

                saveData.Add(index, EncodeSaveDataValue(value));
            }
        }

        AddToSaveData(
            typeof(PlayerData).GetFields(),
            fieldInfo => fieldInfo.Name,
            SaveDataMapping.PlayerDataVarProperties,
            SaveDataMapping.PlayerDataIndices,
            fieldInfo => fieldInfo.GetValue(pd)
        );

        AddToSaveData(
            sd.geoRocks,
            geoRock => new PersistentItemKey {
                Id = geoRock.id,
                SceneName = geoRock.sceneName
            },
            SaveDataMapping.GeoRockBools,
            SaveDataMapping.GeoRockIndices,
            geoRock => geoRock.hitsLeft
        );

        AddToSaveData(
            sd.persistentBoolItems,
            boolData => new PersistentItemKey {
                Id = boolData.id,
                SceneName = boolData.sceneName
            },
            SaveDataMapping.PersistentBoolVarProperties,
            SaveDataMapping.PersistentBoolIndices,
            boolData => boolData.activated
        );

        AddToSaveData(
            sd.persistentIntItems,
            intData => new PersistentItemKey {
                Id = intData.id,
                SceneName = intData.sceneName
            },
            SaveDataMapping.PersistentIntVarProperties,
            SaveDataMapping.PersistentIntIndices,
            intData => intData.value
        );
        
        return saveData;
    }

    /// <summary>
    /// Get the hash code of the combined values in a list.
    /// </summary>
    /// <param name="list">The list to calculate the hash code for.</param>
    /// <returns>The XOR of the item hashes, or zero for an empty list.</returns>
    private static int GetListHashCode<T>(List<T> list) {
        var hash = 0;
        foreach (var item in list) hash ^= item.GetHashCode();
        return hash;
    }

    /// <summary>
    /// Get a copy of the given object for compound objects in the PlayerData, such as string lists, integer lists,
    /// completion for boss sequences or boss doors, etc.
    /// </summary>
    /// <param name="value">The object value to get a copy from.</param>
    /// <returns>The copy of the given value.</returns>
    /// <exception cref="ArgumentException">Thrown when a copy cannot be made, due to the given value being null or
    /// of a non-compound or non-PlayerData type.</exception>
    private static object GetCompoundCopy(object value) {
        if (value == null) {
            throw new ArgumentException("Cannot get copy of null");
        }
        
        if (value is List<string> stringListValue) {
            return new List<string>(stringListValue);
        }

        if (value is List<int> intListValue) {
            return new List<int>(intListValue);
        }
        
        if (value is List<Vector3> vecListValue) {
            return new List<Vector3>(vecListValue);
        }

        if (value is BossSequenceDoor.Completion bsdComp) {
            return new BossSequenceDoor.Completion {
                canUnlock = bsdComp.canUnlock,
                unlocked = bsdComp.unlocked,
                completed = bsdComp.completed,
                allBindings = bsdComp.allBindings,
                noHits = bsdComp.noHits,
                boundNail = bsdComp.boundNail,
                boundShell = bsdComp.boundShell,
                boundCharms = bsdComp.boundCharms,
                boundSoul = bsdComp.boundSoul,
                viewedBossSceneCompletions = bsdComp.viewedBossSceneCompletions == null 
                    ? [] 
                    : [..bsdComp.viewedBossSceneCompletions]
            };
        }

        if (value is BossStatue.Completion bsComp) {
            return new BossStatue.Completion {
                hasBeenSeen = bsComp.hasBeenSeen,
                isUnlocked = bsComp.isUnlocked,
                completedTier1 = bsComp.completedTier1,
                completedTier2 = bsComp.completedTier2,
                completedTier3 = bsComp.completedTier3,
                seenTier3Unlock = bsComp.seenTier3Unlock,
                usingAltVersion = bsComp.usingAltVersion
            };
        }

        throw new ArgumentException($"Cannot get copy of value with type: {value.GetType()}");
    }
}
