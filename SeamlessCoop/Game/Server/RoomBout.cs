// Invitation, decline, pre-lethal diversion and reset flow adapted from
// HKMultiplayerMOD FriendlyDuel.cs (a0dfef8, MIT, Copyright 2026 Yesid Robayo).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Game.Server;

// One physical room. Called under the same lock as admission and scene leave.
// No reference to native saves, actor authority, enemy HP or global PvP.
internal sealed class RoomBout {
    private sealed class Seat {
        internal ushort Id;
        internal ulong Login;
        internal uint Visit, Stamp, Generation, LastStatus, Outgoing;
        internal bool Owner, Encounter;
        internal Condition Flags;
        internal Entry State = Entry.Outside;
        internal int Hp, Real, Blue, Soul;
        internal uint Paid;
        internal ushort Heals, Masks;
        internal readonly CombatWindow Earned = new();

        internal void ClearPool() {
            Paid = 0;
            Heals = Masks = 0;
            Soul = 0;
        }
        internal readonly CombatWindow Messages = new();
        internal readonly Dictionary<ushort, CombatWindow> Contacts = new();
        internal bool InCombat => Encounter || (Flags & Condition.Encounter) != 0;
        internal bool Ready => !InCombat && Real > 0 &&
            (Flags & (Condition.Ready | Condition.Interrupted)) == Condition.Ready;
        internal bool Contact => (Flags & Condition.Touch) != 0;
    }

    private sealed class Strike {
        internal Seat From, To;
        internal uint Token, Stamp, SourceStamp, Swing, Pulse;
        internal long Expires;
        internal byte Kind;
        internal int Damage;
        internal sbyte Direction;
        internal bool Duel;
    }

    private readonly Action<ushort, Observation> _send;
    private readonly Func<uint> _next;
    private readonly Dictionary<ushort, Seat> _seats = new();
    private readonly Dictionary<uint, Strike> _checks = new();
    private uint _match, _revision;
    private byte _mode;
    private Round _phase;
    private ushort _initiator;
    private long _deadline, _closing;
    private int Alive => _seats.Values.Count(s => s.State == Entry.Accepted);
    internal bool Empty => _seats.Count == 0;
    internal MoveBlock TravelBlock(ushort id, ulong login, uint visit, bool cleared) {
        if (!_seats.TryGetValue(id, out var seat) || seat.Login != login || seat.Visit != visit)
            return MoveBlock.Loading;
        if (_phase is Round.Countdown or Round.Live && seat.State is Entry.Accepted or Entry.Out)
            return MoveBlock.Duel;
        if (seat.InCombat && !cleared) return MoveBlock.Encounter;
        if (seat.Real <= 0 || (seat.Flags & Condition.TravelOnly) == 0 &&
            (seat.Flags & (Condition.Ready | Condition.Interrupted)) != Condition.Ready)
            return MoveBlock.Control;
        return MoveBlock.None;
    }

    internal RoomBout(Action<ushort, Observation> send, Func<uint> next, byte mode, uint revision) {
        _send = send;
        _next = next;
        _mode = mode;
        _revision = revision;
        _match = next();
    }

    internal void Mode(byte mode, uint revision, long now) {
        _mode = mode;
        _revision = revision;
        Broadcast(now);
    }

    private void Send(Seat to, Move op, Action<BinaryWriter> write, bool replaceInFrame = false) =>
        _send(to.Id, Combat.Packet(op, to.Login, to.Visit, ++to.Outgoing, _match, write, replaceInFrame));

    private void Broadcast(long now, byte result = 0, ushort winner = 0) {
        foreach (var to in _seats.Values) {
            Send(to, Move.Board, writer => {
                writer.Write((byte) _phase);
                writer.Write(_mode);
                writer.Write(_revision);
                writer.Write(to.Owner);
                writer.Write(_initiator);
                writer.Write((ushort) System.Math.Max(0, _deadline - now));
                writer.Write(result);
                writer.Write(winner);
                writer.Write(to.Generation);
                writer.Write((byte) _seats.Count);
                foreach (var s in _seats.Values) {
                    writer.Write(s.Id);
                    writer.Write(s.Visit);
                    writer.Write(s.Stamp);
                    writer.Write((byte) s.State);
                    writer.Write((byte) (s.Encounter ? s.Flags | Condition.Encounter : s.Flags));
                    writer.Write((ushort) s.Hp);
                    writer.Write((byte) s.Soul);
                }
                writer.Write(to.Paid);
            }, result == 0);
        }
    }

    internal void Receive(ushort id, ulong login, uint visit, bool owner, bool encounter, Observation packet, long now) {
        if (!Combat.Open(packet, login, visit, out var data, out var op, out var match)) return;
        using (data) {
            if (op is Move.Check or Move.Push or Move.Board or Move.Impact) return;
            if (!_seats.TryGetValue(id, out var s) || s.Login != login || s.Visit != visit) {
                if (op != Move.Status) return;
                Leave(id, now);
                if (_seats.Count >= 6) return;
                s = new Seat { Id = id, Visit = visit, Login = login, Owner = owner };
                _seats.Add(id, s);
            }
            if (!s.Messages.Take(packet.Sequence)) return;
            if (_checks.Count > 0) {
                foreach (var key in _checks.Where(p => p.Value.Expires < now).Select(p => p.Key).ToArray())
                    _checks.Remove(key);
            }
            if (_deadline != 0 && now >= _deadline || _closing != 0 && now >= _closing) Advance(now);
            if (op == Move.Status) {
                if (packet.Sequence <= s.LastStatus) return;
                s.LastStatus = packet.Sequence;
                Status(s, data, encounter, now);
                return;
            }
            if (match != _match) return;
            switch (op) {
                case Move.Invite when _phase == Round.Idle && s.Ready:
                    if (_seats.Values.Any(p => p.InCombat) || !_seats.Values.Any(p => p != s && p.Ready)) {
                        Broadcast(now, 6);
                        return;
                    }
                    _phase = Round.Invitations;
                    _match = _next();
                    _deadline = now + 30000;
                    _initiator = id;
                    foreach (var p in _seats.Values) p.State = p == s ? Entry.Accepted : Entry.Pending;
                    Broadcast(now);
                    break;
                case Move.Reply when _phase == Round.Invitations && s.State == Entry.Pending:
                    s.State = data.ReadBoolean() && s.Ready ? Entry.Accepted : Entry.Declined;
                    Advance(now);
                    break;
                case Move.Leave when s.State == Entry.Accepted:
                    s.State = Entry.Declined;
                    s.Stamp = _next();
                    Advance(now);
                    break;
                case Move.Contact:
                    Contact(s, data, now);
                    break;
                case Move.Pay when _phase == Round.Live && s.State == Entry.Accepted:
                    Pay(s, data, now);
                    break;
                case Move.Confirm:
                    Confirm(s, data.ReadUInt32(), now);
                    break;
            }
        }
    }

    // Cumulative counters let a faster second payment subsume a delayed
    // first one. Only a completed Focus cycle can restore missing white HP.
    private void Pay(Seat s, BinaryReader reader, long now) {
        var paid = reader.ReadUInt32();
        var heals = reader.ReadUInt16();
        var masks = reader.ReadUInt16();
        if (paid <= s.Paid || paid - s.Paid > s.Soul || heals < s.Heals || masks < s.Masks) return;
        var cycles = heals - s.Heals;
        var restored = masks - s.Masks;
        var perCycle = (s.Flags & Condition.DeepFocus) != 0 ? 2 : 1;
        if (restored != cycles * perCycle || cycles * Combat.Cost > paid - s.Paid ||
            cycles > 0 && (s.Flags & Condition.Joni) != 0) return;
        s.Soul -= (int) (paid - s.Paid);
        s.Paid = paid;
        s.Heals = heals;
        s.Masks = masks;
        var white = s.Real - s.Blue * Combat.Mask;
        if (s.Hp < white) s.Hp = System.Math.Min(white, s.Hp + restored * Combat.Mask);
        Broadcast(now);
    }

    private void Status(Seat s, BinaryReader reader, bool encounter, long now) {
        var generation = reader.ReadUInt32();
        var flags = (Condition) reader.ReadByte();
        var real = reader.ReadByte() * Combat.Mask;
        var blue = reader.ReadByte();
        if (generation == 0 || generation < s.Generation || blue * Combat.Mask > real) return;
        var changed = s.Generation != generation || s.Flags != flags || s.Encounter != encounter;
        if (_phase == Round.Live && s.State == Entry.Accepted && real != s.Real) {
            // Only actual gameplay deltas (Focus, hazards, etc.) cross this
            // boundary. PvP never writes into PlayerData, even on cleanup.
            s.Hp = System.Math.Clamp(s.Hp + real - s.Real, 0, real);
            if (s.Hp == 0) s.State = real == 0 ? Entry.Declined : Entry.Out;
            changed = true;
        }
        if (changed) s.Stamp = _next();
        s.Real = real;
        s.Blue = blue;
        s.Generation = generation;
        s.Encounter = encounter;
        s.Flags = flags;
        if (!changed) return;
        if (_phase != Round.Idle && s.InCombat) {
            Finish(now, 3);
            return;
        }
        // Transition control can be taken before OnRoomVisit. A personal
        // script or a departure retires only this participant. Room-wide
        // battle admission above is the separate cancellation path.
        if (s.State == Entry.Accepted && (_phase == Round.Live
                ? real == 0 || (flags & Condition.Interrupted) != 0 : !s.Ready)) s.State = Entry.Declined;
        Advance(now);
    }

    internal void Leave(ushort id, long now) {
        if (!_seats.Remove(id)) return;
        foreach (var seat in _seats.Values) seat.Contacts.Remove(id);
        Advance(now);
    }

    internal void Encounter(long now) {
        if (_phase != Round.Idle) Finish(now, 3);
    }

    private void Advance(long now) {
        if (_phase is Round.Invitations or Round.Countdown) {
            if (!_seats.TryGetValue(_initiator, out var initiator) || initiator.State != Entry.Accepted) {
                Finish(now, 3);
                return;
            }
            var pending = _phase == Round.Invitations && now < _deadline &&
                          _seats.Values.Any(s => s.State == Entry.Pending);
            if (!pending) {
                foreach (var s in _seats.Values)
                    if (s.State == Entry.Pending || s.State == Entry.Accepted && !s.Ready) s.State = Entry.Declined;
                if (Alive < 2 || !initiator.Ready) {
                    Finish(now, 4);
                    return;
                }
                if (_phase == Round.Invitations) {
                    _phase = Round.Countdown;
                    _deadline = now + 3000;
                    foreach (var s in _seats.Values) s.Stamp = _next();
                } else if (now >= _deadline) {
                    _phase = Round.Live;
                    _deadline = 0;
                    foreach (var s in _seats.Values.Where(s => s.State == Entry.Accepted)) {
                        s.Hp = s.Real;
                        s.Soul = Combat.Cost;
                        s.Stamp = _next();
                    }
                }
            }
        }
        if (_phase == Round.Live) {
            foreach (var s in _seats.Values)
                if (s.State != Entry.Accepted) s.ClearPool();
        }
        if (_phase == Round.Live && Alive <= 1) {
            // Resolve reciprocal, already-issued strikes together. No new
            // attacks by an eliminated seat or on a winner during this window.
            if (_closing == 0) _closing = now + 150;
            if (Alive == 0 || now >= _closing || !_checks.Values.Any(h => h.Duel && h.To.State == Entry.Accepted)) {
                var winner = _seats.Values.FirstOrDefault(s => s.State == Entry.Accepted);
                Finish(now, winner == null ? (byte) 2 : (byte) 1, winner?.Id ?? 0);
                return;
            }
        }
        Broadcast(now);
    }

    private void Finish(long now, byte result, ushort winner = 0) {
        _checks.Clear();
        _phase = Round.Idle;
        _match = _next();
        _deadline = _closing = 0;
        foreach (var s in _seats.Values) {
            s.State = Entry.Outside;
            s.Stamp = _next();
            s.Hp = 0;
            s.ClearPool();
        }
        Broadcast(now, result, winner);
    }

    private bool Fighter(Seat s) => _phase is Round.Countdown or Round.Live &&
                                       s.State is Entry.Accepted or Entry.Out;

    private void Contact(Seat from, BinaryReader data, long now) {
        var generation = data.ReadUInt32();
        var stamp = data.ReadUInt32();
        var revision = data.ReadUInt32();
        var id = data.ReadUInt16();
        var pulse = data.ReadUInt32();
        var kind = data.ReadByte();
        var damage = Combat.Damage(kind, data.ReadByte());
        var direction = data.ReadSByte();
        var swing = data.ReadUInt32();
        if (swing == 0 || (kind != 4 && swing != pulse)) return;
        if (!_seats.TryGetValue(id, out var to) || from == to || !from.Contact || !to.Contact ||
            generation != from.Generation || stamp != to.Stamp || direction is not (-1 or 1) || damage <= 0) return;
        var duel = Fighter(from);
        if (duel != Fighter(to)) return;
        if (duel) {
            if (_phase != Round.Live || _closing != 0 || from.State != Entry.Accepted || to.State != Entry.Accepted)
                return;
        } else if (_mode == 0 || revision != _revision || kind > 4 ||
                   _mode == 1 && (from.InCombat || to.InCombat)) return;
        if (!from.Contacts.TryGetValue(id, out var contacts)) from.Contacts[id] = contacts = new();
        if (!contacts.Take(pulse)) return;
        var hit = new Strike {
            From = from, To = to, Token = _next(), Stamp = stamp, SourceStamp = from.Stamp,
            Kind = kind, Swing = swing, Pulse = pulse, Direction = direction, Damage = damage, Expires = now + 600, Duel = duel
        };
        if (duel) {
            if (_checks.Count >= 160) return;
            _checks.Add(hit.Token, hit);
        }
        Relay(hit, duel ? Move.Check : Move.Push);
    }

    private void Relay(Strike h, Move op, bool attacker = false) {
        var recipient = attacker ? h.From : h.To;
        Send(recipient, op, writer => {
            writer.Write(attacker ? h.To.Id : h.From.Id);
            writer.Write(attacker ? h.Stamp : h.SourceStamp);
            writer.Write(recipient.Generation);
            writer.Write(_revision);
            writer.Write(attacker ? h.Pulse : h.Token);
            writer.Write(h.Kind);
            writer.Write(h.Direction);
            writer.Write(op == Move.Impact ? attacker : h.Duel);
        });
    }

    private void Confirm(Seat s, uint token, long now) {
        if (!_checks.TryGetValue(token, out var h) || h.To != s) return;
        _checks.Remove(token);
        if (_phase != Round.Live || s.State != Entry.Accepted || s.Stamp != h.Stamp ||
            !_seats.TryGetValue(h.From.Id, out var from) || from != h.From || from.Stamp != h.SourceStamp ||
            from.State is not (Entry.Accepted or Entry.Out)) return;
        // One accepted Nail activation, even through five opponents or
        // several Cyclone windows. No reward on a contact that was refused.
        if (h.Kind <= 5 && from.State == Entry.Accepted && from.Earned.Take(h.Swing))
            from.Soul = System.Math.Min(Combat.Capacity, from.Soul + Combat.NailSoul);
        s.Hp = System.Math.Max(0, s.Hp - h.Damage * ((s.Flags & Condition.Overcharmed) != 0 ? 2 : 1));
        // A nonlethal Push already tells the victim the hit was accepted.
        // Eliminations must still be visible but must never start movement.
        if (s.Hp == 0) s.State = Entry.Out;
        Relay(h, s.Hp == 0 ? Move.Impact : Move.Push);
        Relay(h, Move.Impact, attacker: true);
        Advance(now);
    }
}
