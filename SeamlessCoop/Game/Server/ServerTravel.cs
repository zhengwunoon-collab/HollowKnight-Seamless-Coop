// Adapted from HKMultiplayerMOD PartnerTravel.OnRequest / HostCheck / OnAnswer / Deliver
// (09e8ae3, MIT, Yesid Robayo). Bind both ends to physical visits under the room lock.
using System;
using System.Collections.Generic;
using System.IO;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;

namespace Hkmp.Game.Server;

internal abstract partial class ServerManager {
    protected bool AllowPartnerTravel;
    private uint _travelRevision;
    private readonly Dictionary<ServerPlayerData, Trip> _travel = new();

    private sealed class Trip {
        internal uint Last, Pending, Check, Visit;
        internal ServerPlayerData Target;
        internal long Deadline;
        internal float X, Y;
        internal bool Joined;
    }

    private MoveBlock TravelCheck(ServerPlayerData peer) {
        var scene = peer.CurrentScene;
        if (peer.PendingAdmission || !peer.MatchOffered || peer.Room.Visit == 0 ||
            !_bouts.TryGetValue(scene, out var room)) return MoveBlock.Loading;
        if (!OrdinaryArenaScenes.Exploration(scene)) return MoveBlock.Restricted;
        var gated = !OrdinaryArenaScenes.TravelRoom(scene);
        var cleared = gated && TravelClear(scene);
        if (_arenaLives.ContainsKey(scene) && (!cleared ||
            _encounters.TryGetValue(scene, out var run) && !run.Activated)) return MoveBlock.Encounter;
        var check = room.TravelBlock(peer.Id, peer.Gifts.Login, peer.Room.Visit, cleared);
        return check != MoveBlock.None ? check : gated && !cleared ? MoveBlock.Restricted : MoveBlock.None;
    }

    // The peer chooses a support point below their current body, never a
    // room. Bound it to a real sample at dispatch OR reply, not an open
    // swept rectangle between two samples (e.g. a teleport).
    private static bool Near(float x, float y, float px, float py) =>
        System.Math.Abs(px - x) <= 2.25f && py - y is >= -1.5f and <= 5.5f;

    private static MoveBlock RemoteBlock(MoveBlock reason) => reason switch {
        MoveBlock.Encounter or MoveBlock.Duel => MoveBlock.PartnerBattle,
        MoveBlock.Hit1 or MoveBlock.Hit2 or MoveBlock.Hit3 => MoveBlock.PartnerHit,
        MoveBlock.Loading or MoveBlock.Restricted or MoveBlock.Landing => reason,
        _ => MoveBlock.PartnerBusy
    };

    private void OnTravel(byte addon, ServerPlayerData peer, bool owner, Observation packet, long now) {
        if (!Combat.Open(packet, peer.Gifts.Login, peer.Room.Visit, out var reader, out var op, out var key)) return;
        using (reader) {
            void Send(ServerPlayerData to, Move command, uint token, Action<BinaryWriter> payload) =>
                _netServer.GetUpdateManagerForClient(to.Id)?.SetAddonDataAsCollection(addon, (byte) ObservationId.Combat,
                    Observation.Count, Combat.Packet(command, to.Gifts.Login, to.Room.Visit, ++_combatSerial, token, payload));
            void Settings(ServerPlayerData to) =>
                Send(to, Move.TravelSetting, _travelRevision, w => w.Write(AllowPartnerTravel));
            void Deliver(ServerPlayerData to, uint request, ushort scene = ushort.MaxValue, float x = 0, float y = 0) =>
                Send(to, Move.TravelResult, request, w => { w.Write(scene); w.Write(x); w.Write(y); });

            if (!_travel.TryGetValue(peer, out var trip)) _travel[peer] = trip = new Trip();
            if (op == Move.TravelHello) {
                trip.Joined = true;
                Settings(peer);
                return;
            }
            if (!trip.Joined) return;
            if (op == Move.TravelToggle) {
                if (!owner || key != _travelRevision || reader.ReadBoolean() == AllowPartnerTravel) return;
                AllowPartnerTravel = !AllowPartnerTravel;
                _travelRevision++;
                foreach (var (member, state) in _travel) {
                    state.Target = null;
                    if (state.Joined) Settings(member);
                }
                OnWorldChanged();
                return;
            }
            if (op == Move.TravelAsk) {
                if (packet.Sequence <= trip.Last) return;
                trip.Last = packet.Sequence;
                trip.Target = null;
                var id = reader.ReadUInt16();
                if (!AllowPartnerTravel || key != _travelRevision || id == peer.Id ||
                    !_playerData.TryGetValue(id, out var target) || target.Room.Visit != reader.ReadUInt32() ||
                    !_travel.TryGetValue(target, out var other) || !other.Joined) {
                    Deliver(peer, packet.Sequence, x: (byte)(AllowPartnerTravel ? MoveBlock.Loading : MoveBlock.Disabled));
                    return;
                }
                var local = TravelCheck(peer);
                var remote = TravelCheck(target);
                if (local != MoveBlock.None || remote != MoveBlock.None) {
                    Deliver(peer, packet.Sequence, x: (byte)(local != MoveBlock.None ? local : RemoteBlock(remote)));
                    return;
                }
                trip.Target = target;
                trip.X = target.Position.X;
                trip.Y = target.Position.Y;
                trip.Visit = target.Room.Visit;
                trip.Pending = packet.Sequence;
                trip.Check = ++_combatSerial;
                trip.Deadline = now + 6000;
                Send(target, Move.TravelQuery, trip.Check, w => w.Write(peer.Id));
                return;
            }
            if (op != Move.TravelAnswer || !_playerData.TryGetValue(reader.ReadUInt16(), out var requester) ||
                !_travel.TryGetValue(requester, out var pending) || pending.Target != peer ||
                pending.Check != key || pending.Visit != peer.Room.Visit) return;
            pending.Target = null;
            var x = reader.ReadSingle();
            var y = reader.ReadSingle();
            var reason = !AllowPartnerTravel ? MoveBlock.Disabled :
                now > pending.Deadline ? MoveBlock.Expired : TravelCheck(requester);
            if (reason == MoveBlock.None) {
                var remote = TravelCheck(peer);
                if (remote != MoveBlock.None) reason = RemoteBlock(remote);
                else if (x == float.MaxValue && y is > 0 and <= (byte)MoveBlock.Expired)
                    reason = RemoteBlock((MoveBlock)(byte)y);
                else if (System.Math.Abs(x) < 2048 && System.Math.Abs(y) < 2048 &&
                    (Near(x, y, peer.Position.X, peer.Position.Y) || Near(x, y, pending.X, pending.Y)) &&
                    EncodeUtil.TryGetStringIndex(peer.CurrentScene, out var scene)) {
                    Deliver(requester, pending.Pending, scene, x, y);
                    return;
                } else reason = MoveBlock.Landing;
            }
            Deliver(requester, pending.Pending, x: (byte)reason);
        }
    }
}
