using System;
using System.IO;

namespace Hkmp.Networking.Packet.Data;

// Negotiated by Seamless.View. Both directions bind to the recipient's
// (upstream: sender's) M16 login and physical visit, never a viewed scene.
internal enum Round : byte { Idle, Invitations, Countdown, Live }
internal enum Entry : byte { Pending, Accepted, Declined, Out, Outside }
// Impact is an optional, server-only presentation receipt. Older readers
// ignore it. No change to offer, confirmation, pushes or board layouts.
internal enum Move : byte {
    Status, Mode, Invite, Reply, Leave, Contact, Confirm, Board, Check, Push, Pay, Impact,
    // Optional commands on the existing authenticated visit channel. Earlier
    // readers reject unknown opcodes. No change to round or Full Sync packets.
    TravelHello, TravelSetting, TravelToggle, TravelAsk, TravelQuery, TravelAnswer, TravelResult
}

[Flags]
internal enum Condition : byte {
    Ready = 1, Touch = 2, Encounter = 4, Interrupted = 8, Overcharmed = 16,
    Joni = 32, DeepFocus = 64, TravelOnly = 128
}

// Failure details only. A legacy recipient still sees an invalid scene.
internal enum MoveBlock : byte {
    None, Loading, Disabled, Encounter, Watching, Control, Action, Landing, Flower, Duel, Restricted,
    Hit1, Hit2, Hit3, PartnerBusy, PartnerBattle, PartnerHit, Expired
}

internal static class Combat {
    internal const int Mask = 100;
    internal const int Capacity = 99, Cost = 33, NailSoul = 11;
    internal static int Damage(byte kind, int native) {
        if (native is < 1 or > 255) return 0;
        return kind switch {
            1 or 5 => System.Math.Min(130, 38 + 2 * native),
            2 or 3 => System.Math.Min(185, 56 + 2 * native),
            4 => System.Math.Min(65, 19 + native),
            6 => System.Math.Min(126, 24 + 2 * native),
            7 => System.Math.Min(68, 18 + native),
            8 => System.Math.Min(105, 24 + 2 * native),
            9 => System.Math.Min(66, 18 + native),
            10 => System.Math.Min(24, 5 + native),
            _ => 0
        };
    }

    internal static Observation Packet(Move op, ulong login, uint visit, uint serial, uint match,
        Action<BinaryWriter> write, bool replaceInFrame = false) {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write((byte) op);
        writer.Write(login);
        writer.Write(match);
        write(writer);
        return new Observation {
            Token = visit, Sequence = serial, Reliable = true, Keep = true,
            Urgent = op is Move.Contact or Move.Check or Move.Confirm or Move.Push or Move.Impact,
            ReplaceInFrame = replaceInFrame, Data = buffer.ToArray()
        };
    }

    internal static bool Open(Observation packet, ulong login, uint visit, out BinaryReader reader,
        out Move op, out uint match) {
        reader = null;
        op = default;
        match = 0;
        var bytes = packet.Data;
        if (login == 0 || visit == 0 || packet.Token != visit || packet.Sequence == 0 || bytes.Length < 13 ||
            BitConverter.ToUInt64(bytes, 1) != login) return false;
        op = (Move) bytes[0];
        match = BitConverter.ToUInt32(bytes, 9);
        var length = op switch {
            Move.TravelHello => 0,
            Move.TravelSetting or Move.TravelToggle => 1,
            Move.TravelAsk => 6,
            Move.TravelQuery => 2,
            Move.TravelAnswer or Move.TravelResult => 10,
            Move.Status => 7,
            Move.Mode => 5,
            Move.Invite or Move.Leave => 0,
            Move.Reply => 1,
            Move.Contact => 25,
            Move.Pay => 8,
            Move.Confirm => 4,
            Move.Board => bytes.Length >= 32 && bytes[31] <= 6 ? 23 + bytes[31] * 15 : -1,
            Move.Check or Move.Push or Move.Impact => 21,
            _ => -1
        };
        if (bytes.Length != 13 + length) return false;
        reader = new BinaryReader(new MemoryStream(bytes, 13, length, false));
        return true;
    }
}

// Sliding replay window. A projectile may still be in flight after the next
// slash lands. Never retire every earlier pulse when a new one hits.
internal sealed class CombatWindow {
    private uint _high;
    private ulong _seen;

    internal bool Take(uint id) {
        if (id == 0) return false;
        if (id > _high) {
            _seen = id - _high >= 64 ? 0 : _seen << (int) (id - _high);
            _high = id;
        }
        if (_high - id >= 64) return false;
        var bit = 1UL << (int) (_high - id);
        if ((_seen & bit) != 0) return false;
        _seen |= bit;
        return true;
    }
}
