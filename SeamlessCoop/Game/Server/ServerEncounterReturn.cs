using System;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Game.Server;

internal abstract partial class ServerManager {
    private static void ReceiveVitals(ServerPlayerData peer, byte[] data) {
        if (data.Length != 20 || peer.Gifts.Login == 0 || BitConverter.ToUInt64(data, 0) != peer.Gifts.Login ||
            peer.Room.Visit == 0 || BitConverter.ToUInt32(data, 8) != peer.Room.Visit ||
            BitConverter.ToUInt32(data, 12) <= peer.VitalsSequence || data[16] + data[17] == 0) return;
        peer.VitalsSequence = BitConverter.ToUInt32(data, 12);
        peer.Vitals = new EncounterVitals(data[16], data[17], data[18], data[19]);
    }

    private void LeaveChallenge(ServerPlayerData peer, string scene, ChallengeParticipants roster, bool disconnected) {
        var member = peer.AuthKey;
        // The leader may already have advanced, or the run may be over.
        // Only the last room actually entered by this seat owns its report.
        if (peer.VitalsSequence != 0 && scene.Contains("#") && RunOf(member) is { } run) {
            var seat = run.Party[member];
            if (seat.Peer == peer && run.Key(seat.Stage) == scene) seat.Vitals = peer.Vitals;
        }
        if (roster == null || !roster.Entered(peer.Id, peer.Room.Visit)) return;
        if (peer.DreamDeparture is { } dream && !disconnected && roster.Dead(peer.Id, peer.Room.Visit)) {
            // Detach the continuing death before retiring the transport visit.
            var transfer = new ChallengeParticipants();
            roster.CarryDeath(peer.Id, dream.Visit, transfer, dream.Visit);
            peer.DreamDeparture = (transfer, dream.Visit);
        }

        var dead = roster.Eliminated(member);
        if (peer.DreamDeparture == null && !scene.Contains("#") && (disconnected || dead) &&
            _encounters.TryGetValue(scene, out var current) && !current.Activated) {
            roster.Away[member] = new EncounterReturn(scene, dead ? ReturnKind.Fallen : ReturnKind.Alive,
                peer.Position.X, peer.Position.Y, peer.Vitals) {
                RoomGeneration = peer.Room.Generation, RetryLease = current.RetryLease
            };
        } else if (dead && ServerSaveData.Returns.TryGetValue(member, out var won) && won.Scene == scene) {
            // Victory and disconnect can overtake the client's VictoryArrival.
            RecoverVictoryShade(member, won);
            if (!disconnected) ServerSaveData.Returns.Remove(member);
        }
        roster.Leave(peer.Id, peer.Room.Visit, disconnected);
    }

    private void RecoverVictoryShade(string member, EncounterReturn won) {
        if (won.Generation == 0 || !ServerSaveData.DefeatShade(member, won.Owner, won.Generation)) return;
        OnWorldChanged();
        NotifyShadeRooms(member, ServerSaveData.Shades[member].Appearance?.Scene, null);
    }

    private void SettleChallenge(string scene, ChallengeParticipants roster, bool victory) {
        if (scene.Contains("#")) return;
        var wake = EncounterReturn.WakingRoom(scene) != null;
        foreach (var pair in roster.Away) {
            var member = pair.Key;
            var away = pair.Value;
            if (wake) {
                ServerSaveData.Returns[member] = away with { Kind = ReturnKind.Wake };
            } else if (!roster.Eliminated(member)) {
                // The attempt is over. A disconnected survivor has no death
                // to repay and no reason to refill at the personal checkpoint.
                if (away.Vitals.Masks + away.Vitals.Blue > 0)
                    ServerSaveData.Returns[member] = away with { Kind = ReturnKind.Personal };
            } else if (victory) {
                var won = VictoryReturn(roster, member, away);
                ServerSaveData.Returns[member] = won;
                RecoverVictoryShade(member, won);
            }
        }
        // Include the small interval between commitment and arrival in the
        // ordinary campaign snapshot. A live arrival retires this fallback.
        if (victory && !wake) {
            foreach (var peer in _playerData.Values) {
                if (peer.CurrentScene != scene || !roster.Eliminated(peer.AuthKey) ||
                    !roster.Dead(peer.Id, peer.Room.Visit)) continue;
                ServerSaveData.Returns[peer.AuthKey] = VictoryReturn(roster, peer.AuthKey, new EncounterReturn(
                    scene, ReturnKind.Fallen, peer.Position.X, peer.Position.Y, peer.Vitals));
            }
        }
    }

    private static EncounterReturn VictoryReturn(ChallengeParticipants roster, string member, EncounterReturn state) {
        var shade = roster.FallenShade(member);
        return state with {
            Kind = ReturnKind.Victory, Owner = shade?.Owner ?? Guid.Empty, Generation = shade?.Generation ?? 0
        };
    }

    private void OfferEncounterReturn(ServerPlayerData peer, CurrentSave save) {
        if (!peer.BossParticipants || peer.Gifts.Login == 0) return;
        var member = peer.AuthKey;
        if (save.SaveData.ContainsKey(EncounterReturn.Index)) return;
        save.SaveData[EncounterReturn.Index] = [1];
        if (ServerSaveData.Returns.TryGetValue(member, out var pending)) {
            save.SaveData[EncounterReturn.Index] = pending.Bytes();
            return;
        }
        foreach (var pair in _arenaLives) {
            if (!pair.Value.Away.TryGetValue(member, out var state) ||
                !_encounters.TryGetValue(pair.Key, out var fight) || fight.Activated) continue;
            if (state.Scene == Finale.Dream && state.RoomGeneration == 0) {
                foreach (var participant in pair.Value.Survivors) {
                    if (!_playerData.TryGetValue(participant.Peer, out var guide)) continue;
                    state = state with { RoomGeneration = guide.Room.Generation, RetryLease = fight.RetryLease,
                        X = guide.Position.X, Y = guide.Position.Y };
                    break;
                }
            }
            save.SaveData[EncounterReturn.Index] = state.Bytes();
            return;
        }
    }

    // The last disconnect can finish a fight before LeaveRun clears its seat.
    // A reused transport id must not consume that member's native return.
    private void QueueGodhomeReturn(string member, string field, string foyer, ServerPlayerData peer, bool rejoining) {
        if (peer != null && _playerData.TryGetValue(peer.Id, out var current) && current == peer &&
            (!rejoining || peer.CurrentScene == foyer)) return;
        // Both outcomes use the authored statue/door exit. Progress, medals,
        // bindings and personal no-hit are settled only by FinishChallenge.
        ServerSaveData.Returns[member] = new EncounterReturn(foyer, ReturnKind.Wake, 0, 0, default) {
            EntryField = field
        };
        OnWorldChanged();
    }

    private bool RejoinChallenge(ServerPlayerData peer) {
        var member = peer.AuthKey;
        var scene = peer.CurrentScene;
        if (ServerSaveData.Returns.TryGetValue(member, out var pending) &&
            (pending.Kind == ReturnKind.Personal ||
                (pending.Kind == ReturnKind.Wake ? EncounterReturn.WakingRoom(pending.Scene) : pending.Scene) == scene)) {
            if (pending.Kind == ReturnKind.Victory) RecoverVictoryShade(member, pending);
            ServerSaveData.Returns.Remove(member);
            OnWorldChanged();
        }
        if (!_arenaLives.TryGetValue(scene, out var roster)) return false;
        if (roster.Away.TryGetValue(member, out var away)) peer.Vitals = away.Vitals;
        if (!roster.Eliminated(member) ||
            _encounters.TryGetValue(scene, out var fight) && fight.Activated) return false;
        // No fresh admission, death accounting or Shade creation. This visit
        // is immediately in Fallen even before the client's first input.
        return roster.Admit(member, peer.Id, peer.Room.Visit, true);
    }
}
