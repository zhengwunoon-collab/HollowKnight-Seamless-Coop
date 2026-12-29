using System.Collections.Generic;

namespace Hkmp.Networking.Packet.Data;

/// <summary>A client's visit, the room's occupancy lifetime and its current simulation lease.</summary>
internal readonly record struct RoomStamp(uint Visit, uint Generation, uint Lease) {
    // v25 requires native swing identity for cooperative damage. v24 used the same
    // animation envelope for peers with and without this guarantee.
    internal const byte ProtocolVersion = 25;
    internal static readonly string ProtocolMismatch = SystemText.Wire("protocolMismatch");
    private const byte HornetLifecycleMarker = 0x48;
    private const byte FixedLootMarker = 0x55;
    internal static readonly string HornetLifecycleMismatch = SystemText.Wire("hornetMismatch");

    internal static bool MatchesProtocol(Packet packet) => ReadProtocol(packet, out _);

    internal static bool ReadProtocol(Packet packet, out bool hornetLifecycle) =>
        ReadProtocol(packet, out hornetLifecycle, out _);

    internal static bool ReadProtocol(Packet packet, out bool hornetLifecycle, out bool fixedLoot) {
        fixedLoot = packet.Remaining == 3;
        if (fixedLoot && packet.ReadByte() != FixedLootMarker) {
            hornetLifecycle = false;
            fixedLoot = false;
            return false;
        }
        hornetLifecycle = packet.Remaining == 2 && packet.ReadByte() == HornetLifecycleMarker;
        return packet.Remaining == 1 && packet.ReadByte() == ProtocolVersion;
    }

    internal static void WriteProtocol(Packet packet, bool hornetLifecycle, bool fixedLoot = false) {
        if (fixedLoot && hornetLifecycle) packet.Write(FixedLootMarker);
        if (hornetLifecycle) packet.Write(HornetLifecycleMarker);
        packet.Write(ProtocolVersion);
    }
    public void Write(IPacket packet) {
        packet.Write(Visit);
        packet.Write(Generation);
        packet.Write(Lease);
    }

    public static RoomStamp Read(IPacket packet) => new(packet.ReadUInt(), packet.ReadUInt(), packet.ReadUInt());
}

internal interface IRoomData : IPacketData {
    RoomStamp Room { get; set; }
}

// Local trigger entry and native death are facts about this Knight's own visit.
internal sealed class ArenaParticipation : IRoomData {
    public RoomStamp Room { get; set; }
    public bool Dead { get; set; }
    public bool IsReliable => true;
    public bool DropReliableDataIfNewerExists => false;
    public void WriteData(IPacket packet) { Room.Write(packet); packet.Write(Dead); }
    public void ReadData(IPacket packet) { Room = RoomStamp.Read(packet); Dead = packet.ReadBool(); }
}

/// <summary>Absolute progress of the room's authored Battle Control, independent of local admission.</summary>
internal sealed record EncounterProgress : IRoomData {
    public RoomStamp Room { get; set; }
    // Lease at the most recent failed attempt. Progress in an initial attempt uses zero.
    public uint RetryLease { get; set; }
    public ushort[] Members { get; set; } = System.Array.Empty<ushort>();
    public ushort[] Retired { get; set; } = System.Array.Empty<ushort>();
    public uint Revision { get; set; }
    public string State { get; set; }
    public int Remaining { get; set; }
    public bool Activated { get; set; }
    public float WaitRemaining { get; set; }
    public bool IsReliable => true;
    public bool DropReliableDataIfNewerExists => false;

    public void WriteData(IPacket packet) {
        Room.Write(packet);
        packet.Write(Revision);
        packet.Write(State);
        packet.Write(Remaining);
        packet.Write(Activated);
        packet.Write(WaitRemaining);
        packet.Write(RetryLease);
        packet.Write(checked((ushort)Members.Length));
        foreach (var id in Members) packet.Write(id);
        packet.Write(checked((ushort)Retired.Length));
        foreach (var id in Retired) packet.Write(id);
    }

    public void ReadData(IPacket packet) {
        Room = RoomStamp.Read(packet);
        Revision = packet.ReadUInt();
        State = packet.ReadString();
        Remaining = packet.ReadInt();
        Activated = packet.ReadBool();
        WaitRemaining = packet.ReadFloat();
        RetryLease = packet.ReadUInt();
        Members = new ushort[packet.ReadUShort()];
        for (var i = 0; i < Members.Length; i++) Members[i] = packet.ReadUShort();
        Retired = new ushort[packet.ReadUShort()];
        for (var i = 0; i < Retired.Length; i++) Retired[i] = packet.ReadUShort();
    }
}

// Keep the existing 16-bit client-to-server update header for ordinary HKMP sessions.
internal sealed class RoomCommand : IPacketData {
    public IPacketData Payload { get; set; }
    public bool IsReliable => true;
    public bool DropReliableDataIfNewerExists => false;
    public void WriteData(IPacket packet) {
        packet.Write((byte)(Payload switch { RoomVisit => 0, EncounterProgress => 1, RestCommit => 2,
            OwnedContact => 3, OwnedArea => 4, ArenaParticipation => 5, VictoryArrival => 6, ShadeChange => 7, _ => throw new System.FormatException("Unknown room command") }));
        Payload.WriteData(packet);
    }
    public void ReadData(IPacket packet) {
        Payload = packet.ReadByte() switch { 0 => new RoomVisit(), 1 => new EncounterProgress(),
            2 => new RestCommit(), 3 => new OwnedContact(), 4 => new OwnedArea(), 5 => new ArenaParticipation(), 6 => new VictoryArrival(), 7 => new ShadeChange(), _ => throw new System.FormatException("Unknown room command") };
        Payload.ReadData(packet);
    }
}

/// <summary>An empty scene ends the visit, even if the preceding enter was overtaken.</summary>
internal sealed class RoomVisit : ServerPlayerEnterScene {
    public uint Visit { get; set; }
    public List<ReliableEntityUpdate> Terminals { get; } = new();
    public List<RestCommit> Rests { get; } = new();
    public ArenaParticipation FinalParticipation { get; set; }

    public override void WriteData(IPacket packet) {
        base.WriteData(packet);
        packet.Write(Visit);
        packet.Write(checked((ushort)Terminals.Count));
        foreach (var terminal in Terminals) terminal.WriteData(packet);
        packet.Write(checked((ushort)Rests.Count));
        foreach (var rest in Rests) rest.WriteData(packet);
        packet.Write(FinalParticipation != null);
        FinalParticipation?.WriteData(packet);
    }

    public override void ReadData(IPacket packet) {
        base.ReadData(packet);
        Visit = packet.ReadUInt();
        var count = packet.ReadUShort();
        for (var i = 0; i < count; i++) {
            var terminal = new ReliableEntityUpdate();
            terminal.ReadData(packet);
            Terminals.Add(terminal);
        }
        var restCount = packet.ReadUShort();
        for (var i = 0; i < restCount; i++) {
            var rest = new RestCommit();
            rest.ReadData(packet);
            Rests.Add(rest);
        }
        if (packet.ReadBool()) {
            FinalParticipation = new ArenaParticipation();
            FinalParticipation.ReadData(packet);
        }
    }
}

// A roster belongs to the recipient's current visit. Later changes may beat
// the baseline on UDP. Keep at most one such change per remote seat.
internal sealed class RoomPresence {
    private readonly Dictionary<ushort, long> _latest = new();
    private readonly Dictionary<ushort, RoomPlayerEnter> _pending = new();
    private long _start = long.MaxValue;

    internal void Reset() {
        _start = long.MaxValue;
        _latest.Clear();
        _pending.Clear();
    }

    internal bool Enter(RoomPlayerEnter player) {
        if (_latest.TryGetValue(player.Id, out var previous) && player.SourceFrame < previous) return false;
        if (_start == long.MaxValue) {
            _pending[player.Id] = player;
            _latest[player.Id] = player.SourceFrame;
            return false;
        }
        if (player.SourceFrame < _start) return false;
        _latest[player.Id] = player.SourceFrame;
        return true;
    }

    internal bool Leave(ushort id, long frame) {
        if (_latest.TryGetValue(id, out var previous) && frame < previous) return false;
        if (_start != long.MaxValue && frame < _start) return false;
        _pending.Remove(id);
        _latest[id] = frame;
        return _start != long.MaxValue;
    }

    internal void Begin(RoomBootstrap snapshot) {
        _start = snapshot.SourceFrame;
        foreach (var entry in _pending.Values)
            if (entry.SourceFrame >= _start) snapshot.PlayerEnterSceneList.Add(entry);
        _pending.Clear();
    }
}

internal sealed class RoomBootstrap : ClientPlayerAlreadyInScene {
    internal long SourceFrame;
    public ushort Recipient { get; set; }
    protected override ClientPlayerEnterScene NewRosterEntry() => new RoomPlayerEnter();
    public RoomStamp Room { get; set; }
    public bool Transfer { get; set; }
    public EncounterProgress Encounter { get; set; }
    public SpawnBaseline Spawns { get; set; } = new();

    public override void WriteData(IPacket packet) {
        base.WriteData(packet);
        packet.Write(Recipient);
        Room.Write(packet);
        packet.Write(Transfer);
        packet.Write(Encounter != null);
        Encounter?.WriteData(packet);
        Spawns.WriteData(packet);
    }

    public override void ReadData(IPacket packet) {
        base.ReadData(packet);
        Recipient = packet.ReadUShort();
        Room = RoomStamp.Read(packet);
        Transfer = packet.ReadBool();
        if (packet.ReadBool()) {
            Encounter = new EncounterProgress();
            Encounter.ReadData(packet);
        }
        Spawns.ReadData(packet);
    }
}

// Each v25 snapshot has a byte-sized spawn count. Keep later factories in the
// same reliable collection so all children exist before health and promotion.
internal sealed class RoomBootstrapBatch : PacketDataCollection<RoomBootstrap> {
    internal RoomBootstrapBatch() { }

    internal RoomBootstrapBatch(RoomBootstrap snapshot) {
        DataInstances.Add(snapshot);
        var spawns = snapshot.EntitySpawnList;
        if (spawns.Count <= byte.MaxValue) return;
        spawns.Sort((left, right) => left.Id.CompareTo(right.Id));
        for (var offset = (int)byte.MaxValue; offset < spawns.Count; offset += byte.MaxValue) {
            var extra = new RoomBootstrap {
                Recipient = snapshot.Recipient, Room = snapshot.Room, SceneHost = snapshot.SceneHost,
                Transfer = snapshot.Transfer, Spawns = new SpawnBaseline { Room = snapshot.Room }
            };
            extra.EntitySpawnList.AddRange(spawns.GetRange(offset, System.Math.Min(byte.MaxValue, spawns.Count - offset)));
            DataInstances.Add(extra);
        }
        spawns.RemoveRange(byte.MaxValue, spawns.Count - byte.MaxValue);
    }

    public override void WriteData(IPacket packet) {
        if (DataInstances.Count == 1 || packet is not Packet frame) {
            base.WriteData(packet);
            return;
        }
        var countOffset = frame.Length;
        frame.Write(checked((ushort)DataInstances.Count));
        DataInstances[0].WriteData(frame);
        var extraStart = frame.Length;
        for (var i = 1; i < DataInstances.Count; i++) DataInstances[i].WriteData(frame);
        frame.TrackExtraEntries(countOffset, extraStart);
    }

    public override void ReadData(IPacket packet) {
        base.ReadData(packet);
        // An update and each reliable resend are decoded separately. Merge
        // only this envelope, never two visits or a newer authority lease.
        if (DataInstances.Count < 2) return;
        var first = (RoomBootstrap) DataInstances[0];
        for (var i = 1; i < DataInstances.Count; i++) {
            var extra = (RoomBootstrap) DataInstances[i];
            if (first.Room != extra.Room || first.Recipient != extra.Recipient ||
                first.SceneHost != extra.SceneHost || first.Transfer != extra.Transfer ||
                extra.PlayerEnterSceneList.Count != 0 || extra.EntityUpdateList.Count != 0 ||
                extra.ReliableEntityUpdateList.Count != 0 || extra.Encounter != null ||
                extra.Spawns.Lives.Count != 0) return;
        }
        for (var i = 1; i < DataInstances.Count; i++)
            first.EntitySpawnList.AddRange(((RoomBootstrap) DataInstances[i]).EntitySpawnList);
        DataInstances.RemoveRange(1, DataInstances.Count - 1);
    }
}
