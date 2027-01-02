using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Game.Server.Save;
using Hkmp.Networking.Packet.Data;
using Hkmp.Serialization;
using Hkmp.Util;

namespace Hkmp.Game.Server;

internal abstract partial class ServerManager {
    // Ordinary victories piggyback on the reliable world change. Grimm's
    // audience and trial wins only have member receipts, so those use that
    // member's existing name list. Never forward another player's list.
    private void CommitSharedStatue(string name, bool notify = false) {
        if (name == null) return;
        foreach (var member in CampaignMemberKeys()) {
            if (!ServerSaveData.GrantStatue(member, name) || !notify) continue;
            var index = SaveDataMapping.Instance.PlayerDataIndices[ServerSaveData.BossSceneList];
            foreach (var peer in _playerData.Values)
                if (!peer.PendingAdmission && peer.AuthKey == member)
                    _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(index,
                        ServerSaveData.PlayerSaveData[member][index]);
        }
        if (OwnsLocalSaveCampaign) MemberSaveDue = true;
    }

    // The native no-hit callback and the simulator's victory can arrive in
    // either order. Never carry a candidate into the next attempt or session.
    private sealed class NoHitResult {
        internal uint Attempt;
        internal readonly HashSet<string> Reported = new();
        internal HashSet<string> Eligible;
    }

    private Dictionary<int, NoHitResult> _pantheonResults;

    private void BeginPantheon(int tier, uint attempt = 0) =>
        (_pantheonResults ??= new())[tier] = new NoHitResult { Attempt = attempt };
    private void FailPantheon(int tier) => _pantheonResults?.Remove(tier);

    private void ReportNoHit(ServerPlayerData player, byte[] report) {
        if (report.Length != 5 || report[0] is < 1 or > 5 || _pantheonResults == null ||
            !_pantheonResults.TryGetValue(report[0], out var result) || result.Attempt == 0 ||
            result.Attempt != BitConverter.ToUInt32(report, 1)) return;
        if (result.Eligible == null) {
            result.Reported.Add(player.AuthKey);
            return;
        }
        var field = SaveDataMapping.Instance.BossSequenceDoorCompletionVariables[report[0] - 1];
        if (!AwardNoHit(result, player.AuthKey, field)) return;
        var index = SaveDataMapping.Instance.PlayerDataIndices[field];
        var member = ServerSaveData.PlayerSaveData[player.AuthKey];
        _netServer.GetUpdateManagerForClient(player.Id)?.SetSaveUpdate(index, ServerSaveData.DoorFor(field, member));
        OnWorldChanged();
    }

    private bool AwardNoHit(NoHitResult result, string member, string field) {
        if (!result.Eligible.Remove(member) || !ServerSaveData.PlayerSaveData.TryGetValue(member, out var record))
            return false;
        var personal = ServerSaveData.ReadDoor(record, field);
        if (personal.NoHits) return false;
        personal.NoHits = true;
        record[SaveDataMapping.Instance.PlayerDataIndices[field]] = EncodeUtil.EncodeSaveDataValue(personal);
        return true;
    }

    // Called under the existing room lock for the final committed victory.
    // Native ChallengeBindings are Nail 1, Shell 2, Charms 4, Soul 8.
    private void CompletePantheon(int tier, int bindings, IEnumerable<string> noHitMembers) {
        if (tier is < 1 or > 5 || bindings is < 0 or > 15) return;
        var map = SaveDataMapping.Instance;
        var field = map.BossSequenceDoorCompletionVariables[tier - 1];
        var index = map.PlayerDataIndices[field];
        var shared = ServerSaveData.ReadDoor(ServerSaveData.GlobalSaveData, field);
        shared.Completed = true;
        shared.BoundNail |= (bindings & 1) != 0;
        shared.BoundShell |= (bindings & 2) != 0;
        shared.BoundCharms |= (bindings & 4) != 0;
        shared.BoundSoul |= (bindings & 8) != 0;
        shared.AllBindings |= bindings == 15;
        ServerSaveData.GlobalSaveData[index] = EncodeUtil.EncodeSaveDataValue(shared);

        if (_pantheonResults != null && _pantheonResults.TryGetValue(tier, out var result)) {
            result.Eligible = new HashSet<string>(noHitMembers);
            foreach (var member in result.Reported) AwardNoHit(result, member, field);
            result.Reported.Clear();
        }
        BroadcastDoor(field);
        OnWorldChanged();
    }

    private void BroadcastDoor(string field) {
        var index = SaveDataMapping.Instance.PlayerDataIndices[field];
        foreach (var peer in _playerData.Values) {
            ServerSaveData.PlayerSaveData.TryGetValue(peer.AuthKey, out var member);
            _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(index, ServerSaveData.DoorFor(field, member));
        }
    }

    // Retain the exact normal/dream field. A late Radiant join does not
    // earn Attuned or Ascended and the grant survives an absent recipient.
    private void CompleteStatue(string field, int level, IEnumerable<string> members) {
        var map = SaveDataMapping.Instance;
        if (level is < 0 or > 2 || field == "statueStateZote" ||
            !map.BossStatueCompletionVariables.Contains(field)) return;
        var index = map.PlayerDataIndices[field];
        var changed = false;
        foreach (var member in members) {
            if (!ServerSaveData.PlayerSaveData.TryGetValue(member, out var personal)) continue;
            var previous = personal.TryGetValue(index, out var raw) && raw is [var flags] ? flags : 0;
            var updated = (byte) (previous | 1 << (level + 2));
            if (updated == previous) continue;
            personal[index] = [updated];
            changed = true;
            foreach (var peer in _playerData.Values)
                if (peer.AuthKey == member)
                    _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(index, personal[index]);
        }
        if (changed) OnWorldChanged();
    }

    private bool HandleGodhomeProgress(ServerPlayerData player, string field, SaveUpdate packet) {
        var map = SaveDataMapping.Instance;
        var index = packet.SaveDataIndex;
        var value = packet.Value;
        bool InRoom(string room) => player.CurrentScene == room || player.OccupiedRoomsVisited.ContainsKey(room);

        if (Array.IndexOf(SaveDataMapping.GodhomeUnlocks, field) >= 0) {
            if (value is not [1] || ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, index)) return true;
            var valid = field switch {
                "bossDoorCageUnlocked" => InRoom("GG_Atrium") && ServerSaveData.CompletedThrough(3),
                "finalBossDoorUnlocked" => InRoom("GG_Atrium") && ServerSaveData.CompletedThrough(4),
                "blueRoomDoorUnlocked" => InRoom("GG_Atrium") && ServerSaveData.BindingCount() >= 8,
                "blueRoomActivated" => InRoom("GG_Blue_Room") && ServerSaveData.BindingCount() >= 8 &&
                    ServerSaveData.PlayerSaveData.TryGetValue(player.AuthKey, out var actor) &&
                    ServerSaveData.IsSet(actor, map.PlayerDataIndices["hasDreamNail"]),
                _ => false
            };
            if (valid && TryCommitWorldFlag(index)) {
                // The opener may arrive before the Atrium packet.
                var door = map.PlayerDataIndices["blueRoomDoorUnlocked"];
                if (field == "blueRoomActivated" && TryCommitWorldFlag(door)) BroadcastWorldFlag(door);
                PublishWorldFlag(index);
            }
            return true;
        }

        var tier = map.BossSequenceDoorCompletionVariables.IndexOf(field) + 1;
        if (tier == 0 && (!field.StartsWith("statueState", StringComparison.Ordinal) ||
            !map.BossStatueCompletionVariables.Contains(field))) return false;
        if (!ServerSaveData.PlayerSaveData.TryGetValue(player.AuthKey, out var member)) return true;
        member.TryGetValue(index, out var prior);
        if (tier == 0) {
            // Preserve presentation and variant selection but source the
            // three medal bits exclusively from CompleteStatue.
            if (value is not [var flags] || (flags & 128) != 0) return true;
            const int medals = 4 | 8 | 16;
            const int usingAltVersion = 64;
            var old = prior is [var previous] ? previous : 0;
            var next = (byte) ((flags & ~medals) | (old & ~usingAltVersion));
            if (next != old) {
                member[index] = [next];
                OnWorldChanged();
            }
            return true;
        }

        BossSequenceDoorCompletion incoming;
        try {
            incoming = (BossSequenceDoorCompletion) EncodeUtil.DecodeSaveDataValue(field, value);
        } catch (ArgumentException) {
            return true;
        }
        var personal = ServerSaveData.ReadDoor(member, field);
        incoming.NoHits = false; // Only the attempt-bound native report can earn this.
        personal.IncludePersonal(incoming);
        var updated = EncodeUtil.EncodeSaveDataValue(personal);
        var changed = prior == null ? updated.Length > 2 : !prior.SequenceEqual(updated);
        if (changed) member[index] = updated;

        // Only the native access bits may originate in an Atrium snapshot.
        // Ignore provisional wins, losses and stale binding histories.
        var shared = ServerSaveData.ReadDoor(ServerSaveData.GlobalSaveData, field);
        if ((incoming.CanUnlock && !shared.CanUnlock || incoming.Unlocked && !shared.Unlocked) &&
            InRoom(tier == 5 ? "GG_Atrium_Roof" : "GG_Atrium") &&
            (tier < 4 || ServerSaveData.CompletedThrough(tier - 1)) &&
            (tier != 5 || ServerSaveData.HasVoidHeart(player.AuthKey))) {
            shared.CanUnlock |= incoming.CanUnlock;
            shared.Unlocked |= incoming.Unlocked;
            ServerSaveData.GlobalSaveData[index] = EncodeUtil.EncodeSaveDataValue(shared);
            BroadcastDoor(field);
            changed = true;
        }
        if (changed) OnWorldChanged();
        return true;
    }
}
