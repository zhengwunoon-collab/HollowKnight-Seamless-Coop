using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Game.Server.Save;
using Hkmp.Networking.Packet.Data;
using static Hkmp.Networking.Packet.Data.GodhomeDoor;

namespace Hkmp.Game.Server;

internal abstract partial class ServerManager {
    // The native challenge selection belongs to a run. Membership of a *fight*
    // still belongs exclusively to ChallengeParticipants, after physical entry.
    private sealed class Run {
        internal ushort Field;
        internal string Name;
        internal int Tier;
        internal uint Id;
        internal byte Choice, Stage;
        internal string[] Route;
        internal bool Flower;
        internal readonly Dictionary<string, Visitor> Party = new();
        internal string Room => Key(Stage);
        internal string Key(byte stage) => Route[stage] + "#" + Id + "." + stage;

        internal Ticket View(uint request, Visitor visitor = null) => new(Field, Id, Choice, Stage,
            (byte) ((Flower ? GodhomeDoor.Flower : 0) | (visitor is { Clean: false } ? Damaged : 0) |
                    (visitor is { Revive: true } ? NextLife : 0)), request);

        internal byte Next(byte stage) {
            do { stage++; } while (stage < Route.Length && Route[stage] == null);
            return stage;
        }

        internal bool Advance() {
            var next = Next(Stage);
            if (next >= Route.Length) return false;
            Stage = next;
            return true;
        }
    }

    private sealed class Visitor {
        internal bool Clean, Revive, Ready, Admitted, Rejoining;
        internal byte Stage;
        internal ServerPlayerData Peer;
        internal EncounterVitals Vitals;
        internal EncounterVitals ReturnVitals => Revive ? Vitals with { Masks = 1, Blue = 0 } : Vitals;
    }

    private readonly Dictionary<ushort, Run> _runs = new();
    private uint _nextRun;

    private Run RunOf(string member) => _runs.Values.FirstOrDefault(run => run.Party.ContainsKey(member));

    private void ReplyDoor(ServerPlayerData peer, Ticket ticket, byte op) =>
        _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(GodhomeDoor.Index,
            ticket.Bytes(op, peer.Gifts.Login, peer.Room));

    private void OnGodhomeDoor(ServerPlayerData peer, byte[] bytes) {
        if (!peer.CooperativeChallenges || peer.Room.Generation == 0 ||
            !GodhomeDoor.Read(bytes, peer.Gifts.Login, peer.Room, out var ticket)) return;
        var map = SaveDataMapping.Instance;
        if (!map.PlayerDataIndices.TryGetValue(ticket.Field, out string field)) return;
        var tier = Tier(field);
        if (tier == 0 && !map.BossStatueCompletionVariables.Contains(field)) return;
        _runs.TryGetValue(ticket.Field, out var run);
        var member = peer.AuthKey;
        if (bytes[0] == Ready) {
            if (run == null || run.Id != ticket.Attempt || run.Route[run.Stage] != "GG_Spa" ||
                peer.CurrentScene != run.Room || !run.Party.TryGetValue(member, out var visitor) ||
                visitor.Peer != peer || ticket.Stage != run.Stage) return;
            visitor.Ready = ticket.Choice == 1;
            ReleaseRest(run);
            return;
        }
        if (peer.CurrentScene != Foyer(tier)) return;
        if (bytes[0] == Resume) {
            if (run?.Id == ticket.Attempt && run.Party.TryGetValue(member, out var current) &&
                current.Rejoining && current.Peer == peer) ReplyResume(run, current);
            else ReplyDoor(peer, ticket, Closed);
            return;
        }
        if (bytes[0] == Leave) {
            if (run?.Id == ticket.Attempt && run.Party.TryGetValue(member, out var seat) && !seat.Admitted)
                LeaveRun(run, member, false);
            return;
        }
        if (bytes[0] is not (Inspect or Enter)) return;
        void Info() => ReplyDoor(peer, run?.View(ticket.Request) ??
            new Ticket(ticket.Field, 0, 0, 0, 0, ticket.Request), Inspect);
        if (bytes[0] == Inspect) { Info(); return; }
        if (ticket.Attempt != (run?.Id ?? 0)) { Info(); return; }
        if (RunOf(member) != null || tier == 5 && !ServerSaveData.HasVoidHeart(member)) {
            ReplyDoor(peer, ticket, Closed);
            return;
        }
        var route = Route(field, ticket.Choice, ticket.Flags == 1);
        if (route == null ||
            run != null && (ticket.Choice != run.Choice || !route.SequenceEqual(run.Route))) {
            ReplyDoor(peer, ticket, Closed);
            return;
        }
        peer.ClosedChallenge = null;
        var starting = run == null;
        if (starting) {
            run = new Run {
                Field = ticket.Field, Name = field, Tier = tier, Id = checked(++_nextRun),
                Choice = ticket.Choice, Route = route, Flower = tier == 5 &&
                    ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, map.PlayerDataIndices["givenGodseekerFlower"])
            };
            _runs.Add(ticket.Field, run);
            if (tier != 0) BeginPantheon(tier, run.Id);
        }
        var entered = new Visitor { Peer = peer, Clean = starting || run.Stage == 0 &&
            !_encounters.ContainsKey(run.Room), Stage = run.Stage };
        run.Party.Add(member, entered);
        ReplyDoor(peer, run.View(ticket.Request, entered), Enter);
    }

    // A late entrant can be loading the previous room when its controller
    // commits. Keep them out of the retired lease and resume at the live step.
    private string EnterChallenge(ServerPlayerData peer, string scene) {
        var member = peer.AuthKey;
        var run = RunOf(member);
        if (run == null) {
            if (peer.ClosedChallenge is { } expired && (Battle(scene) || scene == "GG_Spa"))
                return scene + "#expired." + expired.Attempt;
            return scene;
        }
        var seat = run.Party[member];
        if (seat.Peer != peer) return scene;
        if (seat.Rejoining && scene == Foyer(run.Tier)) return scene;
        if (scene == "GG_Boss_Door_Entrance" && run.Tier != 0) return scene + "#" + run.Id;
        if (scene == run.Route[run.Stage]) {
            seat.Rejoining = false;
            seat.Stage = run.Stage;
            seat.Ready = false;
            // Commit the authorized life only on a real visit. A second
            // disconnect before the first report must see the same result.
            peer.Vitals = seat.Vitals = seat.ReturnVitals;
            seat.Revive = false;
            return run.Room;
        }
        if (seat.Stage < run.Stage) {
            // A ticket names the destination. A continuing Knight instead
            // loads the native successor of the last room they entered.
            var next = run.Next(seat.Stage);
            if (run.Route[seat.Stage] == scene ||
                seat.Admitted && !seat.Rejoining && next < run.Stage && run.Route[next] == scene) {
                seat.Clean = false;
                return scene + "#retired." + run.Id;
            }
        }
        // Non-combat narrative interludes lead to the next native scene.
        if (run.Tier != 0 && !BossRoster.Godhome(run.Route[run.Stage]) && run.Route[run.Stage] != "GG_Spa" &&
            run.Stage + 1 < run.Route.Length && scene == run.Route[run.Stage + 1]) {
            run.Advance();
            seat.Rejoining = false;
            seat.Stage = run.Stage;
            return run.Room;
        }
        LeaveRun(run, member, false);
        return scene;
    }

    // Another clear can overtake the reply itself. Track the destination
    // actually issued, not the stage that was current at login. A ticket
    // alone never admits or revives the returning Knight.
    private void ReplyResume(Run run, Visitor seat) {
        seat.Stage = run.Stage;
        ReplyDoor(seat.Peer, run.View(0, seat), Resume);
    }

    // Login and room generation are only both valid after the room bootstrap.
    private void ConfirmChallengeVisit(ServerPlayerData peer) {
        if (peer.CurrentScene.Contains("#retired.") && RunOf(peer.AuthKey) is { } run)
            ReplyResume(run, run.Party[peer.AuthKey]);
        if (peer.ClosedChallenge is { } closed && peer.CurrentScene.Contains("#expired.")) {
            peer.ClosedChallenge = null;
            ReplyDoor(peer, closed, Closed);
        }
    }

    private void AdmitChallenge(ServerPlayerData peer, bool dead) {
        var run = RunOf(peer.AuthKey);
        if (run == null || peer.CurrentScene != run.Room) return;
        var seat = run.Party[peer.AuthKey];
        seat.Admitted = true;
        if (dead) seat.Clean = false;
    }

    private void ReleaseRest(Run run) {
        if (run.Route[run.Stage] != "GG_Spa") return;
        var group = run.Party.Values.Where(v => v.Peer != null).ToArray();
        if (group.Length == 0 || group.Any(v => v.Peer.CurrentScene != run.Room || !v.Ready)) return;
        var ticket = run.View(0);
        foreach (var seat in group) {
            seat.Ready = false;
            ReplyDoor(seat.Peer, ticket, Ready);
        }
        run.Advance();
    }

    private void LeaveRun(Run run, string member, bool disconnected) {
        var seat = run.Party[member];
        if (disconnected && seat.Admitted) {
            seat.Peer = null;
            seat.Clean = seat.Ready = false;
        } else run.Party.Remove(member);
        if (run.Party.Values.All(v => v.Peer == null)) EndRun(run, false);
        else ReleaseRest(run);
    }

    private void EndRun(Run run, bool victory) {
        if (!_runs.Remove(run.Field)) return;
        if (!victory && run.Tier != 0) FailPantheon(run.Tier);
        foreach (var (member, seat) in run.Party) {
            if (seat.Admitted) QueueGodhomeReturn(member, run.Name, Foyer(run.Tier), seat.Peer, seat.Rejoining);
            // An admitted Knight can still be loading the next fight (or
            // its correction) when the leader finishes or loses the run.
            if (seat.Peer != null && (!seat.Admitted || seat.Rejoining || seat.Peer.CurrentScene != run.Room)) {
                var ticket = run.View(0, seat);
                seat.Peer.ClosedChallenge = ticket;
                // An accepted Knight in the foyer may already be loading. Closing
                // that visit would consume the ticket before ConfirmChallengeVisit.
                // A reconnect still waiting in the foyer checks Resume separately.
                if (seat.Peer.CurrentScene == run.Room)
                    ReplyDoor(seat.Peer, ticket, Closed);
            }
        }
    }

    private void FinishChallenge(string scene, bool victory) {
        var run = _runs.Values.FirstOrDefault(r => r.Room == scene);
        if (run == null) return;
        if (victory) {
            if (run.Tier == 0) {
                CompleteStatue(run.Name, run.Choice, run.Party.Where(pair => pair.Value.Admitted).Select(pair => pair.Key));
            } else if (run.Advance()) {
                if (_arenaLives.TryGetValue(scene, out var participants)) {
                    foreach (var pair in run.Party)
                        if (participants.Eliminated(pair.Key)) pair.Value.Revive = true;
                }
                return;
            } else {
                CompletePantheon(run.Tier, run.Choice,
                    run.Party.Where(pair => pair.Value.Admitted && pair.Value.Clean).Select(pair => pair.Key));
            }
        }
        EndRun(run, victory);
    }

    private void RejoinChallenge(ServerPlayerData peer, CurrentSave save) {
        save.SaveData[GodhomeDoor.Index] = [1];
        var run = RunOf(peer.AuthKey);
        if (run == null || run.Tier == 5 && !ServerSaveData.HasVoidHeart(peer.AuthKey)) return;
        var seat = run.Party[peer.AuthKey];
        if (seat.Peer != null) return;
        seat.Peer = peer;
        seat.Rejoining = true;
        seat.Stage = run.Stage;
        save.SaveData[GodhomeDoor.Index] = run.View(0, seat).Bytes(Resume, peer.Gifts.Login, default);
        var dead = !seat.Revive && _arenaLives.TryGetValue(run.Room, out var roster) && roster.Eliminated(peer.AuthKey);
        var state = new EncounterReturn(run.Route[run.Stage], dead ? ReturnKind.GodhomeFallen : ReturnKind.Godhome,
            0, 0, seat.ReturnVitals);
        save.SaveData[EncounterReturn.Index] = state.Bytes();
    }
}
