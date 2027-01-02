using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Packet.Data;
using Hkmp.Serialization;
using Hkmp.Util;

namespace Hkmp.Game.Server.Save;

internal partial class ServerSaveData {
    // BossScene.IsUnlockedSelf checks this exact asset name before falling
    // back to e.g. the personal killedGhost* Journal bit. Only the name is
    // shared. Never synthesize a kill, medal, claim, or a door completion.
    private static readonly Dictionary<PersistentItemKey, string> RoomStatues = new() {
        [SaveDataMapping.WatcherClear] = WatcherStatue,
        [SaveDataMapping.VesselClear] = VesselStatue,
        [SaveDataMapping.HiveClear] = "Hive Knight Boss Scene",
        [SaveDataMapping.BattleKey(BossRoster.GuardianRoom)] = GuardianStatue,
        [SaveDataMapping.BattleKey(BossRoster.EnragedRoom)] = EnragedStatue,
        [SaveDataMapping.BattleKey(BossRoster.GardensRoom)] = "Traitor Lord Boss Scene",
        [SaveDataMapping.BattleKey(BossRoster.CollectorRoom)] = "Collector Boss Scene",
        [SaveDataMapping.BattleKey(BossRoster.NoskRoom)] = "Nosk Boss Scene",
        [SaveDataMapping.BattleKey(BossRoster.GruzRoom)] = "Gruz Boss Scene",
        [SaveDataMapping.BattleKey(BossRoster.MawlekRoom)] = "Brooding Mawlek Boss Scene",
        [SaveDataMapping.SanctumClear] = "Mage Knight Boss Scene",
        [new PersistentItemKey { SceneName = "Ruins1_23", Id = OrdinaryArenaScenes.Controller("Ruins1_23") }] =
            "Mage Knight Boss Scene"
    };

    private static readonly Dictionary<string, string> FlagStatues = new() {
        [FalseKnightClear] = FalseKnightStatue,
        [BossRoster.LordsClear] = LordsStatue,
        [BossRoster.SoulClear] = SoulStatue,
        [BossRoster.GuardianClear] = GuardianStatue,
        [BossRoster.ChargerClear] = "Mega Moss Charger Boss Scene",
        [BossRoster.BuzzerClear] = "Vengefly Boss Scene",
        [BossRoster.DefenderClear] = DefenderStatue,
        [BossRoster.MotherClear] = MotherStatue,
        [BossRoster.ArchiveClear] = ArchiveStatue,
        [BossRoster.HornetClear] = "Hornet 1 Boss Scene",
        [BossRoster.SentinelClear] = "Hornet 2 Boss Scene",
        ["xeroDefeated"] = "Xero Boss Scene",
        ["aladarSlugDefeated"] = "Gorb Boss Scene",
        ["elderHuDefeated"] = "Elder Hu Boss Scene",
        ["mumCaterpillarDefeated"] = "Marmu Boss Scene",
        ["noEyesDefeated"] = "No Eyes Boss Scene",
        ["galienDefeated"] = "Galien Boss Scene",
        ["markothDefeated"] = "Markoth Boss Scene",
        ["grimmChildLevel"] = "Grimm Boss Scene",
        ["defeatedNightmareGrimm"] = "Nightmare Grimm Boss Scene",
        ["destroyedNightmareLantern"] = "Nightmare Grimm Boss Scene",
        ["falseKnightDreamDefeated"] = "Failed Champion Boss Scene",
        ["mageLordDreamDefeated"] = "Soul Tyrant Boss Scene",
        ["infectedKnightDreamDefeated"] = "Lost Kin Boss Scene",
        ["whiteDefenderDefeated"] = "White Defender Boss Scene",
        ["greyPrinceDefeated"] = "Grey Prince Zote Boss Scene"
    };

    internal static bool IsCampaignStatue(string name) => RoomStatues.ContainsValue(name) ||
        FlagStatues.ContainsValue(name) || name is "Oblobbles Boss Scene" or "God Tamer Boss Scene";

    internal static string StatueFor(ushort index, byte[] value) {
        var map = SaveDataMapping.Instance;
        if (map.PlayerDataIndices.TryGetValue(index, out var flag)) {
            if (!FlagStatues.TryGetValue(flag, out var statue)) return null;
            var eligible = flag == "grimmChildLevel" ? value is [3 or 4, 0, 0, 0] :
                WarriorEssence.Warriors.ContainsKey(flag) ? value is [1 or WarriorEssence.Absorbed, 0, 0, 0] :
                value is [1];
            return eligible ? statue : null;
        }
        return value is [1] && map.PersistentBoolIndices.TryGetValue(index, out var key) &&
            RoomStatues.TryGetValue(key, out var name) ? name : null;
    }

    internal static IEnumerable<string> CampaignStatues(Dictionary<ushort, byte[]> world) {
        var map = SaveDataMapping.Instance;
        foreach (var field in FlagStatues.Keys) {
            var index = map.PlayerDataIndices[field];
            if (world.TryGetValue(index, out var value) && StatueFor(index, value) is { } name) yield return name;
        }
        // Nymm replaces level 3 with a personal level 5 in an imported
        // post-banishment save. Only the closed branch corroborates it.
        if (IsSet(world, map.PlayerDataIndices["destroyedNightmareLantern"]) &&
            world.TryGetValue(map.PlayerDataIndices["grimmChildLevel"], out var level) && level is [5, 0, 0, 0])
            yield return "Grimm Boss Scene";
        foreach (var (key, name) in RoomStatues)
            if (IsSet(world, map.PersistentBoolIndices[key])) yield return name;
    }

    // These encounters retain a member result rather than a world clear.
    // The other Knight inherits access, never a trial payout or a conversation.
    internal IEnumerable<string> CampaignAccess() {
        foreach (var name in CampaignStatues(GlobalSaveData)) yield return name;
        var map = SaveDataMapping.Instance;
        bool Recorded(ushort index) => PlayerSaveData.Values.Any(record => IsSet(record, index));
        if (Recorded(map.PersistentBoolIndices[SaveDataMapping.GrimmAudience])) yield return "Grimm Boss Scene";
        if (Recorded(map.PlayerDataIndices["colosseumSilverCompleted"])) yield return "Oblobbles Boss Scene";
        if (Recorded(map.PlayerDataIndices["colosseumGoldCompleted"])) yield return "God Tamer Boss Scene";
    }

    private static bool IncludeStatues(Dictionary<ushort, byte[]> record, IEnumerable<string> unlocks) {
        var index = SaveDataMapping.Instance.PlayerDataIndices[BossSceneList];
        record.TryGetValue(index, out var previous);
        var scenes = BossScenes(previous);
        var count = scenes.Count;
        foreach (var name in unlocks)
            if (!scenes.Contains(name)) scenes.Add(name);
        if (count == scenes.Count) return false;
        record[index] = EncodeUtil.EncodeSaveDataValue(scenes);
        return true;
    }

    internal bool GrantStatue(string member, string statue) {
        if (!PlayerSaveData.TryGetValue(member, out var personal))
            PlayerSaveData[member] = personal = new Dictionary<ushort, byte[]>();
        return IncludeStatues(personal, [statue]);
    }

    internal bool HasVoidHeart(string member) =>
        PlayerSaveData.TryGetValue(member, out var personal) &&
        personal.TryGetValue(SaveDataMapping.Instance.PlayerDataIndices["royalCharmState"], out var value) &&
        value.Length == sizeof(int) && BitConverter.ToInt32(value, 0) == 4;

    internal static BossSequenceDoorCompletion ReadDoor(Dictionary<ushort, byte[]> data, string field) {
        var index = SaveDataMapping.Instance.PlayerDataIndices[field];
        return data.TryGetValue(index, out var raw)
            ? (BossSequenceDoorCompletion) EncodeUtil.DecodeSaveDataValue(field, raw) : new();
    }

    internal int BindingCount() => SaveDataMapping.Instance.BossSequenceDoorCompletionVariables
        .Sum(field => ReadDoor(GlobalSaveData, field).CountBindings());

    internal bool CompletedThrough(int tier) => SaveDataMapping.Instance.BossSequenceDoorCompletionVariables
        .Take(tier).All(field => ReadDoor(GlobalSaveData, field).Completed);

    // Reconcile the original world fields and the later member-owned records
    // before any subscription. No inferred participant for anonymous trophies.
    internal void RestoreGodhome() {
        var map = SaveDataMapping.Instance;
        var ids = map.PlayerDataIndices;
        GlobalSaveData.Remove(map.PersistentBoolIndices[SaveDataMapping.SpaCocoon]);
        foreach (var field in map.BossStatueCompletionVariables) GlobalSaveData.Remove(ids[field]);
        foreach (var field in map.BossSequenceDoorCompletionVariables) {
            var index = ids[field];
            var shared = new BossSequenceDoorCompletion();
            shared.IncludeWorld(ReadDoor(GlobalSaveData, field));
            foreach (var member in PlayerSaveData.Values) {
                if (!member.ContainsKey(index)) continue;
                var old = ReadDoor(member, field);
                shared.IncludeWorld(old);
                var personal = new BossSequenceDoorCompletion();
                personal.IncludePersonal(old);
                member[index] = EncodeUtil.EncodeSaveDataValue(personal);
            }
            if (shared.Completed || shared.CanUnlock || shared.Unlocked || GlobalSaveData.ContainsKey(index))
                GlobalSaveData[index] = EncodeUtil.EncodeSaveDataValue(shared);
        }

        // The Atrium opens the door on approach. Eight marks alone never
        // substitute for that interaction or the Dream React in GG_Blue_Room.
        var door = ids["blueRoomDoorUnlocked"];
        var active = ids["blueRoomActivated"];
        var opened = IsSet(GlobalSaveData, door);
        var activated = IsSet(GlobalSaveData, active);
        foreach (var member in PlayerSaveData.Values) {
            opened |= IsSet(member, door);
            activated |= IsSet(member, active);
            member.Remove(door);
            member.Remove(active);
        }
        if (!opened && !activated) return;
        if (BindingCount() < 8) {
            GlobalSaveData[door] = [0];
            GlobalSaveData[active] = [0];
            return;
        }
        GlobalSaveData[door] = [1];
        if (activated) GlobalSaveData[active] = [1];
    }

    internal byte[] DoorFor(string field, Dictionary<ushort, byte[]> member) {
        var result = ReadDoor(GlobalSaveData, field);
        if (member != null) result.IncludePersonal(ReadDoor(member, field));
        return EncodeUtil.EncodeSaveDataValue(result);
    }

    internal void ProjectDoors(Dictionary<ushort, byte[]> snapshot, Dictionary<ushort, byte[]> member) {
        // Include empty doors too. A sparse campaign must overwrite any
        // uncommitted result left in the host's parallel native image.
        var map = SaveDataMapping.Instance;
        foreach (var field in map.BossSequenceDoorCompletionVariables)
            snapshot[map.PlayerDataIndices[field]] = DoorFor(field, member);
    }
}
