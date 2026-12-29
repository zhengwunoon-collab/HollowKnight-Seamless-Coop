// Warrior fields, amounts and scenes from HKMultiplayerMOD Game/World/AbsentEssence.cs
// (Yesid Robayo, MIT). See THIRD_PARTY.md for revisions and notice.
using System;
using System.Collections.Generic;
using Hkmp.Game.Client.Save;

namespace Hkmp.Networking.Packet.Data;

internal sealed record WarriorEssence(byte Bit, int Amount, params string[] Scenes) {
    internal const int Absorbed = 2;
    internal const string Balance = "dreamOrbs";
    internal const ushort OfferIndex = ushort.MaxValue - 4;
    internal static ushort ReceiptIndex;

    // These bits are part of the member save. Defeat (1) alone earns nothing.
    internal static readonly Dictionary<string, WarriorEssence> Warriors = new() {
        ["xeroDefeated"] = new(1, 100, "RestingGrounds_02", "RestingGrounds_02_boss"),
        ["aladarSlugDefeated"] = new(2, 100, "Cliffs_02", "Cliffs_02_boss"),
        ["elderHuDefeated"] = new(4, 100, "Fungus2_32"),
        ["mumCaterpillarDefeated"] = new(8, 150, "Fungus3_40", "Fungus3_40_boss"),
        ["noEyesDefeated"] = new(16, 200, "Fungus1_35"),
        ["galienDefeated"] = new(32, 200, "Deepnest_40"),
        ["markothDefeated"] = new(64, 250, "Deepnest_East_10")
    };

    // First scene is the physical room. The optional second scene contains
    // the native additive encounter and is never a separate membership.
    private static readonly Dictionary<string, string> Rooms = CreateRooms();

    private static Dictionary<string, string> CreateRooms() {
        var result = new Dictionary<string, string>();
        foreach (var pair in Warriors) result.Add(pair.Value.Scenes[0], pair.Key);
        return result;
    }

    internal static string Field(string room) => room != null && Rooms.TryGetValue(room, out var field) ? field : null;

    internal static void Register(SaveDataMapping map, ref ushort index) {
        ReceiptIndex = index++;
        var key = new PersistentItemKey { SceneName = "SeamlessCampaign", Id = "WarriorEssence" };
        map.PersistentIntIndices.Add(key, ReceiptIndex);
        map.PersistentIntVarProperties.Add(key, new SaveDataMapping.VarProperties { SyncType = SaveDataMapping.SyncType.Player });
    }

    // Warrior issues and claims retain bytes 0 and 1. Byte 2 reserves
    // missed final wakes. Their existing native booleans are the claims.
    // Byte 3 records which spirits were already gone at first admission.
    // It never issues currency. Existing or pending normal awards take priority.
    internal static byte UnpaidGraves(int receipt) =>
        (byte)((receipt >> 24) & ~(receipt | (receipt >> 8)));

    internal static int Receipt(Dictionary<ushort, byte[]> record) =>
        record.TryGetValue(ReceiptIndex, out var bytes) ? BitConverter.ToInt32(bytes, 0) : 0;
}

// Only Defender and Prince can lose the wake listener and need reservations.
internal sealed record DreamWake(byte Bit, string Claim, string Battle, string Room, string Entrance,
    string Defeated = null, int Orbs = 300) {
    internal static readonly DreamWake Defender = new(1, "whiteDefenderOrbsCollected",
        BossRoster.White, "Waterways_15", "Dung Defender_Sleep");
    internal static readonly DreamWake Prince = new(2, "greyPrinceOrbsCollected",
        BossRoster.Prince, "Room_Bretta_Basement", "Dream Enter");
    internal static readonly DreamWake[] Both = { Defender, Prince };
    internal int Reservation => Bit << 16;

    // The other three bosses leave a persistent ghost. Its personal Get
    // never issues offline credit. Reuse the spare bits of the same byte.
    internal static readonly DreamWake[] Ghosts = {
        new(4, "falseKnightOrbsCollected", BossRoster.Champion, "Crossroads_10", "Ghost False Knight NPC",
            "falseKnightDreamDefeated"),
        new(8, "mageLordOrbsCollected", BossRoster.Tyrant, BossRoster.SoulRoom, "Ghost Mage Lord NPC",
            "mageLordDreamDefeated"),
        new(16, "infectedKnightOrbsCollected", BossRoster.Kin, BossRoster.VesselRoom, "Ghost Infected Knight NPC",
            "infectedKnightDreamDefeated", 400)
    };
    internal static readonly DreamWake[] All = [.. Both, .. Ghosts];

    internal static bool Personal(string field, bool ghosts) {
        foreach (var wake in ghosts ? All : Both)
            if (field == wake.Claim) return true;
        return false;
    }

    internal static byte Claims(Dictionary<ushort, byte[]> record, bool ghosts = false) {
        byte mask = 0;
        foreach (var wake in ghosts ? All : Both) {
            if (record.TryGetValue(SaveDataMapping.Instance.PlayerDataIndices[wake.Claim], out var data) &&
                data is [1]) mask |= wake.Bit;
        }
        return mask;
    }
}

// Keep the personal balance and cumulative claims together, including after Dreamgate spending.
internal readonly record struct EssenceUpdate(ulong Login, uint Sequence, int Balance, byte Claimed) {
    // Append the negotiated wake and ghost receipts only when present. Never ship a
    // claim separately from the balance to which it belongs.
    internal byte Wakes { get; init; }

    internal byte[] Bytes() {
        var packet = new Packet();
        packet.Write(Login);
        packet.Write(Sequence);
        packet.Write(Balance);
        packet.Write(Claimed);
        if (Wakes != 0) packet.Write(Wakes);
        return packet.ToArray();
    }

    internal static EssenceUpdate Read(byte[] bytes) {
        if (bytes.Length is not (17 or 18)) return default;
        var packet = new Packet(bytes);
        return new EssenceUpdate(packet.ReadULong(), packet.ReadUInt(), packet.ReadInt(), packet.ReadByte()) {
            Wakes = bytes.Length == 18 ? packet.ReadByte() : (byte)0
        };
    }
}
