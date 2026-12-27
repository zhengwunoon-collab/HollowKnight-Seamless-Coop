using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using SeamlessCoop.Setup;

namespace Hkmp.Networking.Packet.Data;

// Optional v25 login metadata only. Never an admission condition, update offer or URL.
internal static class PeerRelease {
    internal const ushort Index = ushort.MaxValue - 17;
    internal static readonly string Local = typeof(PeerRelease).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
    private static readonly Regex Product = new(
        @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-rc\.(0|[1-9][0-9]*))?\z");
    internal static readonly byte[] Offer = Valid(Local) ? Encoding.ASCII.GetBytes(Local) : null;

    // A capable host echoes this field even when nobody has a newer build.
    // No echo tells us nothing about the exact version. Advertise only our own.
    internal static bool LegacyHost(ServerInfo reply, bool hosting, bool retrying) =>
        !hosting && !retrying && Offer != null && reply.FullSynchronisation &&
        reply.PlayerInfo.Count > 0 && !reply.CurrentSave.SaveData.ContainsKey(Index);

    private static bool Valid(string value) => value is { Length: <= 32 } && Product.IsMatch(value);

    internal static string Read(byte[] bytes) {
        if (bytes == null || bytes.Length is < 5 or > 32) return null;
        var product = Encoding.ASCII.GetString(bytes);
        return Valid(product) ? product : null;
    }

    internal static bool Newer(string candidate, string current, bool preview = true) =>
        Valid(candidate) && Valid(current) && (preview || !candidate.Contains("-rc.")) &&
        ReleaseVersion.Compare(candidate, current) > 0;
}
