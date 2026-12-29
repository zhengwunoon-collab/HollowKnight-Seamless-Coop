namespace Hkmp.Networking.Packet.Data;

// Each flag adds to the original offer, and is off until explicitly selected.
[System.Flags]
internal enum MatchExtras : byte { None = 0, Maps = 1, Tram = 2 }

// Optional v25 save-channel extension. No new packet IDs.
[System.Flags]
internal enum MatchCategory : ushort {
    None = 0, Nail = 1, Movement = 2, Spells = 4, Health = 8, Charms = 16, Notches = 32, Basic = 64,
    Maps = 128, Tram = 256, Dream = 512, Kingsoul = 1024, Default = 127, All = 2047
}

internal enum MatchAction : byte { Settings, Enable, Disable, Request, Preview, Confirm, Cancel, Applied, Refused, Current, Sources, Departed, ConfirmKingsoul }

internal readonly record struct MatchLevel(MatchAction Action, ulong Login, uint Visit, int Request) {
    internal const ushort Index = ushort.MaxValue - 8;
    internal const int Header = 17;
    internal const int ConfirmSeconds = 20;

    internal static MatchCategory Available(bool kingsoul) =>
        kingsoul ? MatchCategory.All : MatchCategory.All & ~MatchCategory.Kingsoul;

    // Preserve the exact original wire representation for a default request.
    internal byte[] Offer(MatchExtras extras) => extras == MatchExtras.None ? Bytes() : Bytes((byte)extras);

    internal byte[] Selection(int roster, ushort source, MatchCategory categories) {
        var p = new Packet();
        p.Write(roster);
        p.Write(source);
        p.Write((ushort)categories);
        return Bytes(p.ToArray());
    }

    internal byte[] Bytes(params byte[] data) {
        var p = new Packet();
        p.Write((byte)Action);
        p.Write(Login);
        p.Write(Visit);
        p.Write(Request);
        foreach (var value in data) p.Write(value);
        return p.ToArray();
    }

    internal static MatchLevel Read(byte[] bytes) {
        if (bytes.Length < Header) return default;
        var p = new Packet(bytes);
        return new MatchLevel((MatchAction)p.ReadByte(), p.ReadULong(), p.ReadUInt(), p.ReadInt());
    }
}
