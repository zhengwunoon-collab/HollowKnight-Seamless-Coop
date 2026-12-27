using System;
using System.Globalization;
using System.IO;

namespace SeamlessCoop.Setup;

// Setup and the optional log filter run outside Unity. The game always uses
// its own language. Remember only explicit choices, outside any save profile.
internal static class PlayerLanguage {
    internal static readonly string[] Codes = { "EN", "ZH", "ES", "DE", "FR", "IT", "JA", "KO", "PT", "RU", "ZH_TW" };
    private static string Preference => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SeamlessCoopSteam", "setup-language.txt");

    internal static int Detect(CultureInfo culture) {
        var tag = culture.Name.ToUpperInvariant();
        if (tag.StartsWith("ZH-", StringComparison.Ordinal) &&
            (tag.Contains("HANT") || tag.EndsWith("-TW") || tag.EndsWith("-HK") || tag.EndsWith("-MO") || tag == "ZH-CHT"))
            return Array.IndexOf(Codes, "ZH_TW");
        return Math.Max(0, Array.IndexOf(Codes, culture.TwoLetterISOLanguageName.ToUpperInvariant()));
    }

    internal static int Load(string path = null) {
        try {
            var file = new FileInfo(path ?? Preference);
            if (file.Exists && file.Length <= 16) {
                var index = Array.IndexOf(Codes, File.ReadAllText(file.FullName).Trim());
                if (index >= 0) return index;
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return Detect(CultureInfo.CurrentUICulture);
    }

    internal static void Save(int index, string path = null) {
        if (index < 0 || index >= Codes.Length) return;
        try {
            path ??= Preference;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, Codes[index]);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
