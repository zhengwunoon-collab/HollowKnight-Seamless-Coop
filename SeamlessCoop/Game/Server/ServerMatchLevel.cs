// Adapted from HKMultiplayerMOD HostSettings.Set/Broadcast/OnPlayerJoined and
// MatchHostLevel.OnRequest (999e9563, MIT, Copyright 2026 Yesid Robayo).
using System;
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Logging;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using Clip = Hkmp.Animation.AnimationClip;

namespace Hkmp.Game.Server;

internal abstract partial class ServerManager {
    protected bool AllowMatchHost;
    protected Func<string, System.Collections.Generic.Dictionary<ushort, byte[]>, MatchProgress, bool> PublishMatch;
    private int _settingsRevision;

    private bool MatchedMap(string member) =>
        ServerSaveData.PlayerSaveData.TryGetValue(member, out var personal) &&
        Save.ServerSaveData.IsSet(personal, SaveDataMapping.Instance.MatchedMap);

    private byte[] MatchSettings(ServerPlayerData peer) {
        var msg = new MatchLevel(MatchAction.Settings, peer.Gifts.Login, 0, _settingsRevision);
        var enabled = (byte)(AllowMatchHost ? 1 : 0);
        var host = (byte)(OwnsLocalSave(peer.AuthKey) ? 1 : 0);
        if (!peer.MatchExtrasOffered) return msg.Bytes(enabled, host);
        var map = (byte)(MatchedMap(peer.AuthKey) ? 1 : 0);
        if (!peer.PeerMatchOffered) return msg.Bytes(enabled, host, map);
        if (!peer.RoyalMatchOffered) return msg.Bytes(enabled, host, map, 3);
        var guard = ServerSaveData.PlayerSaveData.TryGetValue(peer.AuthKey, out var personal)
            ? MatchProgress.CharmGuard(personal) : (byte)0;
        return guard != 0 ? msg.Bytes(enabled, host, map, 4, guard) : msg.Bytes(enabled, host, map, 4);
    }

    private void SendMatch(ServerPlayerData peer, byte[] bytes) =>
        _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(MatchLevel.Index, bytes);

    private static bool Seated(ServerPlayerData peer) => (Clip)peer.AnimationId is
        Clip.Sit or Clip.SitLean or Clip.SittingAsleep or Clip.SitFallAsleep or Clip.SitMapOpen or
        Clip.SitMapClose or Clip.SitIdle;

    // Only a roster number and public slot cross the wire. The actual login
    // objects stay here, including through room/lease changes.
    private bool CanSource(ServerPlayerData peer, ServerPlayerData member) =>
        member != null && member != peer && member.AuthKey != peer.AuthKey && !member.PendingAdmission &&
        member.Gifts.Login != 0 && member.Room.Visit != 0 &&
        _playerData.TryGetValue(member.Id, out var live) && live == member &&
        ServerSaveData.PlayerSaveData.ContainsKey(member.AuthKey);

    // Called under the same room lock as M15, M16, admission and campaign snapshots.
    private void OnMatchLevel(ServerPlayerData peer, byte[] bytes, bool onMain = false) {
        if (!OwnsLocalSaveCampaign || !peer.MatchOffered || peer.PendingAdmission) return;
        var msg = MatchLevel.Read(bytes);
        if (msg.Login == 0 || msg.Login != peer.Gifts.Login) return;
        var confirming = msg.Action is MatchAction.Confirm or MatchAction.ConfirmKingsoul;
        if (msg.Action == MatchAction.ConfirmKingsoul && !peer.RoyalMatchOffered) return;
        var selection = msg.Action == MatchAction.Request || confirming;
        var detailed = selection && peer.PeerMatchOffered;
        var extras = MatchExtras.None;
        MatchCategory categories = MatchCategory.None;
        ServerPlayerData member = null;
        if (detailed) {
            if (bytes.Length != MatchLevel.Header + 8) return;
            var offset = MatchLevel.Header;
            var roster = BitConverter.ToInt32(bytes, offset);
            var slot = BitConverter.ToUInt16(bytes, offset + 4);
            categories = (MatchCategory)BitConverter.ToUInt16(bytes, offset + 6);
            if (categories == MatchCategory.None || (categories & ~MatchLevel.Available(peer.RoyalMatchOffered)) != 0) return;
            if (roster == peer.MatchRoster && _playerData.TryGetValue(slot, out var current) &&
                peer.MatchSources?.Contains((slot, current.Gifts.Login)) == true) member = current;
        } else if (bytes.Length != MatchLevel.Header) {
            if (!selection || !peer.MatchExtrasOffered || bytes.Length != MatchLevel.Header + 1) return;
            extras = (MatchExtras)bytes[MatchLevel.Header];
            if (extras == MatchExtras.None || (extras & ~(MatchExtras.Maps | MatchExtras.Tram)) != 0) return;
        }
        if (msg.Action is MatchAction.Enable or MatchAction.Disable) {
            if (!OwnsLocalSave(peer.AuthKey) || msg.Request != _settingsRevision) return;
            AllowMatchHost = msg.Action == MatchAction.Enable;
            _settingsRevision++;
            foreach (var target in _playerData.Values.Where(p => p.MatchOffered)) {
                if (target.MatchOffer != null) target.MatchOffer.Expires = DateTime.MinValue;
                SendMatch(target, MatchSettings(target));
            }
            OnWorldChanged();
            Logger.Info($"[M20] enabled={AllowMatchHost} revision={_settingsRevision}");
            return;
        }

        if (msg.Request <= 0 || (!peer.PeerMatchOffered && OwnsLocalSave(peer.AuthKey))) return;
        void Reply(MatchAction action, params byte[] data) =>
            SendMatch(peer, (msg with { Action = action }).Bytes(data));

        if (msg.Action == MatchAction.Cancel) {
            peer.LastMatchRequest = System.Math.Max(msg.Request, peer.LastMatchRequest);
            if (peer.MatchOffer?.Request <= msg.Request) peer.MatchOffer = null;
            return;
        }

        var pending = peer.MatchOffer;
        if (msg.Action is MatchAction.Request or MatchAction.Sources) {
            if (msg.Request <= peer.LastMatchRequest) return;
            peer.LastMatchRequest = msg.Request;
        } else if (!confirming) return;
        else if (peer.AppliedMatchRequest == msg.Request) {
            // The reliable Applied receipt is already in flight. A second
            // refusal could arrive first and invalidate that exact receipt.
            return;
        } else if (pending?.Request != msg.Request) {
            Reply(MatchAction.Refused);
            return;
        } else if (!onMain && PublishMatch != null) {
            // Run file publication on the same thread as native game saves.
            // At most one confirmation per preview can wait for the next Update.
            if (!pending.Queued) {
                pending.Queued = true;
                _matchCommits.Enqueue((peer, bytes));
            }
            return;
        }
        peer.MatchOffer = null;
        if (!AllowMatchHost || msg.Visit == 0 || msg.Visit != peer.Room.Visit || !Seated(peer) ||
            !ServerSaveData.PlayerSaveData.TryGetValue(peer.AuthKey, out var personal)) {
            Reply(MatchAction.Refused);
            return;
        }
        if (msg.Action == MatchAction.Sources) {
            if (!peer.PeerMatchOffered) return;
            peer.MatchRoster = msg.Request;
            var sources = _playerData.Values.Where(p => CanSource(peer, p)).OrderBy(p => p.Id).ToArray();
            peer.MatchSources = sources.Select(p => (p.Id, p.Gifts.Login)).ToArray();
            var list = new Packet();
            list.Write((byte)sources.Length);
            foreach (var source in sources) {
                list.Write(source.Id);
                list.Write(OwnsLocalSave(source.AuthKey));
                list.Write(source.Username);
            }
            Reply(MatchAction.Sources, list.ToArray());
            return;
        }
        if (!detailed) member = _playerData.Values.FirstOrDefault(p => OwnsLocalSave(p.AuthKey));
        if (!CanSource(peer, member)) {
            Reply(detailed ? MatchAction.Departed : MatchAction.Refused);
            return;
        }
        var record = ServerSaveData.PlayerSaveData[member.AuthKey];
        var plan = detailed ? MatchProgress.BuildSelected(record, personal, categories)
            : MatchProgress.Build(record, personal, extras);
        if (peer.RoyalMatchOffered) plan.ProtectCharmAwards(personal);
        // An ordinary confirmation cannot spend a fragment offer, including Select All.
        var royalGain = plan.Summary.Length == 20 && plan.Summary[19] != 0;
        if (confirming && (royalGain != (msg.Action == MatchAction.ConfirmKingsoul) ||
            pending.Visit != msg.Visit || pending.SourceLogin != member.Gifts.Login || pending.SourceSlot != member.Id ||
            pending.Revision != _settingsRevision || DateTime.UtcNow > pending.Expires || !pending.Same(plan))) {
            Reply(MatchAction.Refused);
            return;
        }
        // Only selected, negotiated previews have the two extra stage bytes.
        byte[] summary = (categories & MatchCategory.Kingsoul) != 0 && !royalGain
            ? [..plan.Summary, 0, 0] : plan.Summary;
        if (plan.Changes.Count == 0) {
            Reply(MatchAction.Current, detailed ? summary : []);
            return;
        }
        if (msg.Action == MatchAction.Request) {
            plan.Request = msg.Request;
            plan.Visit = msg.Visit;
            plan.SourceLogin = member.Gifts.Login;
            plan.SourceSlot = member.Id;
            plan.Revision = _settingsRevision;
            plan.Expires = DateTime.UtcNow.AddSeconds(MatchLevel.ConfirmSeconds);
            peer.MatchOffer = plan;
            Reply(MatchAction.Preview, detailed ? [..summary, ..plan.Receipt()] : plan.Summary);
            return;
        }
        var receipt = pending.Receipt();
        // Also refresh the native checkpoint if an unsaved payment or
        // milestone prevented publication. A retry must request a new preview.
        MemberSaveDue = true;
        if (PublishMatch != null && !PublishMatch(peer.AuthKey, personal, pending)) {
            Reply(MatchAction.Refused);
            return;
        }
        foreach (var entry in pending.Changes) personal[entry.Key] = entry.Value;
        OnWorldChanged();
        peer.AppliedMatchRequest = msg.Request;
        Reply(MatchAction.Applied, receipt);
        Logger.Info($"[M20] peer={peer.Id} source={member.Id} request={msg.Request} gains={string.Join(",", plan.Summary)}");
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<(ServerPlayerData Peer, byte[] Data)> _matchCommits = new();

    protected void CommitMatches() {
        while (_matchCommits.TryDequeue(out var work)) {
            lock (_roomLock) {
                if (_playerData.TryGetValue(work.Peer.Id, out var live) && live == work.Peer && Save.CampaignFiles.Hosting)
                    OnMatchLevel(live, work.Data, true);
            }
        }
    }
}
