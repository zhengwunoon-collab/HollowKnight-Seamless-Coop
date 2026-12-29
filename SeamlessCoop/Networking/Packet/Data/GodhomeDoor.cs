using System;
using System.Collections.Generic;
using System.Linq;

namespace Hkmp.Networking.Packet.Data;

// Transient, negotiated v25 save signals, like the trial board. Never persisted.
// Use the native PD field (including the alternate statue), not the arena name.
internal static class GodhomeDoor {
    internal const ushort Index = ushort.MaxValue - 12;
    internal const byte Inspect = 1, Enter = 2, Leave = 3, Ready = 4, Resume = 5, Closed = 6;
    internal const byte Damaged = 1, Flower = 2, NextLife = 4;
    internal const int Header = 30;

    internal readonly record struct Ticket(ushort Field, uint Attempt, byte Choice, byte Stage, byte Flags, uint Request) {
        internal byte[] Bytes(byte command, ulong login, RoomStamp room) =>
            [.. Finale.Signal(login, room, command), .. BitConverter.GetBytes(Field), .. BitConverter.GetBytes(Attempt),
                Choice, Stage, Flags, .. BitConverter.GetBytes(Request)];
    }

    internal static bool Pending(byte[] data, ulong login, uint visit) =>
        data is { Length: Header } && data[0] is Resume or Closed && visit != 0 &&
        BitConverter.ToUInt64(data, 1) == login && BitConverter.ToUInt32(data, 9) == visit;

    internal static bool Read(byte[] data, ulong login, RoomStamp room, out Ticket ticket) {
        ticket = default;
        if (data is not { Length: Header }) return false;
        // A login offer has no visit or generation. A room being loaded
        // also lacks a generation, but must not accept last visit's reply.
        if (room == default) {
            if (data[0] != Resume || login == 0 || BitConverter.ToUInt64(data, 1) != login ||
                BitConverter.ToUInt64(data, 9) != 0) return false;
        } else if (!Finale.MatchesVisit(data[..17], login, room)) return false;
        ticket = new Ticket(BitConverter.ToUInt16(data, 17), BitConverter.ToUInt32(data, 19),
            data[23], data[24], data[25], BitConverter.ToUInt32(data, 26));
        return true;
    }

    internal static int Tier(string field) => field is "bossDoorStateTier1" or "bossDoorStateTier2" or
        "bossDoorStateTier3" or "bossDoorStateTier4" or "bossDoorStateTier5" ? field[^1] - '0' : 0;

    internal static string Foyer(int tier) => tier switch {
        0 => "GG_Workshop", 5 => "GG_Atrium_Roof", _ => "GG_Atrium"
    };

    internal static string Native(string room) {
        if (room == null || !room.StartsWith("GG_", StringComparison.Ordinal)) return room;
        var separator = room.IndexOf('#');
        return separator < 0 ? room : room[..separator];
    }

    // One native catalog for both server admission and BossRoster. Derived
    // from the Workshop PD keys + Tier1/2/3 scene names, not display names.
    // All variant arenas in 1.5.12620 use the V map for both upper tiers.
    private static readonly Dictionary<string, (string Room, bool Variant)> Statues = new() {
        ["statueStateBrokenVessel"] = ("GG_Broken_Vessel", false),
        ["statueStateBroodingMawlek"] = ("GG_Brooding_Mawlek", true),
        ["statueStateCollector"] = ("GG_Collector", true),
        ["statueStateCrystalGuardian1"] = ("GG_Crystal_Guardian", false),
        ["statueStateCrystalGuardian2"] = ("GG_Crystal_Guardian_2", false),
        ["statueStateDungDefender"] = ("GG_Dung_Defender", false),
        ["statueStateElderHu"] = ("GG_Ghost_Hu", false),
        ["statueStateFailedChampion"] = ("GG_Failed_Champion", false),
        ["statueStateFalseKnight"] = ("GG_False_Knight", false),
        ["statueStateFlukemarm"] = ("GG_Flukemarm", false),
        ["statueStateGalien"] = ("GG_Ghost_Galien", false),
        ["statueStateGodTamer"] = ("GG_God_Tamer", false),
        ["statueStateGorb"] = ("GG_Ghost_Gorb", true),
        ["statueStateGreyPrince"] = ("GG_Grey_Prince_Zote", false),
        ["statueStateGrimm"] = ("GG_Grimm", false),
        ["statueStateGruzMother"] = ("GG_Gruz_Mother", true),
        ["statueStateHiveKnight"] = ("GG_Hive_Knight", false),
        ["statueStateHollowKnight"] = ("GG_Hollow_Knight", false),
        ["statueStateHornet1"] = ("GG_Hornet_1", false),
        ["statueStateHornet2"] = ("GG_Hornet_2", false),
        ["statueStateLostKin"] = ("GG_Lost_Kin", false),
        ["statueStateMageKnight"] = ("GG_Mage_Knight", true),
        ["statueStateMantisLords"] = ("GG_Mantis_Lords", false),
        ["statueStateMantisLordsExtra"] = ("GG_Mantis_Lords_V", false),
        ["statueStateMarkoth"] = ("GG_Ghost_Markoth", true),
        ["statueStateMarmu"] = ("GG_Ghost_Marmu", true),
        ["statueStateMegaMossCharger"] = ("GG_Mega_Moss_Charger", false),
        ["statueStateNailmasters"] = ("GG_Nailmasters", false),
        ["statueStateNightmareGrimm"] = ("GG_Grimm_Nightmare", false),
        ["statueStateNoEyes"] = ("GG_Ghost_No_Eyes", true),
        ["statueStateNosk"] = ("GG_Nosk", true),
        ["statueStateNoskHornet"] = ("GG_Nosk_Hornet", false),
        ["statueStateOblobbles"] = ("GG_Oblobbles", false),
        ["statueStatePaintmaster"] = ("GG_Painter", false),
        ["statueStateRadiance"] = ("GG_Radiance", false),
        ["statueStateSly"] = ("GG_Sly", false),
        ["statueStateSoulMaster"] = ("GG_Soul_Master", false),
        ["statueStateSoulTyrant"] = ("GG_Soul_Tyrant", false),
        ["statueStateTraitorLord"] = ("GG_Traitor_Lord", false),
        ["statueStateUumuu"] = ("GG_Uumuu", true),
        ["statueStateVengefly"] = ("GG_Vengefly", true),
        ["statueStateWatcherKnights"] = ("GG_Watcher_Knights", false),
        ["statueStateWhiteDefender"] = ("GG_White_Defender", false),
        ["statueStateXero"] = ("GG_Ghost_Xero", true),
    };

    private static readonly HashSet<string> Arenas = new(
        Statues.Values.SelectMany(pair => pair.Variant ? new[] { pair.Room, pair.Room + "_V" } : new[] { pair.Room })
    );

    internal static bool Battle(string room) => Arenas.Contains(Native(room));

    // Preserve indices, including repeated rest rooms and the optional Zote
    // slot. The client still asks its own BossSequence for every destination.
    private static readonly string[][] Sequences = [
        [
            "GG_Vengefly", "GG_Gruz_Mother", "GG_False_Knight", "GG_Mega_Moss_Charger",
            "GG_Hornet_1", "GG_Spa", "GG_Ghost_Gorb", "GG_Dung_Defender",
            "GG_Mage_Knight", "GG_Brooding_Mawlek", "GG_Engine", "GG_Nailmasters"
        ],
        [
            "GG_Ghost_Xero", "GG_Crystal_Guardian", "GG_Soul_Master", "GG_Oblobbles",
            "GG_Mantis_Lords", "GG_Spa", "GG_Ghost_Marmu", "GG_Nosk",
            "GG_Flukemarm", "GG_Broken_Vessel", "GG_Engine", "GG_Painter"
        ],
        [
            "GG_Hive_Knight", "GG_Ghost_Hu", "GG_Collector", "GG_God_Tamer",
            "GG_Grimm", "GG_Spa", "GG_Ghost_Galien", "GG_Grey_Prince_Zote",
            "GG_Uumuu", "GG_Hornet_2", "GG_Engine", "GG_Sly"
        ],
        [
            "GG_Crystal_Guardian_2", "GG_Lost_Kin", "GG_Ghost_No_Eyes", "GG_Traitor_Lord",
            "GG_White_Defender", "GG_Spa", "GG_Failed_Champion", "GG_Ghost_Markoth",
            "GG_Watcher_Knights", "GG_Soul_Tyrant", "GG_Engine_Prime", "GG_Hollow_Knight"
        ],
        [
            "GG_Vengefly_V", "GG_Gruz_Mother_V", "GG_False_Knight", "GG_Mega_Moss_Charger",
            "GG_Hornet_1", "GG_Engine", "GG_Ghost_Gorb_V", "GG_Dung_Defender",
            "GG_Mage_Knight_V", "GG_Brooding_Mawlek_V", "GG_Nailmasters", "GG_Spa",
            "GG_Ghost_Xero_V", "GG_Crystal_Guardian", "GG_Soul_Master", "GG_Oblobbles",
            "GG_Mantis_Lords_V", "GG_Spa", "GG_Ghost_Marmu_V", "GG_Flukemarm",
            "GG_Broken_Vessel", "GG_Ghost_Galien", "GG_Painter", "GG_Spa",
            "GG_Hive_Knight", "GG_Ghost_Hu", "GG_Collector_V", "GG_God_Tamer",
            "GG_Grimm", "GG_Spa", "GG_Unn", "GG_Watcher_Knights",
            "GG_Uumuu_V", "GG_Nosk_Hornet", "GG_Sly", "GG_Hornet_2",
            "GG_Spa", "GG_Crystal_Guardian_2", "GG_Lost_Kin", "GG_Ghost_No_Eyes_V",
            "GG_Traitor_Lord", "GG_White_Defender", "GG_Spa", "GG_Engine_Root",
            "GG_Soul_Tyrant", "GG_Ghost_Markoth_V", "GG_Grey_Prince_Zote", "GG_Failed_Champion",
            "GG_Grimm_Nightmare", "GG_Spa", "GG_Wyrm", "GG_Hollow_Knight",
            "GG_Radiance"
        ]
    ];

    internal static string[] Route(string field, byte choice, bool skipPrince) {
        var tier = Tier(field);
        if (tier == 0) {
            if (choice > 2 || !Statues.TryGetValue(field, out var statue)) return null;
            return [choice > 0 && statue.Variant ? statue.Room + "_V" : statue.Room];
        }
        if (choice > 15) return null;
        var route = Sequences[tier - 1];
        if (!skipPrince) return route;
        return Array.ConvertAll(route, scene => scene == "GG_Grey_Prince_Zote" ? null : scene);
    }
}
