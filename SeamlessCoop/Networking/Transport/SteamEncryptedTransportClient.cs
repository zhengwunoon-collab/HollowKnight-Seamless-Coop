// Adapted from SSMP a6602afa, Extremelyd1, LGPL-2.1-or-later. See THIRD_PARTY.md.
using System;
using System.Net;

namespace Hkmp.Networking.Transport;

internal sealed class SteamEncryptedTransportClient : IReliableTransportClient {
    private readonly ISteamPlatform _platform;
    private readonly ulong _lobby;
    internal readonly Guid Connection;
    internal SteamWriter Writer { get; }
    internal volatile bool Active = true;
    internal volatile bool Overflow;
    internal int Queued;
    public ulong SteamId { get; }

    public string ToDisplayString() => "SteamP2P";
    public string GetUniqueIdentifier() => SteamId.ToString();
    public IPEndPoint EndPoint => null;
    internal SteamTiming Timing => SteamId == _platform.LocalId ? null : (_platform as ISteamTiming)?.Timing;
    public bool RequiresReliability => false;
    public bool RequiresSequencing => true;
    public event Action<byte[], int> DataReceivedEvent;

    internal SteamEncryptedTransportClient(ISteamPlatform platform, ulong steamId, Guid connection) {
        _platform = platform;
        _lobby = platform.Lobby;
        SteamId = steamId;
        Connection = connection;
        if (steamId != platform.LocalId) Writer = new SteamWriter(platform, steamId);
    }

    public void Send(byte[] buffer, int offset, int length) => SendInternal(buffer, offset, length, false);
    public void SendReliable(byte[] buffer, int offset, int length) => SendInternal(buffer, offset, length, true);

    private void SendInternal(byte[] buffer, int offset, int length, bool reliable) {
        if (!Active) return;
        if (SteamId == _platform.LocalId) {
            SteamLoopbackChannel.GetOrCreate().SendToClient(buffer, offset, length);
            return;
        }
        Writer.Send(SteamFrame.Encode(_lobby, Connection, buffer, offset, length), reliable);
    }

    internal void RaiseDataReceived(byte[] data, int length) {
        if (Active) DataReceivedEvent?.Invoke(data, length);
    }
}
