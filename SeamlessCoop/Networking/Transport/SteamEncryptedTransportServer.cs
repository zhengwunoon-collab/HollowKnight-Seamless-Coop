// Adapted from SSMP a6602afa, Extremelyd1, LGPL-2.1-or-later. See THIRD_PARTY.md.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Hkmp.Networking.Transport;

internal sealed class SteamEncryptedTransportServer : IEncryptedTransportServer {
    private readonly ISteamPlatform _platform;
    private readonly ulong _lobby;
    private readonly ConcurrentDictionary<ulong, SteamEncryptedTransportClient> _clients = new();
    // Retire stream identifiers for the lobby lifetime, including across quick rejoins.
    private readonly HashSet<(ulong, Guid)> _opened = new();
    private SteamLoopbackChannel _cachedLoopbackChannel;
    private volatile bool _isRunning;

    public event Action<IEncryptedTransportClient> ClientConnectedEvent;
    internal event Action<SteamEncryptedTransportClient> PeerLeft;

    internal SteamEncryptedTransportServer(ISteamPlatform platform) {
        _platform = platform;
        _lobby = platform.Lobby;
    }

    public void Start(int port) {
        if (_isRunning || _lobby == 0 || _platform.Owner != _platform.LocalId) throw new InvalidOperationException();
        _cachedLoopbackChannel = SteamLoopbackChannel.GetOrCreate();
        _cachedLoopbackChannel.RegisterServer(this);
        _isRunning = true;
    }

    public void Stop() {
        if (!_isRunning) return;
        _isRunning = false;
        _cachedLoopbackChannel.UnregisterServer();
        SteamLoopbackChannel.ReleaseIfEmpty();
        foreach (var peer in _clients.Values) peer.Active = false;
        _clients.Clear();
        _opened.Clear();
    }

    public void DisconnectClient(IEncryptedTransportClient client) {
        if (client is not SteamEncryptedTransportClient peer) return;
        peer.Active = false;
        ((ICollection<KeyValuePair<ulong, SteamEncryptedTransportClient>>) _clients)
            .Remove(new KeyValuePair<ulong, SteamEncryptedTransportClient>(peer.SteamId, peer));
    }

    private SteamEncryptedTransportClient Add(ulong peer, Guid connection) {
        var client = new SteamEncryptedTransportClient(_platform, peer, connection);
        if (!_clients.TryAdd(peer, client)) return null;
        ClientConnectedEvent?.Invoke(client);
        return client;
    }

    internal void Receive(ulong peer, byte[] data, int length) {
        if (!_isRunning || peer == 0 || peer == _platform.LocalId ||
            !SteamFrame.Read(data, length, _lobby, out var connection) || !_platform.InLobby(peer)) return;
        if (length == SteamFrame.Header) {
            if (!_clients.ContainsKey(peer) && _opened.Count < ushort.MaxValue &&
                _opened.Add((peer, connection))) Add(peer, connection);
            return;
        }
        if (!_clients.TryGetValue(peer, out var client) || connection != client.Connection || !client.Active) {
            (_platform as ISteamTiming)?.Timing?.StaleStream();
            return;
        }
        client.Timing?.Routed(client.Writer.Slot);
        var packet = data.AsSpan(SteamFrame.Header, length - SteamFrame.Header).ToArray();
        client.RaiseDataReceived(packet, packet.Length);
    }

    internal void Fail(ulong peer) {
        if (!_clients.TryGetValue(peer, out var client) || !client.Active) return;
        client.Active = false;
        // The final StopUpdates tick must not retry a retired stream.
        if (client.Writer != null) client.Writer.Failed = true;
        PeerLeft?.Invoke(client);
    }

    internal void ReapDepartures() {
        foreach (var peer in _clients.Values) {
            if (peer.Overflow || peer.Writer?.Failed == true ||
                peer.SteamId != _platform.LocalId && !_platform.InLobby(peer.SteamId))
                Fail(peer.SteamId);
        }
    }

    public void ReceiveLoopbackPacket(byte[] data, int length, bool opening) {
        if (!_isRunning) return;
        var steamId = _platform.LocalId;
        // Like a remote stream, only an explicit connect may open a peer.
        // Late heartbeats after retirement must not start a new login timer.
        if (!_clients.TryGetValue(steamId, out var client) && opening) client = Add(steamId, Guid.Empty);
        client?.RaiseDataReceived(data, length);
    }
}
