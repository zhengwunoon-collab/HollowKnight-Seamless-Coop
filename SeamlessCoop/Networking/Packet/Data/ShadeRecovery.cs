using System;
using System.Collections.Generic;

namespace Hkmp.Networking.Packet.Data;

// Native Shade Control reads this subset of its owner's PlayerData during Init.
// Field list adapted from HKMultiplayerMOD ShadeSync (MIT, Yesid Robayo).
internal sealed class ShadeAppearance : IPacketData {
    internal static readonly string[] StatNames = {
        "shadeHealth", "shadeMP", "shadeFireballLevel", "shadeQuakeLevel", "shadeScreamLevel",
        "shadeSpecialType", "nailDamage", "royalCharmState"
    };
    public string Scene { get; set; }
    public string MapZone { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public int[] Stats { get; set; } = new int[StatNames.Length];

    // Level 28 creates at Jiji NPC/Spawn Point. Her separate Yes marker
    // is for subsequent room loads and must survive a process restart.
    internal ShadeAppearance AtSpawnPoint() => new() {
        Scene = Scene, MapZone = MapZone, Stats = Stats, X = 24.67f, Y = 11.63f
    };
    public bool IsReliable => true;
    public bool DropReliableDataIfNewerExists => false;
    public void WriteData(IPacket p) {
        p.Write(Scene); p.Write(MapZone); p.Write(X); p.Write(Y);
        foreach (var stat in Stats) p.Write(stat);
    }
    public void ReadData(IPacket p) {
        Scene = p.ReadString(128); MapZone = p.ReadString(128); X = p.ReadFloat(); Y = p.ReadFloat();
        for (int i = 0; i < Stats.Length; i++) Stats[i] = p.ReadInt();
    }
}

// Both ritual edges use the existing personal envelope. The server owns
// the price, native marker, original appearance and living generation.
internal enum ShadeChangeKind : byte { Birth, Personal, Recovered, Summon, Reveal }

internal sealed class ShadeChange : IPacketData {
    internal static bool PersonalField(string name) => name is "geo" or "geoPool" or "soulLimited" or
        "shadeScene" or "shadeMapZone" or "shadePositionX" or "shadePositionY" or
        "shadeHealth" or "shadeMP" or "shadeFireballLevel" or "shadeQuakeLevel" or "shadeScreamLevel" or "shadeSpecialType";
    public ShadeChangeKind Kind;
    public uint Generation, Sequence;
    public int Wallet, Pool;
    public ulong GiftLogin;
    public bool Limited;
    public ShadeAppearance Appearance;
    public Dictionary<ushort, byte> Loot;
    public NailEconomy Economy;
    // MatchLevel 8 only. The pool and wallet share generation, sequence, login
    // and admission. Nonparticipants retain the original v25 layout.
    internal byte[] Character;
    public bool IsReliable => true;
    public bool DropReliableDataIfNewerExists => false;
    public void WriteData(IPacket p) {
        p.Write((byte)((byte)Kind | (Character != null ? 0x10 : 0) | (Loot is { Count: > 0 } ? 0x80 : 0) | (Economy != null ? 0x40 : 0) | (GiftLogin != 0 ? 0x20 : 0)));
        p.Write(Generation); p.Write(Sequence);
        p.Write(Wallet); p.Write(Pool); p.Write(Limited);
        if (Kind == ShadeChangeKind.Birth) Appearance.WriteData(p);
        if (Loot is { Count: > 0 }) {
            p.Write(checked((ushort)Loot.Count));
            foreach (var receipt in Loot) { p.Write(receipt.Key); p.Write(receipt.Value); }
        }
        if (Economy != null) { p.Write(Economy.Ore); p.Write(Economy.Grade); }
        if (GiftLogin != 0) p.Write(GiftLogin);
        if (Character != null) {
            p.Write(checked((ushort)Character.Length));
            foreach (var b in Character) p.Write(b);
        }
    }
    public void ReadData(IPacket p) {
        var kind = p.ReadByte();
        Kind = (ShadeChangeKind)(kind & 0x0f); Generation = p.ReadUInt(); Sequence = p.ReadUInt();
        Wallet = p.ReadInt(); Pool = p.ReadInt(); Limited = p.ReadBool();
        if (Kind == ShadeChangeKind.Birth) { Appearance = new ShadeAppearance(); Appearance.ReadData(p); }
        if ((kind & 0x80) != 0) {
            var count = p.ReadUShort();
            if (count > 768) throw new FormatException("Too many fixed-loot receipts");
            Loot = new Dictionary<ushort, byte>(count);
            for (var i = 0; i < count; i++) Loot.Add(p.ReadUShort(), p.ReadByte());
        }
        if ((kind & 0x40) != 0) Economy = new NailEconomy(p.ReadInt(), p.ReadByte());
        if ((kind & 0x20) != 0) GiftLogin = p.ReadULong();
        if ((kind & 0x10) != 0) {
            var size = p.ReadUShort();
            if (size is 0 or > Game.Server.Save.CharacterRecord.Limit)
                throw new FormatException("Invalid member checkpoint");
            Character = new byte[size];
            for (int i = 0; i < size; i++) Character[i] = p.ReadByte();
        }
    }
}

internal sealed record ShadeActor(ushort Id, Guid Owner, uint Generation, ShadeAppearance Appearance);

internal sealed class ShadeRoster : IRoomData {
    internal const int FirstSlot = 0x7800;
    internal static bool Contains(ushort id) => id >= FirstSlot && id < Game.OrdinarySpawnCatalog.Authored;
    internal const string RitualRoom = "Room_Ouiji";
    public RoomStamp Room { get; set; }
    public uint Revision, OwnerGeneration, OwnerSequence;
    public Guid Owner;
    public bool Pending;
    public List<ShadeActor> Actors { get; } = new();
    public bool IsReliable => true;
    public bool DropReliableDataIfNewerExists => false;
    public void WriteData(IPacket p) {
        Room.Write(p); p.Write(Revision); p.Write(OwnerGeneration); p.Write(OwnerSequence); p.Write(Owner.ToString("N")); p.Write(Pending);
        p.Write(checked((ushort)Actors.Count));
        foreach (var a in Actors) {
            p.Write(a.Id); p.Write(a.Owner.ToString("N")); p.Write(a.Generation); a.Appearance.WriteData(p);
        }
    }
    public void ReadData(IPacket p) {
        Room = RoomStamp.Read(p); Revision = p.ReadUInt(); OwnerGeneration = p.ReadUInt(); OwnerSequence = p.ReadUInt();
        Owner = Guid.ParseExact(p.ReadString(32), "N"); Pending = p.ReadBool();
        var count = p.ReadUShort();
        for (int i = 0; i < count; i++) {
            var id = p.ReadUShort(); var owner = Guid.ParseExact(p.ReadString(32), "N"); var gen = p.ReadUInt();
            var appearance = new ShadeAppearance(); appearance.ReadData(p);
            Actors.Add(new ShadeActor(id, owner, gen, appearance));
        }
    }
}
