// Adapted from HKMultiplayerMOD 999e9563, Yesid Robayo, MIT. See THIRD_PARTY.md.
using System;
using System.Runtime.CompilerServices;

namespace Hkmp.Networking.Transport;

internal enum LobbyJoinResult {
    Ok,
    Gone,
    NotAllowed,
    Full,
    Failed
}

internal interface ISteamProfile {
    string Nickname { get; }
    bool Overlay { get; }
}

internal interface IPartyPresence {
    void SetPartyStatus(string text);
}

internal interface ISteamPlatform : IDisposable {
    ulong LocalId { get; }
    ulong Lobby { get; }
    ulong Owner { get; }
    bool Online { get; }
    bool InLobby(ulong peer);
    event Action<ulong, ulong> JoinRequested;
    void CreateLobby(bool friendsCanJoin, Action<ulong> done);
    void JoinLobby(ulong lobby, Action<LobbyJoinResult> done);
    void LeaveLobby();
    void OpenInviteDialog();
    void Send(ulong peer, byte[] data, int offset, int length, bool reliable);
    int Receive(byte[] buffer, out ulong from);
}

internal static class SteamLink {
    // Keep Steam types out of the load path on machines without the game's Steam binding.
    internal static ISteamPlatform TryReal() {
        try {
            return CreateReal();
        } catch (Exception error) {
            Hkmp.Logging.Logger.Debug($"Steam transport unavailable ({error.GetType().Name}). Direct IP remains available.");
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ISteamPlatform CreateReal() => SteamworksPlatform.TryCreate();
}
