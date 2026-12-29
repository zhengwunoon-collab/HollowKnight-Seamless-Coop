// Adapted from SSMP a6602afa, Extremelyd1, LGPL-2.1-or-later. See THIRD_PARTY.md.
#nullable enable
using System;
using Hkmp.Logging;

namespace Hkmp.Networking.Transport;

internal class SteamLoopbackChannel {
    private static readonly object Lock = new();
    private static SteamLoopbackChannel? _instance;
    private SteamEncryptedTransportServer? _server;
    private SteamEncryptedTransport? _client;
    private bool _opening;

    private SteamLoopbackChannel() {
    }

    public static SteamLoopbackChannel GetOrCreate() {
        lock (Lock) {
            return _instance ??= new SteamLoopbackChannel();
        }
    }

    public static void ReleaseIfEmpty() {
        lock (Lock) {
            if (_instance?._server == null && _instance?._client == null) {
                _instance = null;
            }
        }
    }

    public void RegisterServer(SteamEncryptedTransportServer server) {
        lock (Lock) {
            _server = server;
        }
    }

    public void UnregisterServer() {
        lock (Lock) {
            _server = null;
        }
    }

    public void RegisterClient(SteamEncryptedTransport client) {
        lock (Lock) {
            _client = client;
            _opening = true;
        }
    }

    public void UnregisterClient(SteamEncryptedTransport client) {
        lock (Lock) {
            if (_client != client) return;
            _client = null;
            _opening = false;
        }
    }

    public void SendToServer(SteamEncryptedTransport client, byte[] data, int offset, int length) {
        SteamEncryptedTransportServer? srv;
        bool opening;
        lock (Lock) {
            if (_client != client) return;
            srv = _server;
            opening = _opening;
            if (srv != null) _opening = false;
        }
        if (srv == null) {
            Logger.Debug("Steam Loopback: Server not registered, dropping packet");
            return;
        }
        var copy = new byte[length];
        try {
            Array.Copy(data, offset, copy, 0, length);
            srv.ReceiveLoopbackPacket(copy, length, opening);
        } catch (Exception e) {
            Logger.Error($"Steam Loopback: Error sending to server: {e}");
        }
    }

    public void SendToClient(byte[] data, int offset, int length) {
        SteamEncryptedTransport? client;
        lock (Lock) {
            client = _client;
        }
        if (client == null) {
            Logger.Debug("Steam Loopback: Client not registered, dropping packet");
            return;
        }
        var copy = new byte[length];
        try {
            Array.Copy(data, offset, copy, 0, length);
            client.ReceiveLoopbackPacket(copy, length);
        } catch (Exception e) {
            Logger.Error($"Steam Loopback: Error sending to client: {e}");
        }
    }
}
