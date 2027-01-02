using System.Collections.Generic;
using System.Linq;
using Hkmp.Collection;
using Hkmp.Logging;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace Hkmp.Game.Client.Save; 

/// <summary>
/// Serializable data class that stores mappings for what scene data should be synchronised and their indices used for networking.
/// </summary>
internal class SaveDataMapping {
    /// <summary>
    /// The file path of the embedded resource file for save data.
    /// </summary>
    private const string SaveDataFilePath = "Hkmp.Resource.save-data.json";

    // Native SetPlayerDataBool writers for irreversible campaign events.
    // Either Knight can interact, independently of the room's simulation lease.
    // Location/rescue fields follow HKMultiplayerMOD CharacterData.WorldSince049
    // (MIT). Only authored sources, never a listener's page, visit or inventory.
    private static readonly Dictionary<string, string[]> QuestSources = new() {
        ["hegemolDefeated"] = ["Dream_Guardian_Hegemol"],
        ["lurienDefeated"] = ["Dream_Guardian_Lurien"],
        ["monomonDefeated"] = ["Dream_Guardian_Monomon"],
        ["crossroadsInfected"] = ["Abyss_21"],
        ["openedBlackEggDoor"] = ["Room_temple"],
        ["brokenMageWindow"] = ["Ruins1_30"],
        ["shamanPillar"] = ["Crossroads_06"],
        ["abyssGateOpened"] = ["Abyss_06_Core"],
        ["openedBlackEggPath"] = ["Abyss_06_Core"],
        ["blueVineDoor"] = ["Abyss_06_Core"],
        ["steppedBeyondBridge"] = ["Deepnest_01"],
        ["deepnestBridgeCollapsed"] = ["Deepnest_01"],
        ["deepnestWall"] = ["Deepnest_01", "Fungus2_20"],
        ["bathHouseWall"] = ["Ruins_Bathhouse"],
        ["brokeMinersWall"] = ["Mines_05"],
        ["zoteStatueWallBroken"] = ["GG_Workshop"],
        ["summonedMonomon"] = ["Fungus3_archive_02"],
        ["whitePalaceSecretRoomVisited"] = ["White_Palace_08"],
        ["whitePalaceOrb_1"] = ["White_Palace_02"],
        ["whitePalaceOrb_2"] = ["White_Palace_15"],
        ["whitePalaceOrb_3"] = ["White_Palace_14"],
        ["gotBrummsFlame"] = ["Room_spider_small"],
        ["metGrimm"] = ["Grimm_Main_Tent"],
        ["foughtGrimm"] = ["Grimm_Main_Tent"],
        ["defeatedNightmareGrimm"] = ["Grimm_Nightmare"],
        ["gladeDoorOpened"] = ["RestingGrounds_07"],
        ["xunFlowerGiven"] = ["Fungus3_49"],
        ["clothEnteredTramRoom"] = ["Abyss_17"],
        ["savedCloth"] = ["Abyss_17"],
        ["clothInTown"] = ["Abyss_17"],
        ["clothLeftTown"] = ["Town"],
        ["quirrelLeftStation"] = ["Fungus2_01"],
        ["slyRescued"] = ["Room_ruinhouse"],
        ["brettaRescued"] = ["Fungus2_23"],
        ["brettaLeftTown"] = [DreamWake.Prince.Room],
        ["tisoEncounteredTown"] = ["Town"],
        ["tisoEncounteredBench"] = ["Crossroads_47"],
        ["tisoEncounteredLake"] = ["Crossroads_50"],
        ["tisoEncounteredColosseum"] = ["Room_Colosseum_02"],
        ["clothGhostSpoken"] = ["Fungus3_23"],
        ["clothEncounteredQueensGarden"] = ["Fungus3_04", "Fungus3_13", "Fungus3_34"],
        ["quirrelEpilogueCompleted"] = ["Crossroads_50"],
        ["quirrelMantisEncountered"] = ["Fungus2_14"],
        ["zoteSpokenCity"] = ["Ruins1_06"],
        ["zoteRescuedDeepnest"] = ["Deepnest_33", "Room_Colosseum_01"],
        ["givenGodseekerFlower"] = ["GG_Waterways"],
        ["openedTownBuilding"] = ["Room_Town_Stag_Station"],
        ["openedStagNest"] = [
            "Abyss_22", "Cliffs_03", "Crossroads_47", "Deepnest_09",
            "Fungus1_16_alt", "Fungus2_02", "Fungus3_40", "RestingGrounds_09",
            "Room_Town_Stag_Station", "Ruins1_29", "Ruins2_08"
        ],
        ["openedMapperShop"] = [
            "Abyss_04", "Cliffs_01", "Crossroads_06", "Crossroads_10_boss",
            "Crossroads_33", "Deepnest_01b", "Deepnest_East_03", "Fungus1_06",
            "Fungus1_24", "Fungus2_18", "Fungus2_25", "Fungus3_25",
            "Mines_30", "Ruins1_31", "Waterways_09"
        ]
    };

    internal static string[] NativeQuestFlagScenes(string field) =>
        field != null && QuestSources.TryGetValue(field, out var sources) ? sources : null;

    /// <summary>
    /// The static instance of the mapping.
    /// </summary>
    [JsonIgnore]
    private static SaveDataMapping _instance;
    
    /// <inheritdoc cref="_instance"/>
    [JsonIgnore]
    public static SaveDataMapping Instance {
        get {
            if (_instance == null) {
                _instance = FileUtil.LoadObjectFromEmbeddedJson<SaveDataMapping>(SaveDataFilePath);
                _instance.Initialize();
            }

            return _instance;
        }
    }

    /// <summary>
    /// Dictionary mapping player data variable names to variable properties (containing for example whether they
    /// should be synchronised).
    /// </summary>
    [JsonProperty("playerData")]
    public Dictionary<string, VarProperties> PlayerDataVarProperties { get; private set; }
    
    /// <summary>
    /// Bi-directional lookup that maps save data names and their indices.
    /// </summary>
    [JsonIgnore]
    public BiLookup<string, ushort> PlayerDataIndices { get; private set; }

    internal static readonly PersistentItemKey WatcherClear = new() {
        SceneName = "Ruins2_03", Id = "Battle Control"
    };

    // The native gate and the personal Journal both read killedInfectedKnight.
    // Only the encounter transaction can write the campaign half of that decision.
    internal static readonly PersistentItemKey VesselClear = new() {
        SceneName = "Abyss_19", Id = "Encounter/BrokenVessel"
    };

    // Only irreversible, one-to-one persistent switches with a dedicated
    // Player Data? write. Use the serialized scene here, not the physical one.
    internal static readonly Dictionary<PersistentItemKey, string> SwitchFlags = new() {
        [new() { SceneName = BossRoster.DefenderRoom, Id = "Waterways_Crank_Lever" }] = "waterwaysAcidDrained",
        [new() { SceneName = "Abyss_Lighthouse_room", Id = "Ruins Lever" }] = "abyssLighthouse",
        [new() { SceneName = "Ruins_House_03", Id = "Ruins Lever" }] = "city2_sewerDoor",
        [new() { SceneName = "Deepnest_26b", Id = "Ruins Lever Remade" }] = "deepnest26b_switch",
        [new() { SceneName = "Ruins1_05", Id = "Ruins Lever 3" }] = "ruins1_5_tripleDoor"
    };

    static SaveDataMapping() {
        foreach (var (key, field) in SwitchFlags) QuestSources.Add(field, [ActivationRoom(key)]);
    }

    internal static readonly PersistentItemKey HiveClear = new() {
        SceneName = BossRoster.HiveRoom, Id = "Encounter/HiveKnight"
    };

    // This guard's personal Journal bit also hides the fight and reveals
    // the corpse on return. Store only that world decision here.
    internal static readonly PersistentItemKey LurkerClear = new() {
        SceneName = OrdinaryArenaScenes.LurkerRoom, Id = OrdinaryArenaScenes.Controller(OrdinaryArenaScenes.LurkerRoom)
    };

    // The bow opens an individual conversation, even if a teammate then
    // moves the whole troupe on to level three. End 2 is its native claim.
    internal static readonly PersistentItemKey GrimmAudience = new() {
        SceneName = BossRoster.Tent, Id = "NpcJourney/Defeated NPC"
    };

    // The separate room serializes its Battle Scene and lever against
    // the parent City room. Both indices already exist in the save contract.
    internal static readonly PersistentItemKey SanctumClear = new() {
        SceneName = "Ruins1_31", Id = OrdinaryArenaScenes.Controller("Ruins1_31b")
    };

    internal static PersistentItemKey WaveKey(string scene) => scene == "Ruins1_31b" ? SanctumClear :
        new PersistentItemKey { SceneName = scene, Id = OrdinaryArenaScenes.Controller(scene) };

    internal static PersistentItemKey BattleKey(string room) => room switch {
        BossRoster.VesselRoom => VesselClear,
        BossRoster.HiveRoom => HiveClear,
        BossRoster.WatcherRoom => WatcherClear,
        BossRoster.GuardianRoom or BossRoster.EnragedRoom or BossRoster.GardensRoom or BossRoster.NoskRoom or
            BossRoster.CollectorRoom or BossRoster.GruzRoom or BossRoster.MawlekRoom =>
            new PersistentItemKey { SceneName = room, Id = "Battle Scene" },
        _ => null
    };

    // Two world readers for one permanent victory. In particular, the
    // Mines_18 additive loader uses Battle Scene, not the rematch prerequisite
    // defeatedMegaBeamMiner. Personal Journal kills are never evidence here.
    internal static readonly Dictionary<PersistentItemKey, string> BattleFlags = new() {
        [BattleKey(BossRoster.GuardianRoom)] = BossRoster.GuardianClear,
        [BattleKey(BossRoster.CollectorRoom)] = "collectorDefeated",
        [BattleKey(BossRoster.MawlekRoom)] = "mawlekDefeated",
        [BattleKey(BossRoster.GruzRoom)] = "giantFlyDefeated"
    };

    // HealthManager saves its own isDead bit on these permanent actors.
    // It is an effect of the encounter clear, never a source of victory.
    internal static readonly Dictionary<PersistentItemKey, PersistentItemKey> BattleBodies = new() {
        [BattleKey(BossRoster.GuardianRoom)] = new() { SceneName = BossRoster.GuardianRoom, Id = "Mega Zombie Beam Miner (1)" },
        [BattleKey(BossRoster.EnragedRoom)] = new() { SceneName = BossRoster.EnragedRoom, Id = "Zombie Beam Miner Rematch" },
        [BattleKey(BossRoster.MawlekRoom)] = new() { SceneName = BossRoster.MawlekRoom, Id = "Mawlek Body" }
    };

    // Non-wave Battle Control rooms whose Activate quick-opens an initially
    // closed gate. These use the normal persistent item, not a Boss outcome.
    internal static bool GuardCleared(string room) =>
        room is "Fungus1_21" or "Ruins2_01" or "Fungus3_39" or "Waterways_09" &&
        BattleCleared(new PersistentItemKey { SceneName = room, Id = "Battle Scene" });

    internal static bool BattleCleared(PersistentItemKey key) => key != null &&
        SceneData.instance?.FindMyState(new PersistentBoolData { sceneName = key.SceneName, id = key.Id })?.activated == true;

    // Only matching native journal triplets and the three CountJournalEntries totals.
    // HKMultiplayerMOD f982e76b CharacterData: SharedUntil026, DialogueFields
    // and NpcPresenceFields (MIT, Yesid Robayo). Preserve H43 relocation and
    // the T61 brettaState world increment. Only the heard/seen records move.
    private static readonly string[] PersonalNpcFields = [
        "bankerTheft", "bankerTheftCheck",
        "zote", "zoteSpokenColosseum", "metQuirrel", "quirrelEggTemple", "quirrelSlugShrine",
        "quirrelMines", "tisoShieldConvo", "miner", "givenWhiteLadyFlower", "mossCultist",
        "givenEmilitiaFlower", "brettaSeenBench", "brettaSeenBed", "brettaSeenBenchDiary", "brettaSeenBedDiary"
    ];

    internal static readonly string[] PersonalEvents = [
        BossRoster.OrdealReward, "slugEncounterComplete"
    ];

    internal IEnumerable<string> FormerWorldFields => PersonalNpcFields;

    internal static readonly PersistentItemKey SpaCocoon = new() { SceneName = "GG_Spa", Id = "Health Cocoon (1)" };
    internal static readonly string[] GodhomeUnlocks = [
        "bossDoorCageUnlocked", "finalBossDoorUnlocked", "blueRoomDoorUnlocked", "blueRoomActivated"
    ];

    internal readonly HashSet<ushort> JournalFields = new();
    internal readonly List<ushort> TowerBottles = new();
    internal readonly HashSet<ushort> MixedFields = new();
    internal ushort ClosedFlower { get; private set; }
    internal ushort MatchedMap { get; private set; }
    internal ushort MatchedCharms { get; private set; }

    // HKMultiplayerMOD CharacterData.Numbered and its fragile charm range
    // (MIT, Yesid Robayo). Append after all previous v25 indices.
    private static IEnumerable<string> Numbered(string prefix, int from, int to) =>
        Enumerable.Range(from, to - from + 1).Select(i => prefix + i);


    // v25 already stored the two T61 ending entries per member.
    internal bool RequiresJournalOffer(ushort index, string name) =>
        JournalFields.Contains(index) && !name.EndsWith("HollowKnight", System.StringComparison.Ordinal) &&
        !name.EndsWith("FinalBoss", System.StringComparison.Ordinal);

    // A character overlay from an older save is not a second world authority.
    // Split door records are assembled by ProjectDoors after the overlay.
    internal bool WorldOwned(ushort index) {
        if (PlayerDataIndices.TryGetValue(index, out var field))
            return PlayerDataVarProperties[field] is { Sync: true, SyncType: SyncType.Server };
        if (PersistentBoolIndices.TryGetValue(index, out var item))
            return PersistentBoolVarProperties[item] is { Sync: true, SyncType: SyncType.Server };
        if (PersistentIntIndices.TryGetValue(index, out item))
            return PersistentIntVarProperties[item] is { Sync: true, SyncType: SyncType.Server };
        return GeoRockIndices.ContainsSecond(index);
    }

    internal void RemoveLegacyPersonalFields(Dictionary<ushort, byte[]> data) {
        foreach (var index in JournalFields) data.Remove(index);
        foreach (var index in MixedFields) data.Remove(index);
        // In particular Deepnest_38 was once stored with the world. A shared
        // disappearance cannot establish which player took a fragment.
        foreach (var index in FragmentPickups) data.Remove(index);
        // A stale world image cannot supply a fragment, ending or P5 qualification.
        data.Remove(PlayerDataIndices["royalCharmState"]);
        data.Remove(PlayerDataIndices["gotKingFragment"]);
        data.Remove(PlayerDataIndices["gotQueenFragment"]);
        data.Remove(PlayerDataIndices["gotCharm_36"]);
        data.Remove(PlayerDataIndices["equippedCharm_36"]);
    }

    // Audited persistent Switch Control family with three OPEN targets. Unlike the
    // Palace orbs or the Hall roof these have a conventional Hit -> Open sequence.
    internal static bool IsMechanicalLever(string id) =>
        id.StartsWith("Mines Lever", System.StringComparison.Ordinal) ||
        id.StartsWith("Ruins Lever", System.StringComparison.Ordinal) ||
        id == "Waterways_Crank_Lever";

    // The 39 break_floor shortcuts check the *local* Hero Range.
    // Exclude Break Floor 1, which has a different terminal sequence.
    internal static bool IsOneWayWall(string id) =>
        id is "One Way Wall" or "One Way Wall (1)" or "One Way Wall (2)";

    // The 55 registered breakable_wall_v2 keys. The Hall of Gods and
    // the grate use the same Pause Frame -> PD Bool? -> Break path.
    internal static bool IsBreakableWall(string id) =>
        id.StartsWith("Breakable Wall", System.StringComparison.Ordinal) ||
        id is "Breakable Grate" or "Zote_Break_wall";

    // Three authored persistent keys belong to a different physical room.
    internal static string ActivationRoom(PersistentItemKey key) => (key.SceneName, key.Id) switch {
        ("Ruins1_05", "Ruins Lever 2" or "Ruins Lever 3") => "Ruins1_05c",
        ("Ruins1_31", "Ruins Lever") => "Ruins1_31b",
        _ => key.SceneName
    };

    internal static bool IsGrub(PersistentItemKey key) =>
        key.Id is "Grub Bottle" or "Grub Bottle (1)" or "Grub Bottle 2" or "Grub Bottle 3";

    // HKMultiplayerMOD CharacterData.IndividualItemPrefixes / IsIndividualItem
    // (MIT, Yesid Robayo). Only the audited one-time objects in these rooms
    // retain a receipt. Scene ownership still comes from the v25 mapping.
    private static readonly string[] IndividualItemPrefixes = { "Shiny", "Heart Piece", "Reward ", "Poo " };

    internal const string MineEntrance = "Crossroads_45";
    internal const string Miner = "Zombie Myla";
    // Only one authored HealthManager in the mine approach.
    internal const ushort MinerSlot = 0;
    internal static bool HostileMiner(string scene, ushort id) => scene == MineEntrance && id == MinerSlot;
    internal static readonly PersistentItemKey Myla = new() { SceneName = MineEntrance, Id = Miner };

    // The native scene key and the level's GameObject path ID refer to the
    // same one-shot HealthManager. Never add these to the bench reset table.
    internal readonly BiLookup<PersistentItemKey, (string Scene, ushort Id)> PermanentActors = new();

    // Exactly two non-respawning Maggots. Keep their authored keys in the
    // character image, and report only the deaths seen on this room visit.
    internal const string PrayerRoom = "Crossroads_10";
    internal const string PrayerSlug = "Prayer Slug";
    internal static bool IsMaggot(PersistentItemKey key) =>
        key.SceneName == PrayerRoom && key.Id is PrayerSlug or "Prayer Slug (1)";

    // Neither appearance controls a door or another Knight's pickup. One is
    // armed by SHINY PICKED UP, the other by entering the upper loom.
    internal static readonly PersistentItemKey Joni = new() { SceneName = "Cliffs_05", Id = "Ghost Activator" };
    internal static readonly PersistentItemKey Weaver = new() { SceneName = "Deepnest_45_v02", Id = "Last Weaver" };

    internal const string Glade = "RestingGrounds_08";
    internal const string GladeGuard = "Ghost revek";
    internal const string GladeAlarm = "GHOST NPC KILLED";

    // HKMultiplayerMOD 654acaf CharacterData.GhostPrefix / IsIndividualItem
    // (MIT, Yesid Robayo). Include the named variations of the same authored
    // ghost_npc_death → Impact → Kill writer. Leave the Cloth conversation
    // branch, Revek's attacker and Warrior Dreams alone.
    internal static bool EssenceGhost(PersistentItemKey key) => (key.SceneName, key.Id) switch {
        ("Town", "Gravedigger NPC") or ("Fungus3_23", "Cloth Ghost NPC") or
        (BossRoster.HiveRoom, "Vespa NPC") or (Glade, "karina") => true,
        (Glade, _) => key.Id?.StartsWith("Ghost ", System.StringComparison.Ordinal) == true,
        _ => key.Id?.StartsWith("Ghost NPC", System.StringComparison.Ordinal) == true
    };

    internal readonly List<ushort> EssenceGhosts = new();
    internal readonly List<ushort> FragmentPickups = new();
    internal readonly HashSet<string> RewardScenes = new();

    // Only actors with z_Spirit Glade set contribute to Ghosts Alive.
    // Neither karina nor the guard himself is a prerequisite.
    internal bool GladeCleared() {
        foreach (var index in EssenceGhosts) {
            var key = PersistentBoolIndices[index];
            if (key.SceneName == Glade && key.Id is not ("karina" or GladeGuard) && !BattleCleared(key))
                return false;
        }
        return true;
    }

    internal static bool IsPersonalReward(PersistentItemKey key) {
        if (key == Joni || key == Weaver || EssenceGhost(key) || key.Id is "Vessel Fragment" or "Heart Piece") return true;
        if (key.SceneName == "Grimm_Main_Tent" && key.Id == "Shiny Item") return true;
        if (key.SceneName is not ("Crossroads_38" or "Room_Mansion" or "Grimm_Divine" or
            "Room_Queen" or "White_Palace_09") || string.IsNullOrEmpty(key.Id)) return false;
        foreach (var prefix in IndividualItemPrefixes) {
            if (key.Id.StartsWith(prefix, System.StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// Deserialized key-value pairs for the geo rock data in the JSON.
    /// </summary>
#pragma warning disable 0649
    [JsonProperty("geoRocks")]
    private readonly List<KeyValuePair<PersistentItemKey, bool>> _geoRockDataValues;
#pragma warning restore 0649
    
    /// <summary>
    /// Dictionary mapping geo rock item keys to booleans indicating whether they should be synchronised.
    /// </summary>
    [JsonIgnore]
    public Dictionary<PersistentItemKey, bool> GeoRockBools { get; private set; }

    /// <summary>
    /// Bi-directional lookup that maps geo rock names and their indices.
    /// </summary>
    [JsonIgnore]
    public BiLookup<PersistentItemKey, ushort> GeoRockIndices { get; private set; }
    
    /// <summary>
    /// Deserialized key-value pairs for the persistent bool data in the JSON.
    /// </summary>
#pragma warning disable 0649
    [JsonProperty("persistentBoolItems")]
    private readonly List<KeyValuePair<PersistentItemKey, VarProperties>> _persistentBoolsDataValues;
#pragma warning restore 0649
    
    /// <summary>
    /// Dictionary mapping persistent bool item keys to variable properties (containing for example whether they
    /// should be synchronised).
    /// </summary>
    [JsonIgnore]
    public Dictionary<PersistentItemKey, VarProperties> PersistentBoolVarProperties { get; private set; }

    /// <summary>
    /// Bi-directional lookup that maps persistent bool item keys and their indices.
    /// </summary>
    [JsonIgnore]
    public BiLookup<PersistentItemKey, ushort> PersistentBoolIndices { get; private set; }
    
    /// <summary>
    /// Deserialized key-value pairs for the persistent int data in the JSON.
    /// </summary>
#pragma warning disable 0649
    [JsonProperty("persistentIntItems")]
    private readonly List<KeyValuePair<PersistentItemKey, VarProperties>> _persistentIntDataValues;
#pragma warning restore 0649
    
    /// <summary>
    /// Dictionary mapping persistent int item keys to variable properties (containing for example whether they
    /// should be synchronised).
    /// </summary>
    [JsonIgnore]
    public Dictionary<PersistentItemKey, VarProperties> PersistentIntVarProperties { get; private set; }

    /// <summary>
    /// Bi-directional lookup that maps persistent int item keys and their indices.
    /// </summary>
    [JsonIgnore]
    public BiLookup<PersistentItemKey, ushort> PersistentIntIndices { get; private set; }

    /// <summary>
    /// Deserialized list of strings that represent variable names with the type of a string list.
    /// </summary>
    [JsonProperty("stringListVariables")]
    public readonly List<string> StringListVariables;

    /// <summary>
    /// Deserialized list of strings that represent variable names with the type of BossSequenceDoor.Completion.
    /// </summary>
    [JsonProperty("bossSequenceDoorCompletionVariables")]
    public readonly List<string> BossSequenceDoorCompletionVariables;
    
    /// <summary>
    /// Deserialized list of strings that represent variable names with the type of BossStatue.Completion.
    /// </summary>
    [JsonProperty("bossStatueCompletionVariables")]
    public readonly List<string> BossStatueCompletionVariables;

    /// <summary>
    /// Deserialized list of strings that represent variable names with the type of a vector3 list.
    /// </summary>
    [JsonProperty("vectorListVariables")]
    public readonly List<string> VectorListVariables;
    
    /// <summary>
    /// Deserialized list of strings that represent variable names with the type of integer list.
    /// </summary>
    [JsonProperty("intListVariables")]
    public readonly List<string> IntListVariables;

    /// <summary>
    /// Initializes the class by converting the deserialized data fields into the various dictionaries and lookups.
    /// </summary>
    public void Initialize() {
        if (PlayerDataVarProperties == null) {
            Logger.Warn("Player data bools for save data is null");
            return;
        }

        if (_geoRockDataValues == null) {
            Logger.Warn("Geo rock data values for save data is null");
            return;
        }
        
        if (_persistentBoolsDataValues == null) {
            Logger.Warn("Persistent bools data values for save data is null");
            return;
        }
        
        if (_persistentIntDataValues == null) {
            Logger.Warn("Persistent int data values for save data is null");
            return;
        }
        
        PlayerDataIndices = new BiLookup<string, ushort>();
        ushort index = 0;
        foreach (var playerDataBool in PlayerDataVarProperties.Keys) {
            PlayerDataIndices.Add(playerDataBool, index++);
        }

        GeoRockBools = _geoRockDataValues.ToDictionary(kv => kv.Key, kv => kv.Value);
        GeoRockIndices = new BiLookup<PersistentItemKey, ushort>();
        foreach (var geoRockData in GeoRockBools.Keys) {
            GeoRockIndices.Add(geoRockData, index++);
        }

        PersistentBoolVarProperties = _persistentBoolsDataValues.ToDictionary(kv => kv.Key, kv => kv.Value);
        PersistentBoolIndices = new BiLookup<PersistentItemKey, ushort>();
        foreach (var persistentBoolData in PersistentBoolVarProperties.Keys) {
            if (EssenceGhost(persistentBoolData) || IsMaggot(persistentBoolData) ||
                persistentBoolData == Joni || persistentBoolData == Weaver || persistentBoolData == SpaCocoon) {
                var properties = PersistentBoolVarProperties[persistentBoolData];
                properties.SyncType = SyncType.Player;
                properties.IgnoreSceneHost = true;
                if (EssenceGhost(persistentBoolData)) EssenceGhosts.Add(index);
            } else if (IsPersonalReward(persistentBoolData)) {
                RewardScenes.Add(persistentBoolData.SceneName);
                if (persistentBoolData.Id is "Heart Piece" or "Vessel Fragment" &&
                    PersistentBoolVarProperties[persistentBoolData] is { Sync: true, SyncType: SyncType.Player })
                    FragmentPickups.Add(index);
            }
            var path = PersistentBoolVarProperties[persistentBoolData].PermanentActor;
            if (path != 0) PermanentActors.Add(persistentBoolData,
                (persistentBoolData.SceneName, (ushort)(OrdinarySpawnCatalog.Authored | path)));
            PersistentBoolIndices.Add(persistentBoolData, index++);
        }

        PersistentIntVarProperties = _persistentIntDataValues.ToDictionary(kv => kv.Key, kv => kv.Value);
        PersistentIntIndices = new BiLookup<PersistentItemKey, ushort>();
        foreach (var persistentIntData in PersistentIntVarProperties.Keys) {
            PersistentIntIndices.Add(persistentIntData, index++);
        }

        // Campaign personal resources use unused trailing indices, preserving every v25 mapping.
        foreach (var name in new[] { "MPCharge", "MPReserve" }) {
            PlayerDataVarProperties.Add(name, new VarProperties {
                Sync = true, SyncType = SyncType.Player, IgnoreSceneHost = true, VarType = "System.Int32"
            });
            PlayerDataIndices.Add(name, index++);
        }

        // The grant source is distinct from the personal ability flag. Keep all prior v25 indices.
        foreach (var grant in NpcGrant.FreeNailArts) {
            PersistentBoolVarProperties.Add(grant.Key, new VarProperties {
                Sync = true, SyncType = SyncType.Server, IgnoreSceneHost = true
            });
            PersistentBoolIndices.Add(grant.Key, index++);
        }

        // Campaign visit, independent of the personal visitedRuins map field.
        PersistentBoolVarProperties.Add(CampaignCityVisit.Key, new VarProperties {
            Sync = true, SyncType = SyncType.Server
        });
        PersistentBoolIndices.Add(CampaignCityVisit.Key, index++);

        FixedLootCatalog.Register(this, ref index);
        Hkmp.Networking.Packet.Data.KeyPayments.Register(this, ref index);
        Hkmp.Networking.Packet.Data.GeoGift.Register(this, ref index);
        Hkmp.Networking.Packet.Data.WarriorEssence.Register(this, ref index);
        Hkmp.Networking.Packet.Data.Finale.Register(this, ref index);

        // Native Collector room has three independent bottles sharing one map pin.
        foreach (var id in new[] { "Grub Bottle 2", "Grub Bottle 3" }) {
            var key = new PersistentItemKey { SceneName = "Ruins2_11", Id = id };
            PersistentBoolVarProperties.Add(key, new VarProperties { Sync = true, SyncType = SyncType.Server });
            TowerBottles.Add(index);
            PersistentBoolIndices.Add(key, index++);
        }
        foreach (var pair in PersistentBoolVarProperties.Where(pair =>
                     IsGrub(pair.Key) || IsMechanicalLever(pair.Key.Id) ||
                     IsOneWayWall(pair.Key.Id) || IsBreakableWall(pair.Key.Id) ||
                     pair.Key.Id.StartsWith("Vine Platform", System.StringComparison.Ordinal))) {
            pair.Value.SharedActivation = true;
            pair.Value.IgnoreSceneHost = true;
        }

        foreach (var name in PlayerDataVarProperties.Keys.Where(name => name.StartsWith("killed", System.StringComparison.Ordinal))) {
            var suffix = name.Substring(6);
            if (!PlayerDataVarProperties.ContainsKey("kills" + suffix) ||
                !PlayerDataVarProperties.ContainsKey("newData" + suffix)) continue;
            Journal(name);
            Journal("kills" + suffix);
            Journal("newData" + suffix);
        }
        // HKMultiplayerMOD CharacterData.SharedUntil026 (MIT, f982e76b).
        // Keep the existing codec and field IDs, including the individual tiers.
        foreach (var board in NailEconomy.Trials) PlayerDataVarProperties[board.Opened].SyncType = SyncType.Server;
        foreach (var name in FormerWorldFields.Concat(PersonalEvents).Concat(BossStatueCompletionVariables)) {
            var properties = PlayerDataVarProperties[name];
            properties.SyncType = SyncType.Player;
            properties.IgnoreSceneHost = true;
        }

        // Each door has a shared result and a personal no-hit / lock UI record.
        // Either Knight can operate the native lock regardless of scene authority.
        foreach (var name in BossSequenceDoorCompletionVariables.Concat(GodhomeUnlocks))
            PlayerDataVarProperties[name].IgnoreSceneHost = true;

        PlayerDataVarProperties["watcherChandelier"].IgnoreSceneHost = true;
        Journal("journalEntriesCompleted");
        Journal("journalNotesCompleted");
        Journal("journalEntriesTotal");

        // CharacterData (HKMultiplayerMOD, MIT): the Void Heart conversion and
        // Divine custody are individual. WorldSince049 keeps delivery and later
        // flowers with the world, leaving Xun's release and pickup individual.
        foreach (var name in Numbered("brokenCharm_", 23, 25)) {
            PlayerDataVarProperties.Add(name, new VarProperties {
                Sync = true, SyncType = SyncType.Player, IgnoreSceneHost = true, VarType = "System.Boolean"
            });
            MixedFields.Add(index);
            PlayerDataIndices.Add(name, index++);
        }
        MixedFields.Add(PlayerDataIndices["gotShadeCharm"]);
        var shade = PlayerDataVarProperties["gotShadeCharm"];
        shade.SyncType = SyncType.Player;
        shade.IgnoreSceneHost = true;
        PlayerDataVarProperties["extraFlowerAppear"].IgnoreSceneHost = true;
        PlayerDataVarProperties["divineInTown"].IgnoreSceneHost = true;
        foreach (var field in new[] { "grimmChildLevel", GrimmchildGift.Flames, "nightmareLanternAppeared",
                     "nightmareLanternLit", "troupeInTown", "brummBrokeBrazier" })
            PlayerDataVarProperties[field].IgnoreSceneHost = true;
        PlayerDataVarProperties["destroyedNightmareLantern"].IgnoreSceneHost = true;

        // Append to v25. An admission exclusion is not an acquired Mask Shard.
        var closed = new PersistentItemKey { SceneName = "SeamlessCampaign", Id = "FlowerClosedOnAdmission" };
        ClosedFlower = index++;
        PersistentIntIndices.Add(closed, ClosedFlower);
        PersistentIntVarProperties.Add(closed, new VarProperties { SyncType = SyncType.Player });

        // Append after the existing v25 indices. Never reclassify the Journal triplet.
        PersistentBoolVarProperties.Add(VesselClear, new VarProperties { Sync = true, SyncType = SyncType.Server });
        PersistentBoolIndices.Add(VesselClear, index++);
        PersistentBoolVarProperties.Add(HiveClear, new VarProperties { Sync = true, SyncType = SyncType.Server });
        PersistentBoolIndices.Add(HiveClear, index++);
        PersistentBoolVarProperties.Add(GrimmAudience, new VarProperties { Sync = true, SyncType = SyncType.Player });
        PersistentBoolIndices.Add(GrimmAudience, index++);
        PersistentBoolVarProperties.Add(LurkerClear, new VarProperties { Sync = true, SyncType = SyncType.Server });
        PersistentBoolIndices.Add(LurkerClear, index++);
        PersistentBoolVarProperties.Add(Myla, new VarProperties { Sync = true, SyncType = SyncType.Server });
        PersistentBoolIndices.Add(Myla, index++);

        // Server-only provenance. Never put this virtual item into a native scene.
        var matched = new PersistentItemKey { SceneName = "SeamlessCampaign", Id = "MatchedMap" };
        MatchedMap = index++;
        PersistentBoolIndices.Add(matched, MatchedMap);
        PersistentBoolVarProperties.Add(matched, new VarProperties { SyncType = SyncType.Player });
        var charms = new PersistentItemKey { SceneName = "SeamlessCampaign", Id = "MatchedCharms" };
        MatchedCharms = index++;
        PersistentIntIndices.Add(charms, MatchedCharms);
        PersistentIntVarProperties.Add(charms, new VarProperties { SyncType = SyncType.Player });

        void Journal(string name) {
            var properties = PlayerDataVarProperties[name];
            properties.SyncType = SyncType.Player;
            properties.IgnoreSceneHost = true;
            properties.Additive = false;
            JournalFields.Add(PlayerDataIndices[name]);
        }

        // Process special "InitialValue" values in the PlayerData variable properties
        // These values can only be string lists or integers, but are read by the JSON deserializer, which means that
        // they'll be of type JArray or Int64 (long), so we convert them to their proper values
        foreach (var varProps in PlayerDataVarProperties.Values) {
            var initialValue = varProps.InitialValue;
            if (initialValue is JArray jArray) {
                varProps.InitialValue = jArray.ToObject<List<string>>();
            } else if (initialValue is long longValue) {
                varProps.InitialValue = (int) longValue;
            }
        }
    }

    /// <summary>
    /// Properties for save data variables that denote things like whether to synchronise the values.
    /// </summary>
    internal class VarProperties {
        /// <summary>
        /// Whether to sync this value. If true, the variable <seealso cref="SyncType"/> indicates where to store
        /// the synced values.
        /// </summary>
        public bool Sync { get; set; }
        /// <summary>
        /// The sync type of this value. Type Player is used for player specific values and Server is used for
        /// global world specific values.
        /// </summary>
        public SyncType SyncType { get; set; }
        /// <summary>
        /// Whether to ignore the check for scene host when sending/processing a save data for this value.
        /// </summary>
        public bool IgnoreSceneHost { get; set; }
        /// <summary>
        /// Whether this persistent scene bool records a one-way native lever activation.
        /// </summary>
        public bool SharedActivation { get; set; }
        public ushort PermanentActor { get; set; }
        /// <summary>
        /// The type of the variable that holds this value.
        /// </summary>
        public string VarType { get; set; }
        /// <summary>
        /// Whether the value for this variable should be handled additively, i.e. by networking the delta of the
        /// value instead of the actual value. This is used for variables that can be modified by multiple players
        /// at once and thus can have incorrect values due to networking race conditions.
        /// </summary>
        public bool Additive { get; set; }
        /// <summary>
        /// The initial value of the variable if it is not the default for the type. Otherwise, it will be null.
        /// </summary>
        public object InitialValue { get; set; }
    }

    /// <summary>
    /// The sync type for sync properties indicating whether values are global or player specific.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    internal enum SyncType {
        Player,
        Server
    }
}
