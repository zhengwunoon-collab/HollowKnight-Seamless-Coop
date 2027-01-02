// Adapted from HKMultiplayerMOD MatchHostLevel.BuildBools, IntFields, Summarize
// and CharacterData.IsIndividualItem (999e9563, MIT, Copyright 2026 Yesid Robayo).
using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Game.Server.Save;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;

namespace Hkmp.Game.Server;

// A short-lived offer. Durable receipts are the very same PlayerData and
// PersistentBoolItem entries the native pickups and purchases check.
internal sealed class MatchProgress {
    private static SaveDataMapping Map => SaveDataMapping.Instance;
    private static ushort Id(string field) => Map.PlayerDataIndices.GetByFirst(field);
    private static readonly string[] BoolFields = BuildBools();
    // Permanent when picked up in Crossroads_38, never copied at a bench.
    private static readonly string[] GrubCharms = { "gotCharm_3", "gotCharm_35" };

    // MatchHostLevel.MapFields (HKMultiplayerMOD, MIT), restricted to acquired
    // regions and permanent shop pins. Dirtmouth starts true on a fresh Knight.
    private static readonly string[] Regions = [
        "mapCrossroads", "mapGreenpath", "mapFogCanyon", "mapRoyalGardens", "mapFungalWastes",
        "mapCity", "mapWaterways", "mapMines", "mapDeepnest", "mapCliffs", "mapOutskirts",
        "mapRestingGrounds", "mapAbyss"
    ];
    private static readonly string[] ShopPins = [
        "hasPinBench", "hasPinCocoon", "hasPinDreamPlant", "hasPinShop", "hasPinSpa",
        "hasPinStag", "hasPinTram", "hasPinGhost"
    ];
    private static readonly HashSet<string> Navigation = new(Regions.Concat(ShopPins)) {
        "hasMap", "hasPin", "hasQuill"
    };

    internal static bool HasRegion(Func<string, bool> acquired) => Regions.Any(acquired);

    private static string[] BuildBools() {
        var fields = new List<string> {
            "hasDash", "hasShadowDash", "hasWalljump", "hasDoubleJump", "hasSuperDash", "hasAcidArmour",
            "hasKingsBrand", "hasDreamNail", "hasCyclone", "hasDashSlash", "hasUpwardSlash", "hasLantern"
        };
        for (var i = 1; i <= 40; i++) {
            // Grub rewards, Fragile custody, quest transformations and Grimm branches
            // require their own native eligibility, even when a partner owns them.
            if (i is 3 or 23 or 24 or 25 or 30 or 35 or 36 or 40) continue;
            fields.Add($"gotCharm_{i}");
        }
        return fields.ToArray();
    }

    // Paired native Shiny Control receipts, keyed by the authored scene and object.
    private static readonly Dictionary<string, PersistentItemKey> Pickups = new() {
        // The pass is in Deepnest_26b, but its authored receipt uses Deepnest_26.
        ["hasTramPass"] = new() { SceneName = "Deepnest_26", Id = "Shiny Item" },
        ["gotCharm_6"] = new() { SceneName = "Tutorial_01", Id = "Shiny Item (1)" },
        ["gotCharm_22"] = new() { SceneName = "Crossroads_22", Id = "Shiny Item" },
        ["gotCharm_20"] = new() { SceneName = "Crossroads_ShamanTemple", Id = "Shiny Item" },
        ["gotCharm_33"] = new() { SceneName = "Ruins1_30", Id = "Shiny Item Stand" },
        ["hasDash"] = new() { SceneName = "Fungus1_04", Id = "Shiny Item" },
        ["gotCharm_12"] = new() { SceneName = "Fungus1_14", Id = "Shiny Item" },
        ["gotCharm_5"] = new() { SceneName = "Fungus1_28", Id = "Shiny Item" },
        ["gotCharm_28"] = new() { SceneName = "Fungus1_Slug", Id = "Shiny Item" },
        ["notchShroomOgres"] = new() { SceneName = "Fungus2_05", Id = "Shiny Item" },
        ["hasWalljump"] = new() { SceneName = "Fungus2_14", Id = "Shiny Item Stand" },
        ["gotCharm_17"] = new() { SceneName = "Fungus2_20", Id = "Shiny Item Stand" },
        ["gotCharm_31"] = new() { SceneName = "Fungus2_23", Id = "Shiny Item Stand" },
        ["gotCharm_13"] = new() { SceneName = "Fungus2_31", Id = "Shiny Item Charm" },
        ["notchFogCanyon"] = new() { SceneName = "Fungus3_28", Id = "Shiny Item" },
        ["gotCharm_27"] = new() { SceneName = "Cliffs_05", Id = "Shiny Item Stand" },
        ["gotCharm_21"] = new() { SceneName = "RestingGrounds_10", Id = "Shiny Item Stand" },
        ["gotCharm_38"] = new() { SceneName = "RestingGrounds_17", Id = "Shiny Item Stand" },
        ["gotCharm_34"] = new() { SceneName = "Mines_36", Id = "Shiny Item Stand" },
        ["gotCharm_16"] = new() { SceneName = "Deepnest_44", Id = "Shiny Item Stand" },
        ["gotCharm_39"] = new() { SceneName = "Deepnest_45_v02", Id = "Shiny Item (1)" },
        ["gotCharm_32"] = new() { SceneName = "Deepnest_East_14b", Id = "Shiny Item" },
        ["hasKingsBrand"] = new() { SceneName = "Room_Wyrm", Id = "Shiny Item Stand" },
        ["gotCharm_9"] = new() { SceneName = "Abyss_08", Id = "Shiny Item" },
        ["gotCharm_10"] = new() { SceneName = "Waterways_05", Id = "Shiny Item" },
        ["gotCharm_11"] = new() { SceneName = "Waterways_12", Id = "Shiny Item" },
        ["gotCharm_29"] = new() { SceneName = "Hive_05", Id = "Shiny Item Stand" },
    };

    internal readonly Dictionary<ushort, byte[]> Changes = new();
    internal byte[] Summary;
    internal readonly MatchExtras Extras;

    private MatchProgress(MatchExtras extras, bool detailed) {
        Extras = extras;
        // 7 legacy counts, then regions, quill, pins, pass and distinct rooms (u16).
        Summary = new byte[detailed ? 18 : extras == MatchExtras.None ? 7 : 13];
    }
    internal MatchCategory Categories;
    internal ulong SourceLogin;
    internal ushort SourceSlot;
    internal bool Queued;
    internal int Revision;
    internal int Request;
    internal uint Visit;
    internal DateTime Expires;

    private static readonly string[] Masks = { "slyShellFrag1", "slyShellFrag2", "slyShellFrag3", "slyShellFrag4" };
    private static readonly string[] Vessels = { "slyVesselFrag1", "slyVesselFrag2", "vesselFragStagNest" };
    private static readonly string[] Notches = {
        "notchShroomOgres", "notchFogCanyon", "salubraNotch1", "salubraNotch2", "salubraNotch3", "salubraNotch4"
    };

    private static bool PersonalQuest(PersistentItemKey key) =>
        key.SceneName is "Room_Mansion" or "Crossroads_38" or "Abyss_04" or "Room_Bretta";

    private static ushort[] FragmentSources(string item, string[] fields) =>
        Map.FragmentPickups.Where(i => Map.PersistentBoolIndices[i].Id == item)
            .Concat(fields.Select(Id)).OrderBy(i => i).ToArray();

    private static int FragmentCount(Dictionary<ushort, byte[]> data, string cap, int initial, int step,
        string pieces, int unit, int max) {
        if (data.TryGetValue(Id(cap), out var capacity) && capacity.Length != sizeof(int) ||
            data.TryGetValue(Id(pieces), out var partial) && partial.Length != sizeof(int)) return -1;
        var value = Number(data, cap, initial);
        var rest = Number(data, pieces);
        if (value < initial || value > initial + max / unit * step || (value - initial) % step != 0 ||
            rest < 0 || rest >= unit) return -1;
        var count = (value - initial) / step * unit + rest;
        return count <= max ? count : -1;
    }

    internal static IEnumerable<ushort> FragmentReceipts(bool mask) =>
        (mask ? FragmentSources("Heart Piece", Masks) : FragmentSources("Vessel Fragment", Vessels))
            .Append(Id(mask ? "dreamReward7" : "dreamReward5"));

    internal static (int Count, int Recorded) FragmentTally(Dictionary<ushort, byte[]> personal, bool mask) {
        var count = mask ? FragmentCount(personal, "maxHealthBase", 5, 1, "heartPieces", 4, 16)
            : FragmentCount(personal, "MPReserveMax", 0, 33, "vesselFragments", 3, 9);
        return (count, FragmentReceipts(mask).Count(i => ServerSaveData.IsSet(personal, i)));
    }

    // Only an independently collected field object can be reopened. A purchase,
    // dialogue cursor, differing capacity or ambiguous history cannot authorize it.
    internal static PersistentItemKey InterruptedPickup(Dictionary<ushort, byte[]> now,
        Dictionary<ushort, byte[]> before, bool mask) {
        var (count, receipts) = FragmentTally(now, mask);
        if (count < 0 || receipts != count + 1 || FragmentTally(before, mask) != (count, count) ||
            ServerSaveData.IsSet(now, Id(mask ? "heartPieceMax" : "vesselFragmentMax"))) return null;
        foreach (var field in mask ? new[] { "maxHealthBase", "heartPieces" } : new[] { "MPReserveMax", "vesselFragments" }) {
            if (!now.ContainsKey(Id(field)) || !before.ContainsKey(Id(field))) return null;
        }
        PersistentItemKey found = null;
        foreach (var index in FragmentReceipts(mask)) {
            if (ServerSaveData.IsSet(now, index) == ServerSaveData.IsSet(before, index)) continue;
            if (found != null || !ServerSaveData.IsSet(now, index) ||
                !Map.PersistentBoolIndices.TryGetValue(index, out found)) return null;
        }
        return found;
    }

    internal static bool CanRestoreMaskPiece(Dictionary<ushort, byte[]> personal) {
        var (count, recorded) = FragmentTally(personal, true);
        return count is >= 0 and < 16 && !ServerSaveData.IsSet(personal, Id("heartPieceMax")) && recorded == count;
    }

    internal static bool CanRestoreMansionPiece(Dictionary<ushort, byte[]> snapshot) =>
        snapshot.TryGetValue(Map.ClosedFlower, out var closed) && closed is [1, 0, 0, 0] &&
        ServerSaveData.IsSet(snapshot, Id("xunFlowerGiven")) && !ServerSaveData.IsSet(snapshot, Id("xunRewardGiven")) &&
        !ServerSaveData.IsSet(snapshot, Map.PersistentBoolIndices[new PersistentItemKey {
            SceneName = "Room_Mansion", Id = "Heart Piece"
        }]) && CanRestoreMaskPiece(snapshot);

    // The published total includes the recipient's existing pickups. The last
    // disk image may still predate them. Carry just those field receipts into
    // the checkpoint (never the network offer). Prices and quest milestones
    // must stay with the native save that also covers their other effects.
    internal static Dictionary<ushort, byte[]> Checkpoint(Dictionary<ushort, byte[]> personal,
        Dictionary<ushort, byte[]> changes, Func<string, bool> savedField, Func<PersistentItemKey, bool> savedItem) {
        var masks = changes.ContainsKey(Id("heartPieces"));
        var vessels = changes.ContainsKey(Id("vesselFragments"));
        var notches = changes.ContainsKey(Id("charmSlots"));
        var charms = changes.ContainsKey(Id("charmsOwned")) || changes.ContainsKey(Id("royalCharmState"));
        if (!masks && !vessels && !notches && !charms) return changes;

        var result = new Dictionary<ushort, byte[]>(changes);
        foreach (var (index, value) in personal) {
            if (value is not [1]) continue;
            if (Map.PlayerDataIndices.TryGetValue(index, out var field)) {
                var relevant = masks && (field == "dreamReward7" || Masks.Contains(field)) ||
                    vessels && (field == "dreamReward5" || Vessels.Contains(field)) ||
                    notches && (field is "gotGrimmNotch" or "colosseumBronzeCompleted" || Notches.Contains(field)) ||
                    charms && (field is "hasCharm" or "gotQueenFragment" or "gotKingFragment" ||
                               field.StartsWith("gotCharm_", StringComparison.Ordinal));
                if (!relevant) continue;
                var recorded = savedField(field);
                if (Pickups.TryGetValue(field, out var pickup)) {
                    var claim = Map.PersistentBoolIndices[pickup];
                    if (ServerSaveData.IsSet(personal, claim) && !savedItem(pickup)) result[claim] = [1];
                } else if (!recorded && field is not ("hasCharm" or "vesselFragStagNest")) {
                    return null;
                }
                if (!recorded) result[index] = value;
            } else if (Map.PersistentBoolIndices.TryGetValue(index, out var item) &&
                       (masks && item.Id == "Heart Piece" || vessels && item.Id == "Vessel Fragment")) {
                if (savedItem(item)) continue;
                if (PersonalQuest(item)) return null;
                result[index] = value;
            }
        }
        return result;
    }

    internal static bool Finite(PersistentItemKey key) =>
        key.Id is "Heart Piece" or "Vessel Fragment" || Pickups.ContainsValue(key);

    // The personal Shiny Control receipt and its ability can arrive in distinct
    // updates. Project the pickup from the entitlement, never the reverse. Only
    // one-to-one permanent unlocks have this contract. In particular
    // the shiny in Abyss_10 is unrelated to the native dish.
    private static readonly string[] PairedAbilities = { "hasDash", "hasWalljump", "hasKingsBrand", "hasTramPass" };

    internal static void ProjectAbilityPickups(Dictionary<ushort, byte[]> personal, Dictionary<ushort, byte[]> snapshot) {
        foreach (var field in PairedAbilities) {
            var item = Map.PersistentBoolIndices[Pickups[field]];
            if (ServerSaveData.IsSet(personal, Id(field))) {
                if (!ServerSaveData.IsSet(snapshot, item)) snapshot[item] = [1];
            } else {
                snapshot.Remove(item);
            }
        }
    }

    // A native pickup can save in the same frame, before the owner's
    // incremental PlayerData packet. On reopen the new delta baseline
    // already includes it. Only fold in explicit permanent acquisitions.
    internal static void RestoreOwner(Dictionary<ushort, byte[]> owner, Func<string, bool> acquired) {
        foreach (var field in BoolFields.Concat(Navigation).Concat(GrubCharms).Append("hasTramPass")) {
            if (!ServerSaveData.IsSet(owner, Id(field)) && acquired(field)) owner[Id(field)] = [1];
        }
        if (!acquired("hasDreamNail")) return;
        foreach (var field in new[] { "dreamNailUpgraded", "hasDreamGate" }) {
            if (acquired(field)) owner[Id(field)] = [1];
        }
    }

    private static int Number(Dictionary<ushort, byte[]> data, string field, int initial = 0) =>
        data.TryGetValue(Id(field), out var b) && b.Length == sizeof(int) ? BitConverter.ToInt32(b, 0) : initial;

    internal static bool RoyalTransition(Dictionary<ushort, byte[]> personal, int next) =>
        RoyalTransition(Number(personal, "royalCharmState"), next);

    internal static bool RoyalTransition(int before, int next) {
        // 1 -> 2 discards the Queen's half. Both native orders finish at 3.
        return next is >= 0 and <= 4 && next >= before && !(before == 1 && next == 2);
    }

    // A native host save can be newer than the loopback member update. Never
    // combine two snapshots as separate sources or infer a memory from flags.
    internal static void RestoreRoyalOwner(Dictionary<ushort, byte[]> owner, int state, int charms,
        Func<string, bool> acquired) {
        if (state == 0 || !acquired("gotCharm_36") || !RoyalTransition(owner, state)) return;
        if (state >= 3 && Number(owner, "royalCharmState") < 3 && charms <= 40 && charms > Number(owner, "charmsOwned"))
            owner[Id("charmsOwned")] = BitConverter.GetBytes(charms);
        owner[Id("royalCharmState")] = BitConverter.GetBytes(state);
        owner[Id("gotCharm_36")] = [1];
        owner[Id("hasCharm")] = [1];
        if (state != 2 && acquired("gotQueenFragment")) owner[Id("gotQueenFragment")] = [1];
        if (state >= 2 && acquired("gotKingFragment")) owner[Id("gotKingFragment")] = [1];
        if (state == 4 && acquired("gotShadeCharm")) owner[Id("gotShadeCharm")] = [1];
    }

    internal static bool Permanent(string field) =>
        Navigation.Contains(field) || Array.IndexOf(BoolFields, field) >= 0 || Array.IndexOf(GrubCharms, field) >= 0 ||
            field is "dreamNailUpgraded" or "hasDreamGate" or "hasTramPass" or "slyShellFrag1" or "slyShellFrag2" or
            "slyShellFrag3" or "slyShellFrag4" or "slyVesselFrag1" or "slyVesselFrag2" or
            "vesselFragStagNest" or "salubraNotch1" or "salubraNotch2" or "salubraNotch3" or
            "salubraNotch4" or "notchShroomOgres" or "notchFogCanyon" or "heartPieceMax" or "vesselFragmentMax";

    // Reject a bad field before it becomes the floor for the member's next
    // legal gain. Fragment counters can reach their unit during the native
    // award and then reset to zero. Packet order, not max(), protects them.
    internal static bool AcceptPersonalLevel(string field, byte[] value, Dictionary<ushort, byte[]> personal, ushort index) {
        if (field is not ("maxHealthBase" or "MPReserveMax" or "nailSmithUpgrades" or "nailDamage" or "charmSlots" or
            "fireballLevel" or "quakeLevel" or "screamLevel" or "heartPieces" or "vesselFragments")) return true;
        if (value.Length != sizeof(int)) return false;
        var level = BitConverter.ToInt32(value, 0);
        if (field is "heartPieces" or "vesselFragments") return SaveUpdate.ValidFragmentCount(field, level);
        if (personal.TryGetValue(index, out var old) &&
            (old.Length != sizeof(int) || level < BitConverter.ToInt32(old, 0))) return false;
        return field switch {
            "maxHealthBase" => level is >= 5 and <= 9,
            "MPReserveMax" => level is >= 0 and <= 99 && level % 33 == 0,
            "nailSmithUpgrades" => level is >= 0 and <= 4,
            "nailDamage" => level is 5 or 9 or 13 or 17 or 21,
            "charmSlots" => level is >= 3 and <= 11,
            _ => level is >= 0 and <= 2
        };
    }

    internal static bool NeedsCheckpoint(string field, byte[] value, Dictionary<ushort, byte[]> personal, ushort index) {
        if (value is [1]) return (Permanent(field) || field == "gotKingFragment" && NeedsPalaceReader(personal)) &&
            !ServerSaveData.IsSet(personal, index);
        if (value.Length != sizeof(int) || field is not ("maxHealthBase" or "MPReserveMax" or "nailSmithUpgrades" or
            "fireballLevel" or "quakeLevel" or "screamLevel" or "royalCharmState" or
            "heartPieces" or "vesselFragments" or "charmSlots")) return false;
        var before = personal.TryGetValue(index, out var data) && data.Length == sizeof(int)
            ? BitConverter.ToInt32(data, 0) : field switch { "maxHealthBase" => 5, "charmSlots" => 3, _ => 0 };
        var level = BitConverter.ToInt32(value, 0);
        if (field == "heartPieces" && level == 4 || field == "vesselFragments" && level == 3) return false;
        return level > before;
    }

    internal static bool IsGain(ushort index, byte[] value, MatchExtras extras) {
        var maps = (extras & MatchExtras.Maps) != 0;
        var tram = (extras & MatchExtras.Tram) != 0;
        if (index == Map.MatchedMap) return maps && value is [1];
        if (!Map.PlayerDataIndices.TryGetValue(index, out var field))
            return value is [1] && Map.PersistentBoolIndices.TryGetValue(index, out var item) &&
                Map.PersistentBoolVarProperties[item].SyncType == SaveDataMapping.SyncType.Player && Finite(item) &&
                (tram || item != Pickups["hasTramPass"]);
        if (Map.PlayerDataVarProperties[field].SyncType != SaveDataMapping.SyncType.Player) return false;
        if (field is "dreamNailUpgraded" or "hasDreamGate") return false;
        if (field == "hasTramPass") return tram && value is [1];
        if (Array.IndexOf(GrubCharms, field) >= 0) return false;
        if (Navigation.Contains(field)) return maps && value is [1];
        if (field is "scenesVisited" or "scenesMapped") {
            if (!maps || value.Length < 4 || value.Length != 2 + 2 * BitConverter.ToUInt16(value, 0)) return false;
            for (var offset = 2; offset < value.Length; offset += 2) {
                if (!EncodeUtil.TryGetStringName(BitConverter.ToUInt16(value, offset), out _)) return false;
            }
            return true;
        }
        if (Permanent(field) || field is "hasCharm" or "hasNailArt" or "hasAllNailArts" or "hasSpell" or "honedNail")
            return value is [1];
        return value.Length == sizeof(int) && field is "fireballLevel" or "quakeLevel" or "screamLevel" or
            "nailSmithUpgrades" or "nailDamage" or "charmSlots" or "charmsOwned" or "maxHealthBase" or
            "heartPieces" or "MPReserveMax" or "vesselFragments";
    }

    // Older clients can finish White Palace normally until this Knight
    // owns its half without having collected the original throne reward.
    internal static bool NeedsPalaceReader(Dictionary<ushort, byte[]> personal) =>
        Number(personal, "royalCharmState") is 2 or 3 or 4 && !ServerSaveData.IsSet(personal, Id("gotKingFragment"));

    internal static MatchProgress Build(Dictionary<ushort, byte[]> host, Dictionary<ushort, byte[]> guest,
        MatchExtras extras) {
        return BuildSelected(host, guest, MatchCategory.Default | (MatchCategory)((int)extras << 7), false);
    }

    internal static MatchCategory Category(string field) => field switch {
        "hasDreamNail" or "hasKingsBrand" or "hasLantern" => MatchCategory.Basic,
        "dreamNailUpgraded" or "hasDreamGate" => MatchCategory.Dream,
        "hasTramPass" => MatchCategory.Tram,
        "hasDash" or "hasShadowDash" or "hasWalljump" or "hasDoubleJump" or "hasSuperDash" or
            "hasAcidArmour" => MatchCategory.Movement,
        "hasSpell" or "fireballLevel" or "quakeLevel" or "screamLevel" => MatchCategory.Spells,
        "hasCyclone" or "hasDashSlash" or "hasUpwardSlash" or "hasNailArt" or "hasAllNailArts" or
            "honedNail" or "nailDamage" or "nailSmithUpgrades" => MatchCategory.Nail,
        "notchShroomOgres" or "notchFogCanyon" or "charmSlots" => MatchCategory.Notches,
        "scenesVisited" or "scenesMapped" => MatchCategory.Maps,
        _ when Navigation.Contains(field) => MatchCategory.Maps,
        _ when field.StartsWith("salubraNotch", StringComparison.Ordinal) => MatchCategory.Notches,
        "royalCharmState" or "gotQueenFragment" or "gotCharm_36" => MatchCategory.Kingsoul,
        "charmsOwned" or "hasCharm" => MatchCategory.Charms | MatchCategory.Kingsoul,
        _ when field.StartsWith("gotCharm_", StringComparison.Ordinal) => MatchCategory.Charms,
        _ => MatchCategory.Health
    };

    // CheckCharmAchievements runs at load as well as on native pickup. Keep
    // which thresholds matching crossed, and the resulting count. Further
    // matches extend that count. A new personal pickup releases the guard.
    private const int First = 1, Twenty = 2;

    internal static bool SuppressCharm(byte guard, int owned, string award) =>
        owned <= (guard >> 2) && (award == "CHARMED" && (guard & First) != 0 ||
                                 award == "ENCHANTED" && (guard & Twenty) != 0);

    internal static byte CharmGuard(Dictionary<ushort, byte[]> personal) =>
        personal.TryGetValue(Map.MatchedCharms, out var saved) && ValidGuard(saved) &&
        Number(personal, "charmsOwned") <= (saved[0] >> 2) ? saved[0] : (byte)0;

    private static bool ValidGuard(byte[] value) =>
        value is [var guard, 0, 0, 0] && (guard >> 2) <= 40 && (guard & (First | Twenty)) != 0 &&
        ((guard & Twenty) == 0 || (guard >> 2) >= 20);

    internal void ProtectCharmAwards(Dictionary<ushort, byte[]> personal) {
        var first = Changes.ContainsKey(Id("hasCharm"));
        if (!first && !Changes.ContainsKey(Id("charmsOwned"))) return;
        var before = Number(personal, "charmsOwned");
        var after = Number(Changes, "charmsOwned", before);
        var flags = CharmGuard(personal) & (First | Twenty);
        if (first && before == 0) flags |= First;
        if (before < 20 && after >= 20) flags |= Twenty;
        if (flags != 0) Changes[Map.MatchedCharms] = BitConverter.GetBytes((after << 2) | flags);
    }

    internal static bool SelectedGain(ushort index, byte[] value, MatchCategory categories) {
        if (index == Map.MatchedCharms)
            return (categories & (MatchCategory.Charms | MatchCategory.Kingsoul)) != 0 && ValidGuard(value);
        if (Map.PlayerDataIndices.TryGetValue(index, out var field)) {
            if ((categories & Category(field)) == 0) return false;
            if (field is "dreamNailUpgraded" or "hasDreamGate" or "gotQueenFragment" or "gotCharm_36")
                return value is [1];
            if (field == "royalCharmState")
                return value.Length == sizeof(int) && BitConverter.ToInt32(value, 0) is >= 1 and <= 3;
        } else if (Map.PersistentBoolIndices.TryGetValue(index, out var key)) {
            var pickup = Pickups.FirstOrDefault(pair => pair.Value.Equals(key)).Key;
            if ((categories & (pickup == null ? MatchCategory.Health : Category(pickup))) == 0) return false;
        }
        return IsGain(index, value, (MatchExtras)(((int)categories >> 7) & 3));
    }

    internal static MatchProgress BuildSelected(Dictionary<ushort, byte[]> host, Dictionary<ushort, byte[]> guest,
        MatchCategory categories, bool detailed = true) {
        var extras = (MatchExtras)(((int)categories >> 7) & 3);
        var plan = new MatchProgress(extras, detailed) { Categories = categories };
        bool Include(MatchCategory group) => (categories & group) != 0;
        void Hint(byte bit) {
            if (detailed) plan.Summary[13] |= bit;
        }
        var changes = plan.Changes;
        bool Has(string field) => ServerSaveData.IsSet(guest, Id(field)) || changes.ContainsKey(Id(field));
        bool Own(string field) => ServerSaveData.IsSet(host, Id(field));
        void Flag(string field) {
            if (!Has(field)) changes[Id(field)] = [1];
        }
        void Set(string field, int value) => changes[Id(field)] = BitConverter.GetBytes(value);
        void Claim(string field) {
            Flag(field);
            if (Pickups.TryGetValue(field, out var key) && Map.PersistentBoolIndices.TryGetValue(key, out var item) &&
                Map.PersistentBoolVarProperties[key].SyncType == SaveDataMapping.SyncType.Player)
                changes[item] = [1];
        }

        foreach (var field in BoolFields) {
            if (!Include(Category(field)) || !Own(field) || Has(field)) continue;
            if (field == "hasShadowDash" && !Has("hasDash")) continue;
            Claim(field);
            if (field.StartsWith("gotCharm_", StringComparison.Ordinal)) plan.Summary[2]++;
            else if (detailed && field == "hasDreamNail") Hint(1);
            else if (detailed && Category(field) == MatchCategory.Nail) plan.Summary[16]++;
            else if (detailed && Category(field) == MatchCategory.Basic) plan.Summary[17]++;
            else plan.Summary[0]++;
        }
        if (Include(MatchCategory.Dream)) {
            void Dream(string ability, byte bit) {
                if (!Own(ability) || Has(ability)) return;
                if (!Own("hasDreamNail") || !Has("hasDreamNail")) { Hint(8); return; }
                Flag(ability);
                Hint(bit);
            }
            Dream("dreamNailUpgraded", 2);
            Dream("hasDreamGate", 4);
        }
        var charmGains = (int)plan.Summary[2];
        if (detailed && Include(MatchCategory.Kingsoul)) {
            // UI Msg Get WhiteCharm: Queen = 1, King = 2. State 4 proves both
            // halves for a source, but only the personal memory can produce it.
            var before = Number(guest, "royalCharmState");
            var source = Number(host, "royalCharmState");
            var result = before | (source == 4 ? 3 : source);
            if (before is >= 0 and < 3 && source is >= 1 and <= 4 && result != before && !Has("gotShadeCharm")) {
                plan.Summary = [..plan.Summary, (byte)before, (byte)result];
                Set("royalCharmState", result);
                Flag("gotCharm_36");
                Flag("hasCharm");
                if ((result & 1) != 0) Flag("gotQueenFragment");
                // gotKingFragment also completes White Palace and adds journal
                // entries in Abyss_05. Keep it for the actual throne pickup.
                if (result == 3) charmGains++;
            }
        }
        var charms = Number(guest, "charmsOwned");
        if (charmGains != 0) {
            Flag("hasCharm");
            if (charms < 40) Set("charmsOwned", System.Math.Min(40, charms + charmGains));
        }
        if (changes.ContainsKey(Id("hasCyclone")) || changes.ContainsKey(Id("hasDashSlash")) ||
            changes.ContainsKey(Id("hasUpwardSlash"))) {
            Flag("hasNailArt");
            if (NpcGrant.HasAll(Has)) Flag(NpcGrant.AllNailArts);
        }

        foreach (var field in new[] { "fireballLevel", "quakeLevel", "screamLevel" }) {
            var level = Number(host, field);
            if (!Include(MatchCategory.Spells) || level is < 1 or > 2 || level <= Number(guest, field)) continue;
            Set(field, level);
            Flag("hasSpell");
            plan.Summary[1]++;
        }
        var grade = Number(host, "nailSmithUpgrades");
        var previous = Number(guest, "nailSmithUpgrades");
        if (Include(MatchCategory.Nail) && grade is > 0 and <= 4 && previous >= 0 && grade > previous &&
            Number(host, "nailDamage") == 5 + 4 * grade && Number(guest, "nailDamage", 5) <= 5 + 4 * grade) {
            Set("nailSmithUpgrades", grade);
            Set("nailDamage", 5 + 4 * grade);
            Flag("honedNail");
            plan.Summary[3] = (byte)(grade - previous);
            if (detailed) {
                plan.Summary[14] = (byte)previous;
                plan.Summary[15] = (byte)grade;
            }
        }

        Fragments("Heart Piece", "maxHealthBase", 5, 1, "heartPieces", 4, 16, "heartPieceMax", 4,
            "dreamReward7", Masks);
        Fragments("Vessel Fragment", "MPReserveMax", 0, 33, "vesselFragments", 3, 9, "vesselFragmentMax", 5,
            "dreamReward5", Vessels);

        void Fragments(string item, string cap, int initial, int step, string pieces, int unit, int max,
            string full, int category, string seer, string[] fields) {
            if (!Include(MatchCategory.Health)) return;
            var mine = FragmentCount(guest, cap, initial, step, pieces, unit, max);
            var target = FragmentCount(host, cap, initial, step, pieces, unit, max);
            if (mine < 0 || target <= mine || Has(full)) return;
            var sources = FragmentSources(item, fields);
            // Unknown guest provenance could overlap any candidate. Never infer a
            // receipt from an aggregate or award more than the confirmed gap.
            // The Seer's personal reward accounts for one unit but is never
            // copied. A dialogue cursor alone cannot raise the actual count.
            if (sources.Count(i => ServerSaveData.IsSet(guest, i)) + (Has(seer) ? 1 : 0) != mine ||
                sources.Count(i => ServerSaveData.IsSet(host, i)) + (Own(seer) ? 1 : 0) > target) return;
            var count = mine;
            foreach (var index in sources) {
                if (!ServerSaveData.IsSet(host, index) || ServerSaveData.IsSet(guest, index)) continue;
                // Count these receipts for provenance, but leave milestone and
                // paid fountain collection to the guest's own native quest.
                if (Map.PersistentBoolIndices.TryGetValue(index, out var key) && PersonalQuest(key)) continue;
                changes[index] = [1];
                if (++count == target) break;
            }
            if (count == mine) return;
            Set(cap, initial + count / unit * step);
            Set(pieces, count % unit);
            if (count == max) Flag(full);
            plan.Summary[category] = (byte)(count - mine);
        }

        var slots = Number(guest, "charmSlots", 3);
        var goal = Number(host, "charmSlots", 3);
        // The two personal challenge rewards also consume an original notch
        // slot. They are evidence for the total, never matching candidates.
        int KnownSlots(Func<string, bool> has) => 3 + Notches.Count(has) +
            (has("gotGrimmNotch") ? 1 : 0) + (has("colosseumBronzeCompleted") ? 1 : 0);
        if (Include(MatchCategory.Notches) && slots == KnownSlots(Has) && goal <= 11 && goal >= KnownSlots(Own)) {
            foreach (var field in Notches) {
                if (slots >= goal) break;
                if (!Include(Category(field)) || !Own(field) || Has(field)) continue;
                if (field.StartsWith("salubra", StringComparison.Ordinal) &&
                    charms + charmGains < new[] { 5, 10, 18, 25 }[field.Last() - '1']) {
                    Hint(16);
                    continue;
                }
                Claim(field);
                Set("charmSlots", ++slots);
                plan.Summary[6]++;
            }
        }
        if ((extras & MatchExtras.Tram) != 0 && Own("hasTramPass") && !Has("hasTramPass")) {
            Claim("hasTramPass");
            plan.Summary[10] = 1;
        }

        if ((extras & MatchExtras.Maps) != 0) {
            foreach (var region in Regions) {
                if (!Own(region) || Has(region)) continue;
                Flag(region);
                plan.Summary[7]++;
            }
            if (plan.Summary[7] != 0) {
                Flag("hasMap");
                // A natural final purchase still uses native eligibility. Only
                // remember when the match itself supplied the final region.
                if (Regions.All(Has)) changes[Map.MatchedMap] = [1];
            }
            if (Own("hasQuill") && !Has("hasQuill")) {
                Flag("hasQuill");
                plan.Summary[8] = 1;
            }
            foreach (var pin in ShopPins) {
                if (!Own(pin) || Has(pin)) continue;
                if (pin == "hasPinTram" && !Has("hasTramPass") || pin == "hasPinStag" && !Has("metStag") ||
                    pin is "hasPinGhost" or "hasPinDreamPlant" && !Has("hasDreamNail")) {
                    Hint(32);
                    continue;
                }
                Flag(pin);
                Flag("hasPin");
                plan.Summary[9]++;
            }
            var added = new HashSet<string>();
            var visited = Scenes(host, "scenesVisited");
            Merge("scenesVisited", visited);
            // The native preprinted rooms do not certify individual exploration.
            Merge("scenesMapped", Scenes(host, "scenesMapped").Intersect(visited));
            plan.Summary[11] = (byte)added.Count;
            plan.Summary[12] = (byte)(added.Count >> 8);

            void Merge(string field, IEnumerable<string> source) {
                var mine = Scenes(guest, field);
                var delta = source.Except(mine).ToList();
                if (delta.Count == 0) return;
                added.UnionWith(delta);
                changes[Id(field)] = EncodeUtil.EncodeSaveDataValue(mine.Concat(delta).ToList());
            }
        }
        return plan;
    }

    private static List<string> Scenes(Dictionary<ushort, byte[]> data, string field) =>
        data.TryGetValue(Id(field), out var encoded)
            ? (List<string>)EncodeUtil.DecodeSaveDataValue(field, encoded)
            : Map.PlayerDataVarProperties[field].InitialValue as List<string> ?? new List<string>();

    internal bool Same(MatchProgress other) => Categories == other.Categories && Summary.SequenceEqual(other.Summary) &&
        Changes.Count == other.Changes.Count &&
        Changes.All(e => other.Changes.TryGetValue(e.Key, out var bytes) && e.Value.SequenceEqual(bytes));

    internal byte[] Receipt() {
        var data = new CurrentSave { SaveData = Changes };
        var packet = new Packet();
        data.WriteData(packet);
        return packet.ToArray();
    }
}
