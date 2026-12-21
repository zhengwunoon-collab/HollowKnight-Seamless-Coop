// Adapted from HKMultiplayerMOD 999e9563, Yesid Robayo, MIT. See THIRD_PARTY.md.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Hkmp.Networking.Packet.Data;
using Steamworks;

namespace Hkmp.Networking.Transport;

// The game's SteamOnlineSubsystem owns Init, RunCallbacks and Shutdown.
internal sealed class SteamworksPlatform : ISteamPlatform, IPartyPresence, ISteamTiming, ISteamProfile {
    public string Nickname => Online ? SteamFriends.GetPersonaName() : null;
    public bool Overlay => Online && SteamUtils.IsOverlayEnabled();
    public SteamTiming Timing { get; private set; } = new();
    private const int Channel = 367520;
    private const int ReceiveBatchSize = 64;
    internal static bool MatchesOrigin(ulong owner, string current, string previous) {
        string id = owner.ToString();
        return owner != 0 && previous == id && (string.IsNullOrEmpty(current) || current == id);
    }

    private const string Origin = "seamless_origin";
    private const string LegacyOrigin = "hkmp_origin";
    private readonly IntPtr[] _messages = new IntPtr[ReceiveBatchSize];
    private int _batchCount;
    private int _batchIndex;
    private readonly IntPtr _sendBuffer = Marshal.AllocHGlobal(SteamFrame.MaxSize);
    private readonly object _sendLock = new();
    private readonly object _receiveLock = new();
    private readonly List<ulong> _failed = new();
    private int _lastSample;
    private int _received;
    private readonly HashSet<ulong> _channels = new();
    private readonly Callback<SteamNetworkingMessagesSessionRequest_t> _sessionRequest;
    private readonly Callback<GameLobbyJoinRequested_t> _joinRequested;
    private readonly CallResult<LobbyCreated_t> _lobbyCreated;
    private readonly CallResult<LobbyEnter_t> _lobbyEntered;
    private Action<ulong> _onCreated;
    private Action<LobbyJoinResult> _onEntered;
    private bool _disposed;

    public ulong LocalId { get; }
    public ulong Lobby { get; private set; }
    public event Action<ulong, ulong> JoinRequested;
    public bool Online {
        get {
            try {
                return !_disposed && SteamUser.BLoggedOn() && SteamUser.GetSteamID().m_SteamID == LocalId;
            } catch (InvalidOperationException) {
                return false;
            }
        }
    }

    public ulong Owner {
        get {
            if (Lobby == 0) return 0;
            var lobby = new CSteamID(Lobby);
            var owner = SteamMatchmaking.GetLobbyOwner(lobby);
            // A lobby transferred to a remaining guest is no longer the originating session.
            return MatchesOrigin(owner.m_SteamID, SteamMatchmaking.GetLobbyData(lobby, Origin),
                SteamMatchmaking.GetLobbyData(lobby, LegacyOrigin)) ? owner.m_SteamID : 0;
        }
    }

    private SteamworksPlatform(ulong localId) {
        LocalId = localId;
        _sessionRequest = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
        _joinRequested = Callback<GameLobbyJoinRequested_t>.Create(request =>
            JoinRequested?.Invoke(request.m_steamIDLobby.m_SteamID, request.m_steamIDFriend.m_SteamID));
        _lobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
        _lobbyEntered = CallResult<LobbyEnter_t>.Create(OnLobbyEntered);
    }

    public static ISteamPlatform TryCreate() {
#if HK_MAC
        // Unity resolves the game's "steam_api" import from the Steam native plugin bundle.
        // Check the game-supplied plugin before probing the existing Steam context below.
        if (!System.IO.File.Exists(Hkmp.Util.MacGamePaths.SteamLibrary(Hkmp.Util.MacGamePaths.BundleContents)))
            return null;
#endif
        if (!SteamAPI.IsSteamRunning() || !SteamUser.BLoggedOn() || SteamUtils.GetAppID().m_AppId != 367520)
            return null;
        var id = SteamUser.GetSteamID();
        if (!id.IsValid()) return null;
        SteamNetworkingUtils.InitRelayNetworkAccess();
#if HK_MAC
        // Resolve the messaging interface before exposing lobby actions, without opening a session.
        var identity = Identity(id.m_SteamID);
        SteamNetworkingMessages.GetSessionConnectionInfo(ref identity, out _, out _);
#endif
        return new SteamworksPlatform(id.m_SteamID);
    }

    private static SteamNetworkingIdentity Identity(ulong peer) {
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID(new CSteamID(peer));
        return identity;
    }

    public void Send(ulong peer, byte[] buffer, int offset, int length, bool reliable) {
        if (length > SteamFrame.MaxSize) {
            return;
        }
        lock (_sendLock) {
            if (_disposed) {
                return;
            }
            Marshal.Copy(buffer, offset, _sendBuffer, length);
            try {
                var identity = Identity(peer);
                var flags = reliable ? Steamworks.Constants.k_nSteamNetworkingSend_ReliableNoNagle
                    : Steamworks.Constants.k_nSteamNetworkingSend_UnreliableNoNagle;
                // Only the explicit stream opener can resume a previously broken native link.
                if (length == SteamFrame.Header) flags |= Steamworks.Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;
                _channels.Add(peer);
                var result = SteamNetworkingMessages.SendMessageToUser(ref identity, _sendBuffer, (uint) length, flags, Channel);
                if (result != EResult.k_EResultOK && !_failed.Contains(peer)) {
                    SteamSession.Trace($"sendError={(int) result}");
                    _failed.Add(peer);
                }
            } catch (InvalidOperationException) {
                if (!_failed.Contains(peer)) {
                    SteamSession.Trace("sendError=-1");
                    _failed.Add(peer);
                }
            }
        }
    }

    // Sample only mod channels. Never log identity, addresses, POP names or native debug strings.
    private void SampleRoute() {
        var now = Environment.TickCount;
        if (unchecked((uint) (now - _lastSample)) < 3000) return;
        _lastSample = now;
        Timing.Link = null;
        ulong[] peers;
        lock (_sendLock) {
            if (_channels.Count == 0) return;
            peers = new ulong[_channels.Count];
            _channels.CopyTo(peers);
        }
        SteamSession.Trace(Timing.Sample());
        foreach (var peer in peers) {
            var identity = Identity(peer);
            try {
                if (!InLobby(peer)) {
                    lock (_sendLock) _channels.Remove(peer);
                    SteamNetworkingMessages.CloseChannelWithUser(ref identity, Channel);
                    continue;
                }
                var state = SteamNetworkingMessages.GetSessionConnectionInfo(ref identity, out var info, out var stats);
                var connected = state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected;
                var route = !connected ? "unknown" :
                    (info.m_nFlags & Steamworks.Constants.k_nSteamNetworkConnectionInfoFlags_Relayed) != 0 ? "relay" :
                    (info.m_nFlags & Steamworks.Constants.k_nSteamNetworkConnectionInfoFlags_LoopbackBuffers) != 0 ? "local" : "direct";
                SteamSession.Trace($"route={route} state={(int) state} ping={(connected ? stats.m_nPing : -1)} rx={_received}");
                if (!connected) continue;
                long queueUs = stats.m_usecQueueTime.m_SteamNetworkingMicroseconds;
                if (peers.Length == 1 && stats.m_nPing >= 0 && queueUs >= 0)
                    Timing.Link = (route, stats.m_nPing, queueUs / 1000);
                var relay = SteamNetworkingUtils.GetRelayNetworkStatus(out _);
                SteamSession.Trace($"link sdr={(int) relay} local={Quality(stats.m_flConnectionQualityLocal)} " +
                    $"remote={Quality(stats.m_flConnectionQualityRemote)} txP={(int) stats.m_flOutPacketsPerSec} " +
                    $"rxP={(int) stats.m_flInPacketsPerSec} txB={(int) stats.m_flOutBytesPerSec} rxB={(int) stats.m_flInBytesPerSec} " +
                    $"pending={stats.m_cbPendingReliable + stats.m_cbPendingUnreliable} unacked={stats.m_cbSentUnackedReliable} " +
                    $"queueUs={queueUs}");
            } catch (Exception error) when (error is InvalidOperationException or EntryPointNotFoundException) {
                SteamSession.Trace("route-unavailable");
            }
        }
    }

    private static int Quality(float quality) => quality < 0 ? -1 : (int) System.Math.Round(quality * 10000);

    public int Receive(byte[] buffer, out ulong from) {
        from = 0;
        SampleRoute();
        lock (_sendLock) {
            if (_failed.Count != 0) {
                from = _failed[0];
                _failed.RemoveAt(0);
                return 0;
            }
        }
        lock (_receiveLock) {
            for (var skipped = 0; !_disposed && skipped < ReceiveBatchSize; skipped++) {
                if (_batchIndex >= _batchCount) {
                    _batchIndex = 0;
                    _batchCount = SteamNetworkingMessages.ReceiveMessagesOnChannel(Channel, _messages, ReceiveBatchSize);
                    if (_batchCount <= 0) {
                        _batchCount = 0;
                        return -1;
                    }
                }
                var pointer = _messages[_batchIndex++];
                try {
                    var message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(pointer);
                    var length = message.m_cbSize;
                    if (length <= 0 || length > buffer.Length) {
                        continue;
                    }
                    from = message.m_identityPeer.GetSteamID().m_SteamID;
                    Marshal.Copy(message.m_pData, buffer, 0, length);
                    _received++;
                    Timing.Receive(SteamNetworkingUtils.GetLocalTimestamp().m_SteamNetworkingMicroseconds -
                        message.m_usecTimeReceived.m_SteamNetworkingMicroseconds, _batchCount, length == SteamFrame.MaxSize);
                    return length;
                } finally {
                    SteamNetworkingMessage_t.Release(pointer);
                }
            }
        }
        return -1;
    }

    private void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t request) {
        var identity = request.m_identityRemote;
        var peer = identity.GetSteamID().m_SteamID;
        if (Online && Lobby != 0 && InLobby(peer) && (Owner == LocalId || Owner == peer) &&
            SteamNetworkingMessages.AcceptSessionWithUser(ref identity)) {
            lock (_sendLock) _channels.Add(peer);
        }
    }

    public bool InLobby(ulong peer) {
        if (Lobby == 0) {
            return false;
        }
        var lobby = new CSteamID(Lobby);
        var count = SteamMatchmaking.GetNumLobbyMembers(lobby);
        for (var i = 0; i < count; i++) {
            if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i).m_SteamID == peer) {
                return true;
            }
        }
        return false;
    }

    public void CreateLobby(bool friendsCanJoin, Action<ulong> done) {
        LeaveLobby();
        _onCreated = done;
        var type = friendsCanJoin ? ELobbyType.k_ELobbyTypeFriendsOnly : ELobbyType.k_ELobbyTypePrivate;
        _lobbyCreated.Set(SteamMatchmaking.CreateLobby(type, SessionPopulation.Capacity));
    }

    private void OnLobbyCreated(LobbyCreated_t result, bool ioFailure) {
        var done = _onCreated;
        _onCreated = null;
        if (ioFailure || result.m_eResult != EResult.k_EResultOK) {
            done?.Invoke(0);
            return;
        }
        Lobby = result.m_ulSteamIDLobby;
        if (!SteamMatchmaking.SetLobbyData(new CSteamID(Lobby), Origin, LocalId.ToString()) ||
            !SteamMatchmaking.SetLobbyData(new CSteamID(Lobby), LegacyOrigin, LocalId.ToString()))
            LeaveLobby();
        done?.Invoke(Lobby);
    }

    public void JoinLobby(ulong lobby, Action<LobbyJoinResult> done) {
        LeaveLobby();
        _onEntered = done;
        _lobbyEntered.Set(SteamMatchmaking.JoinLobby(new CSteamID(lobby)));
    }

    private void OnLobbyEntered(LobbyEnter_t result, bool ioFailure) {
        var done = _onEntered;
        _onEntered = null;
        var response = ioFailure ? 0u : result.m_EChatRoomEnterResponse;
        var outcome = response switch {
            1 => LobbyJoinResult.Ok,
            2 => LobbyJoinResult.Gone,
            3 => LobbyJoinResult.NotAllowed,
            4 => LobbyJoinResult.Full,
            _ => LobbyJoinResult.Failed
        };
        if (outcome == LobbyJoinResult.Ok) {
            Lobby = result.m_ulSteamIDLobby;
        }
        done?.Invoke(outcome);
    }

    public void LeaveLobby() {
        if (Lobby == 0) return;
        lock (_sendLock) {
            foreach (var peer in _channels) {
                var identity = Identity(peer);
                try {
                    SteamNetworkingMessages.CloseChannelWithUser(ref identity, Channel);
                } catch (InvalidOperationException) {
                    break;
                }
            }
            _channels.Clear();
            _failed.Clear();
        }
        var current = Lobby;
        lock (_receiveLock) {
            while (_batchIndex < _batchCount) SteamNetworkingMessage_t.Release(_messages[_batchIndex++]);
        }
        Lobby = 0;
        _received = 0;
        Timing = new SteamTiming();
        try {
            SteamMatchmaking.LeaveLobby(new CSteamID(current));
        } catch (InvalidOperationException) {
            // Steam may already be down.
        }
    }

    // HKMultiplayerMOD SteamworksPlatform.SetPresence (MIT), status only.
    public void SetPartyStatus(string text) {
        if (Online) SteamFriends.SetRichPresence("status", text ?? string.Empty);
    }

    public void OpenInviteDialog() {
        if (Lobby != 0) {
            SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(Lobby));
        }
    }

    public void Dispose() {
        lock (_sendLock) {
            lock (_receiveLock) {
                if (_disposed) {
                    return;
                }
                _disposed = true;
                for (var i = _batchIndex; i < _batchCount; i++) {
                    SteamNetworkingMessage_t.Release(_messages[i]);
                    _messages[i] = IntPtr.Zero;
                }
                _batchIndex = 0;
                _batchCount = 0;
                Marshal.FreeHGlobal(_sendBuffer);
            }
        }
        LeaveLobby();
        _sessionRequest.Dispose();
        _joinRequested.Dispose();
        _lobbyCreated.Dispose();
        _lobbyEntered.Dispose();
    }
}
