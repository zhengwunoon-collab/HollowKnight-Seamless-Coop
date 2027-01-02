// Adapted from HKMultiplayerMOD 999e9563, Yesid Robayo, MIT. See THIRD_PARTY.md.
using System;

namespace Hkmp.Networking.Transport;

// One lobby operation at a time. Receipt of an invitation only populates a menu choice.
internal sealed class SteamSession : IDisposable {
    private readonly ISteamPlatform _platform;
    private readonly byte[] _buffer = new byte[SteamFrame.MaxSize];
    private ulong _lobby, _owner, _invitation, _inviter;
    private Action<bool> _completion;
    private bool _cancelled;
    private string _sent;
    internal bool Friends { get; private set; }
    internal LobbyJoinResult Failure { get; private set; }

    // SteamPresence (HKMultiplayerMOD 999e9563, MIT). Never publish connect,
    // lobby, area, code or player identity. Only clear what we published.
    internal void SetStatus(string status) {
        if (_platform is not IPartyPresence presence) return;
        if (Client == null || !Online) status = null;
        if (status == _sent) return;
        presence.SetPartyStatus(status);
        _sent = status;
    }


    internal SteamEncryptedTransport Client { get; private set; }
    internal SteamEncryptedTransportServer Server { get; private set; }
    internal bool Hosting => Server != null;
    internal bool Busy => _completion != null;
    internal bool Cancelled => _cancelled;
    internal bool Invited => _invitation != 0;
    internal SteamTiming Timing => (_platform as ISteamTiming)?.Timing;
    internal string Nickname => (_platform as ISteamProfile)?.Nickname;
    internal bool CanInvite => Hosting && InvalidReason() == null && (_platform as ISteamProfile)?.Overlay != false;
    internal bool Online => _platform.Online;
    internal event Action Lost;
    internal event Action InvitationReceived;

    internal static void Trace(string entry) =>
        Hkmp.Logging.Logger.Info($"[SteamCheck] {DateTime.UtcNow:HHmmss} {entry}");

    internal SteamSession(ISteamPlatform platform) {
        _platform = platform;
        platform.JoinRequested += Offer;
    }

    internal void Offer(ulong lobby, ulong inviter) {
        if (lobby == 0 || Busy || Client != null || inviter == _platform.LocalId) return;
        _invitation = lobby;
        _inviter = inviter;
        Trace("offer");
        InvitationReceived?.Invoke();
    }

    internal void Decline() {
        if (Invited) Trace("decline");
        _invitation = _inviter = 0;
    }

    internal void Host(bool friends, Action<bool> done) {
        if (Busy || Client != null || !Online) { done(false); return; }
        Decline();
        _completion = done;
        _cancelled = false;
        Trace(friends ? "friends" : "private");
        Friends = friends;
        _platform.CreateLobby(friends, lobby => Complete(lobby, _platform.LocalId, true));
    }

    internal void Confirm(ulong invitation, Action<bool> done) {
        Failure = LobbyJoinResult.Gone;
        if (Busy || Client != null || !Invited || invitation != _invitation || !Online) { done(false); return; }
        var inviter = _inviter;
        _invitation = _inviter = 0;
        Trace("confirm");
        _completion = done;
        _cancelled = false;
        _platform.JoinLobby(invitation, outcome => Complete(invitation, inviter, false, outcome));
    }

    internal ulong Invitation => _invitation;

    private void Complete(ulong lobby, ulong inviter, bool host, LobbyJoinResult result = LobbyJoinResult.Ok) {
        var done = _completion;
        Failure = result;
        _completion = null;
        var owner = Online ? _platform.Owner : 0;
        if (_cancelled || result != LobbyJoinResult.Ok || !Online || lobby == 0 || lobby != _platform.Lobby ||
            owner == 0 || host != (owner == _platform.LocalId) || (inviter != 0 && inviter != owner) ||
            !_platform.InLobby(owner) || !_platform.InLobby(_platform.LocalId)) {
            if (Failure == LobbyJoinResult.Ok) Failure = LobbyJoinResult.Gone;
            _platform.LeaveLobby();
            Trace(_cancelled ? "cancelled" : "rejected");
            if (!_cancelled) done?.Invoke(false);
            return;
        }
        _lobby = lobby;
        _owner = owner;
        if (host) Server = new SteamEncryptedTransportServer(_platform);
        Client = new SteamEncryptedTransport(_platform, owner);
        Trace(host ? "host" : "guest");
        done?.Invoke(true);
    }

    internal void Invite() {
        if (CanInvite) {
            Trace("invite");
            _platform.OpenInviteDialog();
        }
    }

    private string InvalidReason() =>
        !Online ? "offline" : _platform.Lobby != _lobby ? "lobby-changed" : _platform.Owner != _owner ? "owner-changed" :
        !_platform.InLobby(_owner) ? "owner-left" : !_platform.InLobby(_platform.LocalId) ? "local-left" : null;

    internal void Update() {
        if (Client == null) return;
        var failure = InvalidReason();
        if (Client.Writer?.Failed == true) failure = "link-failed";
        if (failure != null || Client.Overflow) {
            if (Client.Writer != null) Client.Writer.Failed = true;
            Trace(Client.Overflow ? "overflow" : failure);
            Lost?.Invoke();
            Close();
            return;
        }

        var timing = Timing;
        timing?.Frame();
        Server?.ReapDepartures();
        Client?.Poll();
        int received = 0;
        for (; received < SteamFrame.BatchSize && Client != null; received++) {
            var length = _platform.Receive(_buffer, out var peer);
            if (length < 0) break;
            if (length == 0) {
                Trace("link-failed");
                if (Hosting) Server.Fail(peer);
                else if (peer == _owner) {
                    Lost?.Invoke();
                    Close();
                    return;
                }
                continue;
            }
            if (Hosting) Server.Receive(peer, _buffer, length);
            else Client.Receive(peer, _buffer, length);
        }
        timing?.Pumped(received);
    }

    internal void Close() {
        SetStatus(null);
        if (Client != null) Trace("closed");
        _cancelled = true;
        Client?.Disconnect();
        Server?.Stop();
        Client = null;
        Server = null;
        _owner = _lobby = 0;
        _platform.LeaveLobby();
    }

    public void Dispose() {
        Close();
        _platform.JoinRequested -= Offer;
        _platform.Dispose();
    }
}
