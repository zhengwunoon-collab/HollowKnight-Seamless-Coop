using System;
using System.Collections.Generic;
using System.Globalization;
using Hkmp.Util;

namespace Hkmp;

// Keep the existing human-readable v25 messages on the wire. Only their
// recipient chooses the display language. The dedicated process needs no Unity.
internal static class SystemText {
    private static readonly Dictionary<string, string[]> Templates =
        FileUtil.LoadObjectFromEmbeddedJson<Dictionary<string, string[]>>("Hkmp.Resource.system-messages.json");

    private static readonly Dictionary<string, string> Legacy = LegacyMessages();

    private static Dictionary<string, string> LegacyMessages() {
        var messages = FileUtil.LoadObjectFromEmbeddedJson<Dictionary<string, string>>("Hkmp.Resource.admission.json");
        foreach (var name in new[] { "campaign-member", "key-capability", "loot-capability", "shade-capability" }) {
            messages[name] = FileUtil.LoadObjectFromEmbeddedJson<string>($"Hkmp.Resource.{name}-message.json");
        }
        var result = new Dictionary<string, string>();
        foreach (var pair in messages) result.Add(pair.Value, pair.Key);
        return result;
    }

    internal static string Wire(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Templates[key][0], args);

    internal static bool RequiresUpdate(string message) =>
        message != null && Legacy.TryGetValue(message, out var key) &&
        key is "key-capability" or "loot-capability" or "shade-capability";

    internal static string Display(string text, int language) {
        if (string.IsNullOrEmpty(text) || text[0] == '[') return text;
        if (Legacy.TryGetValue(text, out var key)) return Pick(Templates["legacy." + key], language);
        if (language == 0) return text;
        foreach (var entry in Templates.Values) {
            var template = entry[0];
            if (template == text) return Pick(entry, language);
            var first = template.IndexOf("{0}", StringComparison.Ordinal);
            if (first < 0 || text.Length < first || string.CompareOrdinal(text, 0, template, 0, first) != 0) continue;
            if (first == 0 && text[0] != '/') continue;
            var second = template.IndexOf("{1}", StringComparison.Ordinal);
            var tail = template.Substring((second < 0 ? first : second) + 3);
            var end = text.Length - tail.Length;
            if (end < first || !text.EndsWith(tail, StringComparison.Ordinal)) continue;
            string right = null;
            if (second >= 0) {
                var delimiter = template.Substring(first + 3, second - first - 3);
                var split = text.IndexOf(delimiter, first, end - first, StringComparison.Ordinal);
                if (split < 0) continue;
                right = text.Substring(split + delimiter.Length, end - split - delimiter.Length);
                end = split;
            }
            return string.Format(Pick(entry, language), text.Substring(first, end - first), right);
        }
        return text;
    }

    internal static string Pick(string[] entries, int language) =>
        language >= 0 && language < entries.Length && !string.IsNullOrEmpty(entries[language])
            ? entries[language] : entries[0];
}
