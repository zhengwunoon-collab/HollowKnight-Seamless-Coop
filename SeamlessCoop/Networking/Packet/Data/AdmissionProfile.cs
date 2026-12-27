using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Hkmp.Game.Settings;
using Hkmp.Util;

namespace Hkmp.Networking.Packet.Data;

/// <summary>Full Sync login only. Leave the room suffix intact for the v25 parser.</summary>
internal sealed record AdmissionProfile(byte[] Game, byte[] Mod, byte[] Content, byte Rules) {
    private const ushort Marker = 0x3501;
    // Same length and v25 suffix. Older readers fail closed on automatic attempts.
    private const ushort RetryMarker = 0x3502;
    internal bool Automatic { get; private init; }
    // Preserve v25 wire reasons, including older per-feature refusals. Present the remedy locally.
    internal static string CompatibilityLabel(string message, bool updates) {
        if (message == Messages["game"]) return "gameMismatch";
        if (message == Messages["version"] || message == Messages["content"] || message == Messages["rules"] ||
            message == Messages["capabilities"] || message == RoomStamp.ProtocolMismatch ||
            message == RoomStamp.HornetLifecycleMismatch || message == SystemText.Wire("retryFeature") ||
            message == SystemText.Wire("scaleFeature") || message == SystemText.Wire("bossFeature") ||
            message == SystemText.Wire("reviveFeature") || message == SystemText.Wire("hornetFeature") ||
            message == SystemText.Wire("flightFeature") || SystemText.RequiresUpdate(message))
            return updates ? "updatePath" : "sameMod";
        return null;
    }
    internal static string Removed => Messages["removed"];
    private const int Size = 2 + 3 * 32 + 1;
    // Bump for incompatible gameplay semantics, never for a host preference or optional offer.
    // H29. Older builds could pay out a second, private copy of a summoned Shade.
    // Rule 3: a legacy host can enable global player damage on just one side.
    // Rule 4: population frames can carry a Boss increment, and stun snapshots
    // project fractional multipliers. Older clients would read a false headcount.
    // Rules 5 separate challenge instances and split shared bindings from
    // private no-hit data. A rule-4 peer could bypass both and story votes.
    private const byte SupportedRules = 5;
    private static readonly Dictionary<string, string> Messages =
        FileUtil.LoadObjectFromEmbeddedJson<Dictionary<string, string>>("Hkmp.Resource.admission.json");

    // Dedicated server targets the reference game. In-game peers also check the loaded assembly.
    internal static readonly AdmissionProfile Local =
        new(Hash(Constants.GAME_VERSION), Hash(Version.String), Manifest(), SupportedRules);

    internal static bool SupportedGame { get; set; } = true;
    internal static string HostOnly => Messages["hostOnly"];
    internal static string UnknownCommand => Messages["unknownCommand"];

    private static byte[] Hash(string value) {
        using var sha = SHA256.Create();
        return sha.ComputeHash(Encoding.UTF8.GetBytes(value));
    }

    private static byte[] Manifest() {
        // ServerSettingsUpdate serializes these properties in reflection order.
        var manifest = new StringBuilder();
        foreach (var property in typeof(ServerSettings).GetProperties())
            manifest.Append(property.Name).Append('=').Append(property.PropertyType.Name).Append(';');

        foreach (var name in new[] {
                     "entity-registry", "ordinary-spawns", "action-registry", "fixed-loot",
                     "save-data", "save-data-godseeker", "string-data"
                 }) {
            using var reader = new StreamReader(typeof(AdmissionProfile).Assembly
                .GetManifestResourceStream($"Hkmp.Resource.{name}.json"));
            manifest.Append(name).Append('=').Append(reader.ReadToEnd().Replace("\r\n", "\n")).Append('\0');
        }
        return Hash(manifest.ToString());
    }

    // Only the application login inside DTLS carries a credential. Keep the v25 suffix and read old
    // offers without a credential so the host can return the specific compatibility failure.
    internal static void WriteLogin(Packet packet, string gameCode) => WriteGuest(packet, gameCode, false);

    internal static void WriteGuest(Packet packet, string gameCode, bool automatic) {
        var normalized = RoomCode.Normalize(gameCode);
        if (RoomCode.IsValid(normalized)) packet.Write(Encoding.ASCII.GetBytes(normalized));
        Local.WriteProfile(packet, automatic ? RetryMarker : Marker);
    }

    internal static void ReadLogin(Packet packet, ClientInfo hello) {
        var remaining = packet.Remaining - RoomCode.Length - Size;
        if (remaining is >= 1 and <= 3) hello.GameCode = packet.ReadBytes(RoomCode.Length);
        hello.Admission = Read(packet);
    }

    internal static string CheckJoin(ClientInfo hello, bool fullSync, string sessionCode, bool authorizedLobby) {
        var supplied = hello.GameCode;
        hello.GameCode = null;
        if (fullSync && Mismatch(hello.Admission) is string mismatch) return mismatch;
        if (authorizedLobby) return null;
        if (supplied == null) return Messages["missingCode"];
        var expected = RoomCode.Normalize(sessionCode);
        if (!RoomCode.IsValid(expected) ||
            !CryptographicOperations.FixedTimeEquals(supplied, Encoding.ASCII.GetBytes(expected)))
            return Messages["incorrectCode"];
        return null;
    }

    internal void Write(Packet packet) => WriteProfile(packet, Marker);

    private void WriteProfile(Packet packet, ushort marker) {
        packet.Write(marker);
        packet.Write(SupportedGame ? Game : new byte[32]);
        packet.Write(Mod);
        packet.Write(Content);
        packet.Write(Rules);
    }

    internal static AdmissionProfile Read(Packet packet) {
        if (packet.Remaining < Size + 1 || packet.Remaining > Size + 3) return null;
        var marker = packet.ReadUShort();
        if (marker is not (Marker or RetryMarker)) return null;
        return new AdmissionProfile(packet.ReadBytes(32), packet.ReadBytes(32), packet.ReadBytes(32), packet.ReadByte()) {
            Automatic = marker == RetryMarker
        };
    }

    // Adapted from GameSession.ApproveConnection (HKMultiplayerMOD 999e9563, MIT, Yesid Robayo).
    internal static string Mismatch(AdmissionProfile remote) {
        if (remote == null || !Local.Mod.SequenceEqual(remote.Mod)) return Messages["version"];
        if (!SupportedGame || !Local.Game.SequenceEqual(remote.Game)) return Messages["game"];
        if (!Local.Content.SequenceEqual(remote.Content)) return Messages["content"];
        if (remote.Rules != SupportedRules) return Messages["rules"];
        return null;
    }

    internal static string CheckReply(ServerInfo reply) {
        if (!reply.SupportsRoomProtocol) return RoomStamp.ProtocolMismatch;
        if (!reply.HornetLifecycle) return RoomStamp.HornetLifecycleMismatch;
        if (!reply.BossParticipants || !reply.BossRetry || !reply.VictoryRevival || !reply.HornetAdmission ||
            !reply.DetachedFlight || !reply.BossTargeting || reply.Population == null) return Messages["capabilities"];
        return Mismatch(reply.Admission);
    }
}
