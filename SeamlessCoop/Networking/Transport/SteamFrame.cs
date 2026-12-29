using System;
using System.Buffers.Binary;

namespace Hkmp.Networking.Transport;

// Steam supplies authenticated sender identity. Lobby and connection scope the ordered
// byte stream across reopen/reconnect. No credentials or HKMP packet IDs in this envelope.
internal static class SteamFrame {
    internal const int Header = 8 + 16;
    internal const int MaxSize = Header + 1200;
    internal const int BatchSize = 64;
    internal const int QueueLimit = 2 * ConnectionManager.MaxSlicesPerChunk;

    // HKMP sends one length-prefixed update at a time, split only at the MTU.
    // A short fragment cannot borrow bytes from the next independent update.
    internal static bool ValidSegment(byte[] data, int length, byte[] pending) {
        if (length <= 0 || length > MaxSize - Header || length > data.Length) return false;
        var first = pending ?? data;
        if ((pending?.Length ?? length) < 2) return false;
        var size = BinaryPrimitives.ReadUInt16LittleEndian(first);
        var remaining = 2 + size - (pending?.Length ?? 0);
        return size != 0 && length == System.Math.Min(MaxSize - Header, remaining);
    }

    internal static byte[] Encode(ulong lobby, Guid connection, byte[] data, int offset, int length) {
        if (length < 0 || length > MaxSize - Header) throw new ArgumentOutOfRangeException(nameof(length));
        var packet = new byte[Header + length];
        BinaryPrimitives.WriteUInt64LittleEndian(packet, lobby);
        connection.TryWriteBytes(packet.AsSpan(8));
        Array.Copy(data, offset, packet, Header, length);
        return packet;
    }

    internal static bool Read(byte[] buffer, int length, ulong lobby, out Guid connection) {
        connection = default;
        if (length < Header || length > MaxSize || length > buffer.Length || lobby == 0 ||
            BinaryPrimitives.ReadUInt64LittleEndian(buffer) != lobby) return false;
        connection = new Guid(buffer.AsSpan(8, 16));
        return connection != Guid.Empty;
    }
}
