using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Hkmp.Networking.Transport;

// Optional v25 login offer and reply, scoped to one direct Full Sync connection.
// Fragments have no independent ack or retry. Only a complete update reaches HKMP.
internal sealed class UdpSegments {
    internal const ushort Offer = ushort.MaxValue - 16;
    internal const int Mtu = 1200;
    // Zero (invalid legacy length), frame ID, payload length, fragment index.
    private const int Header = 2 + 4 + 2 + 1;
    private const int Capacity = Mtu - Header;
    private uint _next;
    internal bool Enabled;

    internal IEnumerable<byte[]> Split(byte[] update) {
        var id = ++_next;
        var size = update.Length - 2;
        if (size <= Mtu - 2 || size != BinaryPrimitives.ReadUInt16LittleEndian(update))
            throw new ArgumentException("Invalid segmented update length", nameof(update));
        for (var offset = 0; offset < size; offset += Capacity) {
            var length = System.Math.Min(size - offset, Capacity);
            var part = new byte[Header + length];
            BinaryPrimitives.WriteUInt32LittleEndian(part.AsSpan(2), id);
            BinaryPrimitives.WriteUInt16LittleEndian(part.AsSpan(6), (ushort) size);
            part[8] = (byte) (offset / Capacity);
            Array.Copy(update, 2 + offset, part, Header, length);
            yield return part;
        }
    }

    // At most eight partial payloads per peer. Keep completed IDs to reject
    // duplicates, but release the bytes. Even a maximum update needs only 56 bits.
    private struct Slot {
        internal uint Id;
        internal ulong Seen;
        internal byte[] Data;
    }

    private readonly Slot[] _frames = new Slot[8];

    internal int Incomplete {
        get {
            int count = 0;
            foreach (var slot in _frames)
                if (slot.Data != null) count++;
            return count;
        }
    }

    internal Packet.Packet Receive(byte[] data, int length) {
        if (length <= Header || length > Mtu || length > data.Length) return null;
        var id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2));
        var size = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6));
        var index = data[8];
        var offset = index * Capacity;
        if (size <= Mtu - 2 || offset >= size || length != Header + System.Math.Min(size - offset, Capacity))
            return null;

        ref var slot = ref _frames[id % _frames.Length];
        if (slot.Seen == 0 || unchecked((int) (id - slot.Id)) > 0)
            slot = new Slot { Id = id, Data = new byte[size] };
        var bit = 1UL << index;
        if (slot.Id != id || slot.Data?.Length != size || (slot.Seen & bit) != 0) return null;
        Array.Copy(data, Header, slot.Data, offset, length - Header);
        slot.Seen |= bit;
        var count = (size + Capacity - 1) / Capacity;
        if (slot.Seen != (1UL << count) - 1) return null;
        var packet = new Packet.Packet(slot.Data);
        slot.Data = null;
        return packet;
    }
}
