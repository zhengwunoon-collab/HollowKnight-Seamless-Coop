using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace SeamlessCoop.Setup;

// AssemblyVersion is the plugin ABI. Compare informational product versions.
internal static class ReleaseVersion {
    private static readonly Regex VersionPattern = new(
        @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z");

    internal static string[] Parse(string value) {
        if (value == null || value.Length > 96) throw new FormatException();
        var match = VersionPattern.Match(value);
        if (!match.Success) throw new FormatException();
        var parts = value.Split('+')[0].Split(new[] { '-' }, 2);
        var extra = parts.Length == 1 ? Array.Empty<string>() : parts[1].Split('.');
        if (extra.Any(p => Numeric(p) && p.Length > 1 && p[0] == '0')) throw new FormatException();
        return parts[0].Split('.').Concat(extra).ToArray();
    }

    private static bool Numeric(string text) => text.All(c => c >= '0' && c <= '9');

    internal static int Compare(string left, string right) {
        var a = Parse(left);
        var b = Parse(right);
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++) {
            var number = Numeric(a[i]);
            if (number != Numeric(b[i])) return number ? -1 : 1;
            if (number && a[i].Length != b[i].Length) return a[i].Length.CompareTo(b[i].Length);
            var order = string.CompareOrdinal(a[i], b[i]);
            if (order != 0) return order;
        }
        if (a.Length == 3 || b.Length == 3) return b.Length.CompareTo(a.Length);
        return a.Length.CompareTo(b.Length);
    }
}
