using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Logging;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;

namespace Hkmp.Game.Server.Save;

/// <summary>
/// Class that holds save data from a server. This consists of global data relating to the world and individual
/// data specific to each player. This class is only used for storing the save data while the server is running;
/// serialization of this data to the save file is done with <see cref="ModSaveFile"/>.
/// </summary>
internal partial class ServerSaveData {
    internal const string FalseKnightClear = "falseKnightDefeated";
    internal const string FalseKnightStatue = "False Knight Boss Scene";
    internal const string DefenderStatue = "Dung Defender Boss Scene";
    internal const string ArchiveStatue = "Uumuu Boss Scene";
    internal const string MotherStatue = "Flukemarm Boss Scene";
    internal const string WatcherStatue = "Watcher Knights Boss Scene";
    internal const string VesselStatue = "Broken Vessel Boss Scene";
    private static readonly Dictionary<string, string> RoomStatues = new() {
        [BossRoster.WatcherRoom] = WatcherStatue,
        [BossRoster.VesselRoom] = VesselStatue,
        [BossRoster.GuardianRoom] = GuardianStatue,
        [BossRoster.EnragedRoom] = EnragedStatue,
        [BossRoster.GardensRoom] = "Traitor Lord Boss Scene",
        [BossRoster.CollectorRoom] = "Collector Boss Scene",
        [BossRoster.NoskRoom] = "Nosk Boss Scene",
        [BossRoster.HiveRoom] = "Hive Knight Boss Scene",
        [BossRoster.GruzRoom] = "Gruz Boss Scene",
        [BossRoster.MawlekRoom] = "Brooding Mawlek Boss Scene",
    };

    internal static bool IsCampaignStatue(string name) => RoomStatues.ContainsValue(name) ||
        name is FalseKnightStatue or LordsStatue or SoulStatue or DefenderStatue or MotherStatue or ArchiveStatue;

    internal static string StatueFor(ushort index) {
        var data = SaveDataMapping.Instance;
        if (data.PlayerDataIndices.TryGetValue(index, out var flag)) return StatueFor(flag);
        return data.PersistentBoolIndices.TryGetValue(index, out var key) &&
            RoomStatues.TryGetValue(key.SceneName, out var statue) && key == SaveDataMapping.BattleKey(key.SceneName)
            ? statue : null;
    }
    internal const string GuardianStatue = "Crystal Guardian Boss Scene";
    internal const string EnragedStatue = "Crystal Guardian 2 Boss Scene";
    internal const string SoulStatue = "Soul Master Boss Scene";
    internal const string LordsStatue = "Mantis Lords Boss Scene";
    internal static string StatueFor(string clear) => clear switch {
        FalseKnightClear => FalseKnightStatue,
        BossRoster.LordsClear => LordsStatue,
        BossRoster.SoulClear => SoulStatue,
        BossRoster.GuardianClear => GuardianStatue,
        BossRoster.ChargerClear => "Mega Moss Charger Boss Scene",
        BossRoster.BuzzerClear => "Vengefly Boss Scene",
        BossRoster.DefenderClear => DefenderStatue,
        BossRoster.MotherClear => MotherStatue,
        BossRoster.ArchiveClear => ArchiveStatue,
        _ => null
    };
    internal const string BossSceneList = "unlockedBossScenes";

    internal static bool IsSet(Dictionary<ushort, byte[]> data, ushort index) =>
        data.TryGetValue(index, out var value) && value.Length == 1 && value[0] == 1;

    internal bool GrantNpcAbility(string member, NpcGrant grant) {
        if (!PlayerSaveData.TryGetValue(member, out var personal))
            PlayerSaveData[member] = personal = new Dictionary<ushort, byte[]>();
        var indices = SaveDataMapping.Instance.PlayerDataIndices;
        var ability = indices[grant.Ability];
        var baseAbility = indices[NpcGrant.NailArt];
        var changed = !IsSet(personal, ability) || !IsSet(personal, baseAbility);
        if (changed) {
            personal[ability] = [1];
            personal[baseAbility] = [1];
        }
        return CompleteNailArts(personal) || changed;
    }

    private static bool CompleteNailArts(Dictionary<ushort, byte[]> personal) {
        var indices = SaveDataMapping.Instance.PlayerDataIndices;
        var all = indices[NpcGrant.AllNailArts];
        if (IsSet(personal, all) || !NpcGrant.HasAll(field => IsSet(personal, indices[field]))) return false;
        personal[all] = [1];
        return true;
    }

    internal static List<string> BossScenes(byte[] encoded) => encoded == null
        ? new List<string>()
        : (List<string>) EncodeUtil.DecodeSaveDataValue(BossSceneList, encoded);

    internal void GrantStatue(string member, string statue) {
        if (!PlayerSaveData.TryGetValue(member, out var personal))
            PlayerSaveData[member] = personal = new Dictionary<ushort, byte[]>();
        var index = SaveDataMapping.Instance.PlayerDataIndices.GetByFirst(BossSceneList);
        personal.TryGetValue(index, out var previous);
        var scenes = BossScenes(previous);
        if (scenes.Contains(statue)) return;
        scenes.Add(statue);
        personal[index] = EncodeUtil.EncodeSaveDataValue(scenes);
    }

    public OrdinaryWorld OrdinaryWorld { get; set; } = new();
    // Shares the authenticated personal-save key. Only the opaque owner ID is for room actors.
    internal Dictionary<string, PersonalShade> Shades { get; set; } = new();
    internal Dictionary<string, byte[]> Characters { get; set; } = new();
    internal Dictionary<string, EncounterReturn> Returns { get; set; } = new();
    internal bool TeammateShadeRecovery { get; set; } = true;
    internal bool FixedLoot { get; set; }

    // Dream Moth writes each dialogue cursor before the grant, sometimes
    // several states earlier. Reopen only an unfinished permanent reward at
    // login. Never use an ability (possibly matched) to complete dialogue.
    internal static void RetrySeerRewards(System.Func<string, bool> acquired, System.Action<string> retry) {
        if (!acquired("hasDreamNail") || acquired("mothDeparted")) return;
        if (acquired("dreamReward2") && !acquired("gladeDoorOpened")) retry("dreamReward2");
        if (acquired("dreamReward4") && !acquired("gotCharm_30")) retry("dreamReward4");
        if (acquired("dreamReward5b") && !acquired("hasDreamGate")) retry("dreamReward5b");
        if (acquired("dreamReward8") && !acquired("dreamNailUpgraded")) retry("dreamReward8");
    }

    internal void ResumeSeer(string member) {
        if (!PlayerSaveData.TryGetValue(member, out var personal)) return;
        var fields = SaveDataMapping.Instance.PlayerDataIndices;
        RetrySeerRewards(field => IsSet(field == "gladeDoorOpened" ? GlobalSaveData : personal, fields[field]),
            cursor => personal[fields[cursor]] = [0]);
    }

    // Capture the release frontier, not a fictitious collection. These personal
    // offsets overlay the world snapshot and never credit the guest's wallet.
    internal void AdmissionBoundary(Dictionary<ushort, byte[]> data) {
        if (IsGodseeker()) {
            foreach (var item in GodseekerOverrides) data[item.Key] = item.Value;
        }
        var map = SaveDataMapping.Instance;
        // Only first admission reaches here. The global flag alone cannot
        // distinguish an unpaid veteran from someone who spent their Essence.
        var receipt = WarriorEssence.Receipt(data);
        foreach (var pair in WarriorEssence.Warriors) {
            if (GlobalSaveData.TryGetValue(map.PlayerDataIndices[pair.Key], out var defeated) &&
                defeated is [WarriorEssence.Absorbed, 0, 0, 0])
                receipt |= pair.Value.Bit << 24;
        }
        if (receipt != 0) data[WarriorEssence.ReceiptIndex] = System.BitConverter.GetBytes(receipt);
        if (GlobalSaveData.TryGetValue(map.PlayerDataIndices["grubsCollected"], out var rescued)) {
            data[map.PlayerDataIndices["grubRewards"]] = rescued;
            ProjectGrubCharms(data, data);
        }
        if (IsSet(GlobalSaveData, map.PlayerDataIndices["xunFlowerGiven"]))
            data[map.ClosedFlower] = System.BitConverter.GetBytes(1);
        if (!FixedLoot) return;
        foreach (var source in FixedLootCatalog.Sources) {
            if (GlobalSaveData.TryGetValue(source.WorldIndex, out var state) && state.Length == 1 && source.HasRelease(state[0]))
                data[source.LegacyIndex] = state;
        }
    }

    // In Crossroads_38 the King's cursor gates GIVE, while each Reward's
    // Activated bit restores its loose shiny. Keep historical Geo and other
    // milestones closed. Never advance an existing Knight's native queue.
    internal void ProjectGrubCharms(Dictionary<ushort, byte[]> snapshot, Dictionary<ushort, byte[]> personal) {
        var map = SaveDataMapping.Instance;
        var fields = map.PlayerDataIndices;
        if (!GlobalSaveData.TryGetValue(fields["grubsCollected"], out var rescued) || rescued.Length != sizeof(int) ||
            !personal.TryGetValue(fields["grubRewards"], out var cursor) || cursor.Length != sizeof(int)) return;
        var released = System.Math.Min(System.BitConverter.ToInt32(rescued, 0), System.BitConverter.ToInt32(cursor, 0));
        ushort Item(string id) => map.PersistentBoolIndices[new PersistentItemKey { SceneName = "Crossroads_38", Id = id }];
        if (released >= 10 && !IsSet(personal, fields["gotCharm_3"]) && !IsSet(personal, Item("Shiny Item Grubsong")))
            snapshot[Item("Reward 10")] = [1];
        // Grubberfly's native Shiny Control checks the personal charm flag directly.
        if (released >= 46 && !IsSet(personal, fields["gotCharm_35"])) snapshot[Item("Reward 46")] = [1];
    }

    internal void EnableFixedLoot() {
        if (FixedLoot) return;
        // A legacy shared release cannot establish who already picked up its Geo.
        foreach (var source in FixedLootCatalog.Sources) {
            if (GlobalSaveData.TryGetValue(source.WorldIndex, out var state) && state.Length == 1 && source.HasRelease(state[0]))
                GlobalSaveData[source.LegacyIndex] = state;
        }
        FixedLoot = true;
    }

    // Mutations run under the room/save lock. Repeated births compare against the previous
    // generation even when the native scene, marker and parked Geo are identical.
    internal bool BeginShade(string member, uint previous, int storedGeo) {
        Shades.TryGetValue(member, out var last);
        if (storedGeo < 0 || previous == uint.MaxValue || previous != (last?.Generation ?? 0)) return false;
        if (!PlayerSaveData.ContainsKey(member)) PlayerSaveData.Add(member, new Dictionary<ushort, byte[]>());
        Shades[member] = new PersonalShade(last?.Owner ?? System.Guid.NewGuid(), previous + 1,
            storedGeo, ShadeStatus.Living);
        return true;
    }

    // Jiji moves the current Shade, never creates another death. The authored
    // Yes state in Room_Ouiji writes the marker and costs one Rancid Egg.
    internal bool SummonShade(string member, uint generation) {
        if (!Shades.TryGetValue(member, out var life) || life.Status != ShadeStatus.Living ||
            life.Generation != generation || life.Appearance is not { } previous ||
            previous.Scene == ShadeRoster.RitualRoom || !PlayerSaveData.TryGetValue(member, out var data)) return false;

        var indices = SaveDataMapping.Instance.PlayerDataIndices;
        var cost = indices.GetByFirst("rancidEggs");
        if (!data.TryGetValue(cost, out var count)) return false;
        var eggs = (int)EncodeUtil.DecodeSaveDataValue("rancidEggs", count);
        if (eggs < 1) return false;

        var marker = new ShadeAppearance {
            Scene = ShadeRoster.RitualRoom, MapZone = previous.MapZone, X = 25.10169f, Y = 10.59f,
            Stats = (int[])previous.Stats.Clone()
        };
        marker.Stats[System.Array.IndexOf(ShadeAppearance.StatNames, "shadeSpecialType")] = 0;
        PlayerSaveData[member] = new Dictionary<ushort, byte[]>(data) {
            [cost] = EncodeUtil.EncodeSaveDataValue(eggs - 1),
            [indices.GetByFirst("shadeScene")] = EncodeUtil.EncodeSaveDataValue(marker.Scene),
            [indices.GetByFirst("shadePositionX")] = EncodeUtil.EncodeSaveDataValue(marker.X),
            [indices.GetByFirst("shadePositionY")] = EncodeUtil.EncodeSaveDataValue(marker.Y),
            [indices.GetByFirst("shadeSpecialType")] = EncodeUtil.EncodeSaveDataValue(0)
        };
        Shades[member] = life with { Appearance = marker };
        return true;
    }

    internal bool DefeatShade(string member, System.Guid owner, uint generation) {
        if (!Shades.TryGetValue(member, out var current) || current.Owner != owner ||
            current.Generation != generation || current.Status != ShadeStatus.Living) return false;
        Shades[member] = current with { Status = ShadeStatus.AwaitingOwner };
        return true;
    }

    // For a disconnected owner, finish the claim in their saved PlayerData before handing
    // it to the returning client. Preparing a room snapshot must never consume this claim.
    internal bool ClaimShadeOnLogin(string member) {
        if (!Shades.TryGetValue(member, out var shade) || shade.Status != ShadeStatus.AwaitingOwner ||
            !PlayerSaveData.TryGetValue(member, out var personal)) return false;
        var indices = SaveDataMapping.Instance.PlayerDataIndices;
        var wallet = indices.GetByFirst("geo");
        var oldGeo = personal.TryGetValue(wallet, out var bytes) ? (int)EncodeUtil.DecodeSaveDataValue("geo", bytes) : 0;
        var updated = new Dictionary<ushort, byte[]>(personal) {
            // PlayerData.AddGeo clamps the credited wallet to 9,999,999.
            [wallet] = EncodeUtil.EncodeSaveDataValue((int)System.Math.Min(9999999L, (long)oldGeo + shade.StoredGeo)),
            [indices.GetByFirst("geoPool")] = EncodeUtil.EncodeSaveDataValue(0),
            [indices.GetByFirst("shadeScene")] = EncodeUtil.EncodeSaveDataValue("None"),
            [indices.GetByFirst("soulLimited")] = EncodeUtil.EncodeSaveDataValue(false)
        };
        PlayerSaveData[member] = updated;
        Shades[member] = shade with { Status = ShadeStatus.Recovered };
        return true;
    }
    /// <summary>
    /// Name of the variable in PlayerData that denotes a Steel Soul save file.
    /// </summary>
    private const string SteelSoulVarName = "permadeathMode";
    /// <summary>
    /// Name of the variable in PlayerData that denotes a Godseeker save file.
    /// </summary>
    private const string GodseekerVarName = "bossRushMode";
    
    /// <summary>
    /// The file path of the embedded resource file for the Godseeker overrides.
    /// </summary>
    private const string GodseekerFilePath = "Hkmp.Resource.save-data-godseeker.json";
    
    /// <summary>
    /// Save data that is the basis for a Godseeker file and should override player save data when initializing new
    /// save data.
    /// </summary>
    private static readonly Dictionary<ushort, byte[]> GodseekerOverrides;

    /// <summary>
    /// The index that corresponds with the Steel Soul variable.
    /// </summary>
    private static readonly ushort SteelSoulIndex;
    /// <summary>
    /// The index that corresponds with the Godseeker variable.
    /// </summary>
    private static readonly ushort GodseekerIndex;
    
    /// <summary>
    /// The global save data for the server. E.g. broken walls, open doors, etc.
    /// </summary>
    public Dictionary<ushort, byte[]> GlobalSaveData { get; set; }

    /// <summary>
    /// The player specific save data mapped to player's auth keys.
    /// </summary>
    public Dictionary<string, Dictionary<ushort, byte[]>> PlayerSaveData { get; set; }

    /// <summary>
    /// Static constructor for initializing the indices for the Steel Soul and Godseeker variables and the Godseeker
    /// overrides.
    /// </summary>
    static ServerSaveData() {
        if (!SaveDataMapping.Instance.PlayerDataIndices.TryGetValue(SteelSoulVarName, out SteelSoulIndex)) {
            Logger.Warn("Could not find index for steel soul variable");
        }
        
        if (!SaveDataMapping.Instance.PlayerDataIndices.TryGetValue(GodseekerVarName, out GodseekerIndex)) {
            Logger.Warn("Could not find index for godseeker variable");
        }
        
        var deserializedOverrides = FileUtil.LoadObjectFromEmbeddedJson<ModSaveFile.PlayerDataEntries>(GodseekerFilePath);
        GodseekerOverrides = EncodeUtil.ConvertToServerSaveData(new ModSaveFile.SaveData {
            PlayerDataEntries = deserializedOverrides
        });
    }
    
    public ServerSaveData() {
        GlobalSaveData = new Dictionary<ushort, byte[]>();
        PlayerSaveData = new Dictionary<string, Dictionary<ushort, byte[]>>();
    }

    internal static ushort BenchIndex(NailEconomy.Bench bench) =>
        SaveDataMapping.Instance.PersistentBoolIndices[new PersistentItemKey {
            Id = NailEconomy.BenchMachine, SceneName = bench.Scene
        }];

    // A native Battle Scene can close after the principal dies but before
    // the last adds or team wipe. Its local write is not a campaign receipt.
    // RestoreWorld already paired every committed positive, including legacy
    // single-sided victories. Only supplement the host's sparse overlay where
    // BOTH companion flags explicitly say the battle is still outstanding.
    internal static void ProjectBattleRetries(Dictionary<ushort, byte[]> overlay,
        System.Func<string, bool> nativeFlag, System.Func<PersistentItemKey, bool> active) {
        var map = SaveDataMapping.Instance;
        foreach (var (key, field) in SaveDataMapping.BattleFlags) {
            if (!overlay.TryGetValue(map.PlayerDataIndices[field], out var value) ||
                value is not [0] || nativeFlag(field)) continue;
            var battle = map.PersistentBoolIndices[key];
            if (overlay.ContainsKey(battle) || !active(key)) continue;
            overlay[battle] = [0];
            if (SaveDataMapping.BattleBodies.TryGetValue(key, out var body) && active(body))
                overlay.TryAdd(map.PersistentBoolIndices[body], [0]);
        }
    }

    // Both the local host (native campaign load) and the server (encoded
    // records) need these results before any room controllers read them.
    internal static void RestoreWorld(Dictionary<ushort, byte[]> world, System.Func<string, bool> earned) {
        var map = SaveDataMapping.Instance;
        var fields = map.PlayerDataIndices;
        // Restore only equivalent persistent and PlayerData readers. Neither
        // a nearby boss nor a personal kill proves a switch was operated.
        RestorePairs(SaveDataMapping.SwitchFlags);
        RestorePairs(SaveDataMapping.BattleFlags);

        void RestorePairs(Dictionary<PersistentItemKey, string> pairs) {
            foreach (var (key, field) in pairs) {
                var item = map.PersistentBoolIndices[key];
                var flag = fields[field];
                var activated = IsSet(world, item);
                if (activated != IsSet(world, flag)) world[activated ? flag : item] = [1];
            }
        }

        foreach (var (key, body) in SaveDataMapping.BattleBodies) {
            var dead = map.PersistentBoolIndices[body];
            var cleared = IsSet(world, map.PersistentBoolIndices[key]);
            if (cleared != IsSet(world, dead)) world[dead] = [(byte)(cleared ? 1 : 0)];
        }

        // The machine destroys its RestBench in Init unless Activated is
        // already set. Older campaigns may have only the paid PlayerData flag.
        foreach (var bench in NailEconomy.Benches) {
            if (IsSet(world, fields[bench.Opened])) world[BenchIndex(bench)] = [1];
        }

        // HKMultiplayerMOD CharacterData.WorldSince0532. Keep purchased boards.
        foreach (var board in NailEconomy.Trials)
            if (earned(board.Opened)) world[fields[board.Opened]] = [1];

        // Only the defeated guard is shared. Neither an old Simple Key cost
        // nor another character's Journal entry belongs to the arriving Knight.
        if (IsSet(world, fields["killedPaleLurker"]) || earned("killedPaleLurker") || earned("gotLurkerKey"))
            world[map.PersistentBoolIndices[SaveDataMapping.LurkerClear]] = [1];
    }

    // Only use individual records predating world migration.
    internal static void RestorePersonalEvents(Dictionary<ushort, byte[]> world, Dictionary<ushort, byte[]> personal) {
        var map = SaveDataMapping.Instance;
        var fields = map.PlayerDataIndices;
        // A regional map is written before the native First Map? grant.
        // Neither the Quill nor the initial Dirtmouth map proves ownership.
        if (!IsSet(personal, fields["hasMap"]) && MatchProgress.HasRegion(region => IsSet(personal, fields[region])))
            personal[fields["hasMap"]] = [1];
        // In Fungus1_Slug this controls both the emergence and the return
        // pickup. An old world bit cannot identify who saw the scene, but a
        // collected Shape of Unn no longer needs either shiny.
        var slug = fields["slugEncounterComplete"];
        if (world.ContainsKey(slug) && IsSet(personal, fields["gotCharm_28"])) personal.TryAdd(slug, [1]);
        // Only the enabled Get Charm state writes nymmSpoken in Town.
        // Never infer the reward from a conversation bit on its own.
        if (IsSet(world, fields["destroyedNightmareLantern"])) {
            var owns = IsSet(personal, fields[GrimmchildGift.GotCharm]);
            if (IsSet(personal, fields[GrimmchildGift.Nymm]) != owns)
                personal[fields[GrimmchildGift.Nymm]] = [(byte) (owns ? 1 : 0)];
        }
    }

    // Earlier campaigns exposed these records to every then-registered
    // Knight. Preserve the effective values at migration, never on new joins.
    internal void RestoreRecordOwnership() {
        var map = SaveDataMapping.Instance;
        RestoreGodhome();
        RestoreWorld(GlobalSaveData, name => PlayerSaveData.Values.Any(record => IsSet(record, map.PlayerDataIndices[name])));
        // A previous world image is not evidence of either personal kill.
        // Native host and per-member source records remain intact.
        foreach (var key in map.PersistentBoolVarProperties.Keys.Where(SaveDataMapping.IsMaggot))
            GlobalSaveData.Remove(map.PersistentBoolIndices[key]);
        // A shared appearance proves neither who visited the upper loom nor
        // who picked up the Blessing. Retain individual removals separately.
        GlobalSaveData.Remove(map.PersistentBoolIndices[SaveDataMapping.Joni]);
        GlobalSaveData.Remove(map.PersistentBoolIndices[SaveDataMapping.Weaver]);
        foreach (var personal in PlayerSaveData.Values) {
            // A stale member overlay is applied last at bootstrap. Neither
            // half of a campaign victory belongs to a character record.
            foreach (var (key, field) in SaveDataMapping.BattleFlags) {
                personal.Remove(map.PersistentBoolIndices[key]);
                personal.Remove(map.PlayerDataIndices[field]);
            }
            foreach (var (key, body) in SaveDataMapping.BattleBodies) {
                personal.Remove(map.PersistentBoolIndices[key]);
                personal.Remove(map.PersistentBoolIndices[body]);
            }
            // Older campaigns can hold all three receipts without the teaching card.
            CompleteNailArts(personal);
            RestoreRespawn(personal);
        }
        foreach (var board in NailEconomy.Trials) {
            var index = map.PlayerDataIndices[board.Opened];
            foreach (var personal in PlayerSaveData.Values) personal.Remove(index);
        }
        foreach (var member in PlayerSaveData.Values) RestorePersonalEvents(GlobalSaveData, member);
        // No old world bit proves participation in the Ordeal. Never touch
        // the menu styles already unlocked in the local profile.
        foreach (var key in SaveDataMapping.PersonalEvents) GlobalSaveData.Remove(map.PlayerDataIndices[key]);
        foreach (var key in map.FormerWorldFields) {
            var index = map.PlayerDataIndices[key];
            if (!GlobalSaveData.Remove(index, out var prior)) continue;
            foreach (var personal in PlayerSaveData.Values) personal.TryAdd(index, prior);
        }
        // As in CharacterData.OwnsGhosts (654acaf, MIT), preserve the
        // ghosts already missing for these characters. Never pay Essence
        // during upgrade or apply that old bit to a future character.
        foreach (var index in map.EssenceGhosts) {
            if (!GlobalSaveData.Remove(index, out var prior) || prior is not [1]) continue;
            foreach (var personal in PlayerSaveData.Values) personal[index] = prior;
        }
    }

    /// <summary>
    /// Get save data that contains global save data and player specific save data for the player with the given auth
    /// key.
    /// </summary>
    /// <param name="authKey">The auth key that corresponds to the player for the player specific data.</param>
    /// <returns>A dictionary mapping save data indices to byte encoded values.</returns>
    public CurrentSave GetCurrentSaveData(string authKey) {
        var currentSave = new CurrentSave();
        
        if (!PlayerSaveData.TryGetValue(authKey, out var playerSaveData)) {
            if (IsGodseeker()) {
                Logger.Debug("Global server data indicates Godseeker mode, adding overrides for new player data");
                // Obtain a new dictionary with the Godseeker overrides
                playerSaveData = new Dictionary<ushort, byte[]>(GodseekerOverrides);

                // A hosted campaign registers only after a confirmed room entry.
                if (!FixedLoot) PlayerSaveData[authKey] = playerSaveData;
            } else {
                playerSaveData = new Dictionary<ushort, byte[]>();
                currentSave.NewForPlayer = true;

                Logger.Debug("No save data for player yet, marking in CurrentSave");
            }
        }

        var saveData = new Dictionary<ushort, byte[]>(GlobalSaveData);
        // Older saves could contain shared map discovery and personal dialogue
        // without enough information to attribute them to a member.
        var indices = SaveDataMapping.Instance.PlayerDataIndices;
        // CharacterData (HKMultiplayerMOD, MIT). The Ruins1_02 conversation
        // count is personal. Quirrel's world placement has separate flags.
        saveData.Remove(indices["quirrelRuins"]);
        saveData.Remove(indices["sawWoundedQuirrel"]);
        // Both Greet and Never Meet write this flag. A legacy shared bit
        // identifies neither the reader nor the native branch taken.
        saveData.Remove(indices["hornetDenEncounter"]);
        saveData.Remove(indices["hornetAbyssEncounter"]);
        // The Wyrm escape and Hornet rescue follow the individual Brand pickup.
        // A legacy world flag cannot prove another Knight witnessed either sequence.
        saveData.Remove(indices["blizzardEnded"]);
        saveData.Remove(indices["savedByHornet"]);
        saveData.Remove(indices["dreamerScene1"]);
        saveData.Remove(indices["nailsmithSheo"]);
        saveData.Remove(indices["nailsmithConvoArt"]);
        saveData.Remove(indices["nailsmithCorpseAppeared"]);
        saveData.Remove(indices["scenesVisited"]);
        saveData.Remove(indices["scenesMapped"]);
        // Older shared journal entries have no personal author. Restore only
        // the member's own entries below, independently of ending history.
        SaveDataMapping.Instance.RemoveLegacyPersonalFields(saveData);
        foreach (var data in playerSaveData) {
            saveData[data.Key] = data.Value;
        }
        saveData.Remove(SaveDataMapping.Instance.MatchedMap);
        saveData.Remove(SaveDataMapping.Instance.MatchedCharms);
        ProjectDoors(saveData, playerSaveData);
        MatchProgress.ProjectAbilityPickups(playerSaveData, saveData);
        ProjectGrubCharms(saveData, playerSaveData);
        RestoreRespawn(saveData);

        currentSave.SaveData = saveData;

        return currentSave;
    }

    // A pre-batch v25 save can contain the new scene and the previous
    // bench. Use only the recorded scene, never a pickup or a peer's room.
    private static void RestoreRespawn(Dictionary<ushort, byte[]> data) {
        var fields = SaveDataMapping.Instance.PlayerDataIndices;
        if (!data.TryGetValue(fields["respawnScene"], out var room) || room.Length != sizeof(ushort) ||
            !EncodeUtil.TryGetStringName(System.BitConverter.ToUInt16(room, 0), out var scene)) return;
        var marker = fields["respawnMarkerName"];
        var name = data.TryGetValue(marker, out var current) && current.Length == sizeof(ushort) &&
            EncodeUtil.TryGetStringName(System.BitConverter.ToUInt16(current, 0), out var point) ? point : null;

        // Earlier string tables missed Respawn Trigger. Preserve the
        // separate, legitimate return from Godhome.
        if (scene == "GG_Waterways") {
            if (name is not ("Respawn Trigger" or "Death Respawn Marker"))
                data[marker] = EncodeUtil.EncodeSaveDataValue("Respawn Trigger");
            return;
        }

        // Verified single active RespawnPoint, no Bench Control, native
        // SetBenchRespawn uses type 0. Other rooms can have multiple exits.
        if (scene is not ("Abyss_05" or "Abyss_10" or "Room_Wyrm" or "Ruins1_24" or "Ruins2_Watcher_Room" or
            "Fungus2_21" or "Fungus3_archive_02" or "Deepnest_East_12")) return;
        if (name != "Death Respawn Marker") data[marker] = EncodeUtil.EncodeSaveDataValue("Death Respawn Marker");
        var type = fields["respawnType"];
        if (!data.TryGetValue(type, out var value) || value.Length != sizeof(int) || System.BitConverter.ToInt32(value, 0) == 1)
            data[type] = EncodeUtil.EncodeSaveDataValue(0);
    }

    // Managed campaigns use both the host's native save and the authoritative
    // world record. A Godhome visit in a normal campaign is not Godseeker Mode.
    internal static bool SupportsCampaignMode(int permadeath, bool bossRush, ModSaveFile.PlayerDataEntries world = null) =>
        permadeath == 0 && !bossRush && world?.Exists(entry =>
            entry.Name == SteelSoulVarName && entry.Value is not 0 ||
            entry.Name == GodseekerVarName && entry.Value is not false) != true;

    /// <summary>
    /// Whether the global save data in this instance is for Steel Soul mode.
    /// </summary>
    /// <returns>True if the save data is for Steel Soul mode, false otherwise.</returns>
    public bool IsSteelSoul() {
        if (!GlobalSaveData.TryGetValue(SteelSoulIndex, out var value)) {
            return false;
        }

        return value.Length > 0 && value[0] != 0;
    }

    /// <summary>
    /// Whether the global save data in this instance is for Godseeker mode.
    /// </summary>
    /// <returns>True if the save data is for Godseeker mode, false otherwise.</returns>
    private bool IsGodseeker() {
        if (!GlobalSaveData.TryGetValue(GodseekerIndex, out var value)) {
            return false;
        }

        return value.Length > 0 && value[0] == 1;
    }
}
