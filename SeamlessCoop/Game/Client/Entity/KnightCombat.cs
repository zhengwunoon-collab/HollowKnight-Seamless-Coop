using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Hkmp.Networking.Packet.Data;
using Hkmp.Ui;
using UnityEngine;

namespace Hkmp.Game.Client.Entity;

// Player, room and lifecycle adapters for FriendlyDuel.Press, DeclineInvite,
// Together and OnHit (HKMultiplayerMOD a0dfef8, MIT, Yesid Robayo).
internal sealed partial class KnightCombat {
    internal static KnightCombat Instance { get; } = new();
    private sealed class Member {
        internal ushort Id;
        internal uint Visit, Stamp;
        internal Condition Flags;
        internal Entry State;
        internal int Hp, Soul;
    }

    private readonly Dictionary<ushort, Member> _members = new();
    private readonly List<ClientPlayerData> _targets = new();
    private readonly HashSet<ushort> _alive = new(), _fallen = new();
    private readonly ConcurrentQueue<Observation> _packets = new();
    private readonly KnightContacts _contacts;
    private readonly MatchView _view = new();
    private CombatWindow _events = new();
    private Action<Observation> _send;
    private Func<string> _name;
    private IEnumerable<ClientPlayerData> _peers;
    private Round _phase;
    private uint _match, _revision, _visit, _sequence, _generation, _board, _echo;
    private ushort _id, _initiator;
    private Condition _flags;
    private int _real, _blue;
    private float _deadline, _next;
    private Member _me;
    private bool _viewing;
    private uint _paid, _ack, _healAt;
    private int _pendingHealth;
    private ushort _heals, _masks;
    internal int Soul => Playing ? Mathf.Max(0, _me.Soul - (int) (_paid - _ack)) : 0;
    internal bool CanHeal => Playing && (_flags & Condition.Joni) == 0 &&
        _me.Hp + _pendingHealth < (_real - _blue) * Combat.Mask;

    // Predict native costs immediately, reconcile with the latest board.
    // A channel interrupted before healing pays only its native partial cost.
    internal bool Spend(int cost, bool focus) {
        if (cost < 1 || cost > Soul || (focus ? cost > Combat.Cost : cost is not (24 or Combat.Cost))) return false;
        Pay(cost);
        return true;
    }

    internal void Heal(int masks) {
        if (!CanHeal || Soul < Combat.Cost || masks is < 1 or > 2) return;
        // The native FSM tests full health immediately after Focus. Don't
        // start a second cycle while the just-completed heal is in flight.
        _pendingHealth += masks * Combat.Mask;
        _healAt = _paid + Combat.Cost;
        ++_heals;
        _masks += (ushort) masks;
        Pay(Combat.Cost);
    }

    private void Pay(int cost) {
        _paid += (uint) cost;
        Send(Move.Pay, writer => {
            writer.Write(_paid);
            writer.Write(_heals);
            writer.Write(_masks);
        });
    }

    private void ClearPool() {
        _paid = _ack = _healAt = 0;
        _pendingHealth = 0;
        _heals = _masks = 0;
        MatchCasting.Tick(false);
    }
    internal ulong Login { get; set; }
    internal bool Supported => Login != 0 && _visit != 0 && _me != null;
    internal bool Host { get; private set; }
    internal byte Mode { get; private set; }
    internal bool CanInvite => Supported && _phase == Round.Idle && _members.Count > 1 &&
        KnightContacts.CanChallenge() && !_members.Values.Any(p => (p.Flags & Condition.Encounter) != 0);
    internal bool Pending => _phase == Round.Invitations && _me?.State is Entry.Accepted or Entry.Pending;
    internal bool CanReply => Pending && _me.State == Entry.Pending;
    internal bool CanLeave => _me?.State == Entry.Accepted;
    internal bool Playing => _phase == Round.Live && CanLeave;
    internal bool Eliminated => _phase == Round.Live && _me?.State == Entry.Out;
    internal int AliveCount => _alive.Count;
    internal int Countdown => _phase == Round.Countdown && CanLeave ? SecondsLeft : 0;
    internal int SecondsLeft => Mathf.Max(1, Mathf.CeilToInt(_deadline - Time.unscaledTime));
    internal uint MatchId => _phase == Round.Idle ? 0 : _match;
    internal string Inviter => Name(_initiator);
    internal string TargetName => _view.TargetName;
    internal IEnumerable<(string Name, byte State)> Roster => _members.Values.Where(m => m.State != Entry.Outside)
        .Select(m => (Name(m.Id), (byte) m.State));

    private string Name(ushort id) => id == _id ? _name() : _peers?.FirstOrDefault(p => p.Id == id)?.Username ?? "";
    private KnightCombat() => _contacts = new KnightContacts(Hit);

    internal void Bind(Action<Observation> send, Func<string> name) {
        _send = send;
        _name = name;
    }

    internal void ChangeMode() {
        if (Supported && Host) Send(Move.Mode, writer => {
            writer.Write(_revision);
            writer.Write((byte) ((Mode + 1) % 3));
        });
    }

    internal void Invite() {
        if (CanInvite) Send(Move.Invite);
    }

    internal void Reply(bool accept) {
        if (CanReply) Send(Move.Reply, writer => writer.Write(accept));
    }

    internal void Leave() {
        if (CanLeave) Send(Move.Leave);
    }

    private void Send(Move op, Action<BinaryWriter> write = null) =>
        _send(Combat.Packet(op, Login, _visit, ++_sequence, _match, write ?? (_ => { })));

    internal void Receive(Observation packet) => _packets.Enqueue(packet);

    internal void Detach() {
        ClearTravelSession();
        Login = 0;
        LeaveRoom();
    }

    internal void LeaveRoom() {
        _packets.Clear();
        ResetTravel();
        if (_visit == 0) return;
        _me = null;
        _peers = null;
        _members.Clear();
        _targets.Clear();
        _alive.Clear();
        _fallen.Clear();
        _phase = Round.Idle;
        ClearPool();
        _visit = _match = _board = _echo = 0;
        _next = 0;
        _flags = 0;
        Mode = 0;
        Host = false;
        _events = new CombatWindow();
        _contacts.Clear();
        _contacts.Effects.LeaveRoom();
        _view.Clear();
        _viewing = false;
        CombatHud.Clear();
    }

    internal void Tick(IEnumerable<ClientPlayerData> players, EntityManager manager) {
        if (Login == 0 || !manager.IsSceneHostDetermined || manager.LocalVisit == 0) return;
        if (_visit != manager.LocalVisit) {
            LeaveRoom();
            _visit = manager.LocalVisit;
            _id = manager.LocalPeer;
            _generation++;
        }
        _travelRoom = manager;
        _peers = players;
        var pd = PlayerData.instance;
        if (pd == null) return;
        var flags = (Condition) 0;
        if (Playing || KnightContacts.CanChallenge()) flags |= Condition.Ready;
        if (!Eliminated && KnightContacts.Eligible(Playing)) flags |= Condition.Touch;
        if (manager.Arena is { Fighting: true } arena && arena.Participates(null) ||
            manager.Boss.Participant(_id, _visit) && !manager.Boss.Resolved) flags |= Condition.Encounter;
        if (KnightContacts.Interrupted() || manager.StorySeat?.Sitting == true) {
            flags &= ~(Condition.Ready | Condition.Touch);
            flags |= Condition.Interrupted;
        }
        if (pd.overcharmed) flags |= Condition.Overcharmed;
        // Joni retains one hidden white mask. Never heal that placeholder.
        if (pd.GetBool(nameof(PlayerData.equippedCharm_27))) flags |= Condition.Joni;
        if (pd.GetBool(nameof(PlayerData.equippedCharm_34))) flags |= Condition.DeepFocus;
        var vitals = PlayableHero.Vitals(pd);
        // Do not mark a seated or alternate actor ready for a duel. The travel
        // handshake independently verifies their live controller on each end.
        if ((PlayableHero.Body || pd.atBench && manager.Seat.CanStand) &&
            manager.StorySeat?.Sitting != true && manager.Boss.Watching == null)
            flags |= Condition.TravelOnly;
        var real = Mathf.Clamp(vitals.Health + vitals.Blue, 0, 255);
        var blue = Mathf.Clamp(vitals.Blue, 0, real);
        var now = Time.unscaledTime;
        var changed = flags != _flags;
        if (changed) _generation++;
        if (changed || _real != real || _blue != blue || _next == 0 ||
            now >= _next && (_phase != Round.Idle || _me == null || _echo != _generation)) {
            _real = real;
            _blue = blue;
            _flags = flags;
            _next = now + (_phase == Round.Countdown ? .08f : .25f);
            Send(Move.Status, writer => {
                writer.Write(_generation);
                writer.Write((byte) flags);
                writer.Write((byte) real);
                writer.Write((byte) blue);
            });
        }
        while (_packets.TryDequeue(out var packet)) Apply(packet);
        UpdateTravel();
        MatchCasting.Tick(Playing);
        if (_phase == Round.Live) {
            var masks = Playing ? (_me.Hp + Combat.Mask - 1) / Combat.Mask : 0;
            _view.Tick(players, _alive, _fallen, Playing, Eliminated, Mathf.Min(masks, real - blue),
                Mathf.Max(0, masks - (real - blue)));
            _viewing = true;
        } else {
            if (_viewing) {
                _view.Clear();
                _viewing = false;
            }
            _view.UpdateAvatars(players);
        }
        CombatHud.Tick();
        if (!Supported || !Playing && Mode == 0 || (flags & Condition.Touch) == 0 || Eliminated || Countdown > 0)
            return;
        _targets.Clear();
        foreach (var peer in players) {
            if (!peer.IsInLocalScene || !_members.TryGetValue(peer.Id, out var target) ||
                target.Visit != peer.RoomVisit || !Pair(target, Playing)) continue;
            _targets.Add(peer);
        }
        _contacts.Tick(_targets, Playing);
    }

    private bool Pair(Member other, bool duel) {
        if ((_flags & other.Flags & Condition.Touch) == 0) return false;
        if (duel) return Playing && other.State == Entry.Accepted;
        if (Playing || Eliminated || Countdown > 0 || Mode == 0 ||
            _phase is Round.Countdown or Round.Live && other.State is Entry.Accepted or Entry.Out) return false;
        return Mode == 2 || ((_flags | other.Flags) & Condition.Encounter) == 0;
    }

    private void Hit(ushort id, uint pulse, byte kind, int damage, int direction, uint swing) {
        var target = _members[id];
        Send(Move.Contact, writer => {
            writer.Write(_generation);
            writer.Write(target.Stamp);
            writer.Write(_revision);
            writer.Write(id);
            writer.Write(pulse);
            writer.Write(kind);
            writer.Write((byte) Mathf.Clamp(damage, 0, 255));
            writer.Write((sbyte) direction);
            writer.Write(swing);
        });
    }

    private void Apply(Observation packet) {
        if (!Combat.Open(packet, Login, _visit, out var reader, out var op, out var match)) return;
        using (reader) {
            if (op >= Move.TravelHello) {
                OnTravel(op, match, reader);
                return;
            }
            if (op == Move.Board) {
                if (packet.Sequence <= _board) return;
                _board = packet.Sequence;
                Board(match, reader);
                return;
            }
            if (op is not (Move.Check or Move.Push or Move.Impact) || match != _match || !Supported ||
                !_members.TryGetValue(reader.ReadUInt16(), out var from) || reader.ReadUInt32() != from.Stamp ||
                reader.ReadUInt32() != _generation) return;
            var revision = reader.ReadUInt32();
            var token = reader.ReadUInt32();
            var kind = reader.ReadByte();
            var direction = reader.ReadSByte();
            // An already-issued trade can settle after the first elimination
            // board. Permit only its confirmed presentation, never an offer
            // or movement by an eliminated Knight.
            var flag = reader.ReadBoolean();
            var outgoing = op == Move.Impact && flag;
            var duel = op == Move.Impact || flag;
            var trade = duel && op != Move.Check &&
                (Playing && from.State == Entry.Out || outgoing && Eliminated && from.State == Entry.Accepted);
            if (kind is < 1 or > 10 || direction is not (-1 or 1) || token == 0 ||
                !duel && revision != _revision || !trade && !Pair(from, duel) || !_events.Take(packet.Sequence)) return;
            var peer = _peers.FirstOrDefault(p => p.Id == from.Id && p.IsInLocalScene &&
                p.RoomVisit == from.Visit && !p.IsDead);
            if (peer == null) return;
            if (op == Move.Check) {
                // Check native protection on the actual victim before any
                // accepted-hit effect. The host commits only this one offer.
                if (duel && !KnightContacts.Invulnerable()) Send(Move.Confirm, writer => writer.Write(token));
                return;
            }
            if (duel) {
                if (outgoing) _contacts.Effects.Landed(peer, token, kind, direction);
                else _contacts.Effects.Hurt(kind, direction);
            }
            if (op == Move.Push && !trade) _contacts.Push(direction, kind, duel);
        }
    }

    private void Board(uint match, BinaryReader reader) {
        var wasPlaying = Playing;
        var participant = wasPlaying || Eliminated || Pending || Countdown > 0;
        var old = _phase;
        var mode = Mode;
        _phase = (Round) reader.ReadByte();
        Mode = reader.ReadByte();
        _revision = reader.ReadUInt32();
        Host = reader.ReadBoolean();
        _initiator = reader.ReadUInt16();
        _deadline = Time.unscaledTime + reader.ReadUInt16() / 1000f;
        var outcome = reader.ReadByte();
        var winner = reader.ReadUInt16();
        _echo = reader.ReadUInt32();
        _match = match;
        _alive.Clear();
        _fallen.Clear();
        _members.Clear();
        var count = reader.ReadByte();
        for (var i = 0; i < count; ++i) {
            var p = new Member {
                Id = reader.ReadUInt16(), Visit = reader.ReadUInt32(), Stamp = reader.ReadUInt32(),
                State = (Entry) reader.ReadByte(), Flags = (Condition) reader.ReadByte(),
                Hp = reader.ReadUInt16(), Soul = reader.ReadByte()
            };
            _members[p.Id] = p;
            if (p.State == Entry.Accepted) _alive.Add(p.Id);
            if (p.State == Entry.Out) _fallen.Add(p.Id);
        }
        _members.TryGetValue(_id, out _me);
        _ack = reader.ReadUInt32();
        if (_ack >= _healAt) _pendingHealth = 0;
        if (wasPlaying && !Playing) ClearPool();
        if (wasPlaying != Playing || participant && old == Round.Live && _phase != Round.Live ||
            !Playing && Mode != mode ||
            old != _phase && (old == Round.Countdown && participant || Countdown > 0))
            _contacts.Clear(Eliminated);
        if (old == Round.Idle && Pending) CombatHud.Clear();
        if (wasPlaying && _me?.State == Entry.Declined) CombatHud.Result(5, "");
        else if (outcome != 0 && (participant || outcome == 6)) CombatHud.Result(outcome, Name(winner), winner == _id);
    }
}
