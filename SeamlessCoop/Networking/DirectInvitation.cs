using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Hkmp.Networking;

// Local clipboard format only. Admission still uses the existing encrypted room-code check.
internal static class DirectInvitation {
    private const string Prefix = "HK1";
    internal const string DefaultPort = "26950";

    internal static bool ValidHost(string host) {
        // The current DTLS socket binds IPv4. Reject URI paths, credentials, markup,
        // shorthand/octal IPv4 and numeric hosts that can resolve unexpectedly.
        if (string.IsNullOrEmpty(host) || host.Length > 253) return false;
        if (IPAddress.TryParse(host, out var ip))
            return ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() == host &&
                   ip.GetAddressBytes()[0] is > 0 and < 224;
        var dns = false;
        foreach (var part in host.TrimEndOnce().Split('.')) {
            if (part.Length is 0 or > 63 || part[0] == '-' || part[part.Length - 1] == '-') return false;
            foreach (var c in part) {
                if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') dns = true;
                else if (c != '-' && (c < '0' || c > '9')) return false;
            }
        }
        return dns;
    }

    private static string TrimEndOnce(this string host) =>
        host.EndsWith(".", StringComparison.Ordinal) ? host.Substring(0, host.Length - 1) : host;

    internal static bool ValidPort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
        text.Length <= 5 && port is > 0 and <= 65535;

    internal static string Format(string address, int port, string code) =>
        FormattableString.Invariant($"{Prefix}|{address}|{port}|{RoomCode.Normalize(code)}");

    internal static bool Parse(string text, out string address, out int port, out string code) {
        address = code = null;
        port = 0;
        if (text == null || text.Length > 290) return false;
        var fields = text.Trim().Split('|');
        if (fields.Length != 4 || fields[0] != Prefix || !ValidHost(fields[1]) ||
            !ValidPort(fields[2], out port) || !RoomCode.IsValid(fields[3])) return false;
        address = fields[1];
        code = fields[3];
        return true;
    }

    internal static bool Mapping(string text, out string address, out int port) {
        address = null;
        port = 0;
        if (text == null || text.Length > 270) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length != 2 || !ValidHost(parts[0]) || !ValidPort(parts[1], out port)) return false;
        address = parts[0];
        return true;
    }

    internal static List<(string Name, string Address)> Adapters() {
        var result = new List<(string, string)>();
        try {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces()) {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try {
                    foreach (var local in adapter.GetIPProperties().UnicastAddresses) {
                        if (local.Address.AddressFamily != AddressFamily.InterNetwork ||
                            IPAddress.IsLoopback(local.Address) || !ValidHost(local.Address.ToString())) continue;
                        var name = adapter.Name;
                        foreach (var brand in new[] { "Radmin", "ZeroTier", "Tailscale" }) {
                            if (adapter.Description.IndexOf(brand, StringComparison.OrdinalIgnoreCase) >= 0 &&
                                name.IndexOf(brand, StringComparison.OrdinalIgnoreCase) < 0) name = brand + " " + name;
                        }
                        name = name.Replace('<', '(').Replace('>', ')').Replace('\n', ' ').Replace('\r', ' ');
                        result.Add((name.Length > 38 ? name.Substring(0, 37) + "…" : name, local.Address.ToString()));
                    }
                } catch (NetworkInformationException) { /* adapter disappeared */ }
            }
        } catch (Exception e) when (e is NetworkInformationException or SocketException or
                                     NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException) {
            // A sandboxed host can still enter its advertised endpoint manually.
        }
        return result;
    }
}
