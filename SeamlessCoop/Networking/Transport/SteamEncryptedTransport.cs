// Adapted from SSMP a6602afa, Extremelyd1, LGPL-2.1-or-later. See THIRD_PARTY.md.
using System;
using System.Collections.Concurrent;
using System.IO;

namespace Hkmp.Networking.Transport;

internal sealed class SteamEncryptedTransport : IReliableTransport {
    private readonly ISteamPlatform _platform;
    private readonly ConcurrentQueue<byte[]> _incoming = new();
    private readonly ulong _remoteSteamId;
    private readonly ulong _lobby;
    internal SteamWriter Writer { get; }
    private readonly Guid _connection = Guid.NewGuid();
    private SteamLoopbackChannel _cachedLoopbackChannel;
    private volatile bool _isConnected;
    internal volatile bool Overflow;

    public event Action<byte[], int> DataReceivedEvent;
    internal SteamTiming Timing => _remoteSteamId == _platform.LocalId ? null : (_platform as ISteamTiming)?.Timing;
    public bool RequiresReliability => false;
    public bool RequiresSequencing => true;
    public int MaxPacketSize => 1200;

    internal SteamEncryptedTransport(ISteamPlatform platform, ulong owner) {
        _platform = platform;
        _remoteSteamId = owner;
        _lobby = platform.Lobby;
        if (owner != platform.LocalId) Writer = new SteamWriter(platform, owner);
    }

    public void Connect(string address, int port) {
        if (_isConnected || _lobby == 0 || _remoteSteamId == 0) throw new IOException();
        _isConnected = true;
        if (_remoteSteamId == _platform.LocalId) {
            _cachedLoopbackChannel = SteamLoopbackChannel.GetOrCreate();
            _cachedLoopbackChannel.RegisterClient(this);
            SteamSession.Trace("loopback");
            return;
        }
        // Only an explicit new connect can open a stream. Ordinary late frames cannot.
        SendReliable(Array.Empty<byte>(), 0, 0);
    }

    public void Send(byte[] buffer, int offset, int length) => SendInternal(buffer, offset, length, false);
    public void SendReliable(byte[] buffer, int offset, int length) => SendInternal(buffer, offset, length, true);

    private void SendInternal(byte[] buffer, int offset, int length, bool reliable) {
        if (!_isConnected) return;
        if (_cachedLoopbackChannel != null) {
            _cachedLoopbackChannel.SendToServer(this, buffer, offset, length);
            return;
        }
        Writer.Send(SteamFrame.Encode(_lobby, _connection, buffer, offset, length), reliable);
    }

    public void Disconnect() {
        _isConnected = false;
        if (Timing is { } timing) timing.Delivery = default;
        if (_cachedLoopbackChannel != null) {
            _cachedLoopbackChannel.UnregisterClient(this);
            _cachedLoopbackChannel = null;
            SteamLoopbackChannel.ReleaseIfEmpty();
        }
        while (_incoming.TryDequeue(out _)) { }
    }

    public void ReceiveLoopbackPacket(byte[] data, int length) {
        if (!_isConnected || Overflow) return;
        if (_incoming.Count >= SteamFrame.QueueLimit) Overflow = true;
        else _incoming.Enqueue(data);
    }

    // Dispatch on the game's update, never recursively from a server send lock.
    internal void Poll() {
        while (_isConnected && _incoming.TryDequeue(out var packet))
            DataReceivedEvent?.Invoke(packet, packet.Length);
    }

    internal void Receive(ulong sender, byte[] data, int length) {
        if (!_isConnected || sender != _remoteSteamId || _cachedLoopbackChannel != null ||
            !SteamFrame.Read(data, length, _lobby, out var id) || length == SteamFrame.Header) return;
        if (id != _connection) {
            Timing?.StaleStream();
            return;
        }
        if (Timing is { } timing) {
            timing.Routed();
            timing.Delivery.Delivered();
        }
        var packet = data.AsSpan(SteamFrame.Header, length - SteamFrame.Header).ToArray();
        DataReceivedEvent?.Invoke(packet, packet.Length);
    }
}
