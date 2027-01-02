using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Hkmp.Support;

// Values from the running client are typed or reduced to a closed vocabulary.
// This file and LogEvidence.cs are also compiled into the standalone tool.
internal sealed class LiveStatus {
    internal string Scene { get; set; }
    internal string Version { get; set; }
    internal string Api { get; set; }
    internal string Route { get; set; }
    internal string Progress { get; set; }
    internal bool Connected { get; set; }
    internal bool Steam { get; set; }
    internal bool Encounter { get; set; }
    internal int Ping { get; set; } = -1;
    internal int Gap { get; set; }
    internal int Ram { get; set; }
    internal int Vram { get; set; }
    internal int Protocol { get; set; }
    internal int Frame { get; set; }
    internal int WorstFrame { get; set; }
    internal long Queue { get; set; } = -1;
    internal long Sent { get; set; }
    internal long Lost { get; set; }
    internal long Bytes { get; set; }
}

internal sealed class ReportFullException : IOException { }

internal sealed class Report {
    private static readonly string[] Known = {
        "HKMP", "CustomKnight", "Satchel", "Benchwarp", "DebugMod", "PaleCourt", "ItemChanger",
        "ModCommon", "SFCore", "Vasi", "RandomizerMod", "RandomizerCore", "MagicUI", "ConnectionMetadataInjector",
        "HKMultiplayer", "HollowKnight.Mods", "AdditionalMaps", "QoL", "EnemyRandomizer", "FStats",
        "Core.FsmUtil", "MenuChanger", "MoreSaves", "ModTerminal", "HKMirror", "Osmi", "HutongGames"
    };
    private static readonly Regex Version = new(@"\A(?:0|[1-9][0-9]?)\.[0-9]{1,3}\.[0-9]{1,5}(?:-rc\.[0-9]{1,4}(?:\+private\.[A-Z](?:\.[1-9][0-9]?)?)?)?\z");
    private static readonly Regex ApiVersion = new(@"\A1\.[0-9]\.[0-9]{4,5}(?:\.0)?-[0-9]{1,4}\z");
    private const string Unity = "8f2d601f8d3c7f4d29d80ba786c0be873102bb7e6041eb03964a90b99724d90b";
    internal string Body { get; private set; }
    internal string Mod { get; private set; } = "?";
    internal string Api { get; private set; } = "?";
    internal string Route { get; private set; }
    internal int Ping { get; private set; } = -1;
    internal int Samples { get; private set; }
    internal int Exceptions { get; private set; }
    internal bool Healthy { get; private set; }
    internal bool RepairViews { get; private set; }
    internal static string Home => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "SeamlessCoopSteam");

    internal static void NoLinks(string path) {
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException();
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent) {
            try {
                if ((File.GetAttributes(dir.FullName) & FileAttributes.ReparsePoint) != 0) throw new IOException();
            } catch (FileNotFoundException) { }
              catch (DirectoryNotFoundException) { }
        }
    }

    private static bool Matches(string path, string hash) {
        if (!File.Exists(path)) return false;
        NoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 128 * 1024 * 1024) return false;
        using var sha = SHA256.Create();
        return string.Equals(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", ""), hash,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string CheckViews(string managed) {
        var path = Path.Combine(managed, ViewIndex.FileName);
        NoLinks(path);
        if (!File.Exists(path)) return "missing";
        using var file = new BinaryReader(File.OpenRead(path));
        if (file.BaseStream.Length == 0 || file.BaseStream.Length == 8 && file.ReadUInt64() is 0x3132324d or 0x3232324d)
            return "empty";
        try {
            return ViewIndex.Read(file).Keys.Any(k => k.EndsWith(".view", StringComparison.Ordinal)) ? "indexed" : "empty";
        } catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {
            return "invalid";
        }
    }

    private void Install(string game, StringBuilder output) {
        if (string.IsNullOrEmpty(game)) { output.AppendLine("game=not-located"); return; }
        NoLinks(game);
        if (Path.GetFileName(game) == "Contents") {
            var root = Path.Combine(game, "Resources", "Data", "Managed");
            NoLinks(root);
            output.AppendLine("game=macOS manual");
            foreach (var item in new[] { "Assembly-CSharp.dll", "MMHOOK_Assembly-CSharp.dll",
                         "Mods/SeamlessCoop/HKMP.dll", "Mods/SeamlessCoop/BouncyCastle.Cryptography.dll" })
                output.AppendLine("check " + Path.GetFileName(item) + "=" + File.Exists(Path.Combine(root, item)));
            output.AppendLine("check " + ViewIndex.FileName + "=" + CheckViews(root));
            return;
        }
        var managed = Path.Combine(game, @"hollow_knight_Data\Managed");
        var mods = Path.Combine(managed, "Mods");
        var receipt = Path.Combine(game, @"SeamlessCoop-Backup\installed.json");
        var unity = Matches(Path.Combine(game, "UnityPlayer.dll"), Unity);
        var steam = Path.Combine(game, @"hollow_knight_Data\Plugins\x86_64\steam_api64.dll");
        NoLinks(steam);
        NoLinks(receipt);
        NoLinks(mods);
        output.AppendLine("game=" + (unity ? "1.5.12620" : "unsupported-or-missing"));
        output.AppendLine("steam-library=" + File.Exists(steam));
        var pending = Directory.Exists(Path.Combine(game, "SeamlessCoop-Recovery"));
        output.AppendLine("recovery-pending=" + pending);
        var plan = File.Exists(receipt) && new FileInfo(receipt).Length <= 65536
            ? File.ReadAllText(receipt) : "";
        Healthy = unity && File.Exists(steam) && !pending;
        foreach (var name in new[] { "Assembly-CSharp.dll", "TeamCherry.Localization.dll", "Mono.Cecil.dll",
                     @"Mods\SeamlessCoop\HKMP.dll", @"Mods\SeamlessCoop\BouncyCastle.Cryptography.dll" }) {
            var pattern = "\"" + Regex.Escape(name.Replace(@"\", @"\\")) + "\"\\s*:\\s*\"([0-9a-fA-F]{64})\"";
            var hashes = Regex.Matches(plan, pattern);
            var file = Path.Combine(managed, name);
            var ok = hashes.Count == 1 && Matches(file, hashes[0].Groups[1].Value);
            output.AppendLine("check " + Path.GetFileName(name) + "=" + (ok ? "match" :
                !File.Exists(file) ? "missing" : hashes.Count != 1 ? "unknown" : "changed"));
            Healthy &= ok;
        }
        if (plan.Length > 0 && !pending) {
            var views = CheckViews(managed);
            output.AppendLine("check " + ViewIndex.FileName + "=" + views);
            RepairViews = views != "indexed";
            Healthy &= !RepairViews;
        }
        if (!Directory.Exists(mods)) return;
        var others = 0;
        var visited = 0;
        var found = new HashSet<string>();
        // Scan the same active mod directories as ModLoader and Setup.
        foreach (var dir in Directory.EnumerateDirectories(mods).Take(96)) {
            if (Path.GetFileName(dir) == "Disabled") continue;
            NoLinks(dir);
            foreach (var file in Directory.EnumerateFiles(dir, "*.dll").Take(96)) {
                if (++visited > 256) { output.AppendLine("mod-scan=limited"); return; }
                var id = Path.GetFileNameWithoutExtension(file);
                var name = Known.FirstOrDefault(k => k.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (name == null) {
                    if (id != "BouncyCastle.Cryptography") others++;
                    continue;
                }
                NoLinks(file);
                if (!found.Add(name) || name == "HKMultiplayer") Healthy = false;
                var text = "?";
                try {
                    var info = FileVersionInfo.GetVersionInfo(file);
                    if (Version.IsMatch(info.ProductVersion ?? "")) text = info.ProductVersion;
                    else if (info.FileMajorPart <= 99 && info.FileMinorPart <= 999)
                        text = FormattableString.Invariant($"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}");
                } catch (Exception) { /* Unknown version. Never include third-party strings. */ }
                if (name == "HKMP" && Mod == "?") Mod = text;
                output.AppendLine("mod " + name + "=" + text);
            }
        }
        output.AppendLine("other-libraries=" + others);
    }

    private static string Previous(string profile) {
        var folder = Path.Combine(profile, "Old ModLogs");
        NoLinks(folder);
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "ModLog *.txt").Take(256)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
    }

    private static int Bucket(int mb) {
        int capacity = 0;
        foreach (var n in new[] { 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536 })
            if (mb >= n) capacity = n;
        return capacity;
    }

    private static string SystemVersion() {
        // OSVersion can report Windows 8 for an unmanifested .NET Framework tool.
        // Read numeric system version fields only, never the registry or machine name.
        try {
            var path = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
            if (!Path.IsPathRooted(path)) return "?";
            var v = FileVersionInfo.GetVersionInfo(path);
            if (v.FileBuildPart > 0) return v.FileBuildPart.ToString(CultureInfo.InvariantCulture);
        } catch (Exception) { }
        return "?";
    }

    internal static Report Prepare(string game, string home, string native, LiveStatus live = null) {
        var report = new Report();
        var output = new StringBuilder("Hollow Knight Seamless Co-op / diagnostic v1\n");
        output.AppendLine("platform=" + Environment.OSVersion.Platform +
            " win-build=" + SystemVersion() +
            " x64=" + Environment.Is64BitOperatingSystem + " cpu-threads=" + System.Math.Min(256, Environment.ProcessorCount));
        var profile = Path.Combine(home, "Profile");
        NoLinks(profile);
        var recent = new LogEvidence();
        var previous = new LogEvidence();
        recent.Read(Path.Combine(profile, "ModLog.txt"));
        previous.Read(Previous(profile));
        recent.Read(Path.Combine(native, "Player.log"), true);
        previous.Read(Path.Combine(native, "Player-prev.log"), true);
        if (live != null) {
            if (Version.IsMatch(live.Version ?? "")) report.Mod = live.Version;
            if (ApiVersion.IsMatch(live.Api ?? "")) report.Api = live.Api;
            output.AppendLine("ram-mib-floor=" + Bucket(live.Ram) + " vram-mib-floor=" + Bucket(live.Vram));
            if (live.Protocol > 0) output.AppendLine("full-sync=" + live.Protocol);
            output.AppendLine("scene=" + LogEvidence.Scene(live.Scene) + " encounter=" + live.Encounter +
                " frame-ms=" + live.Frame + " recent-peak-ms=" + live.WorstFrame);
            if (live.Connected) {
                if (live.Progress is { Length: > 0 and <= 3072 }) output.AppendLine(live.Progress);
                report.Ping = live.Ping;
                report.Route = live.Steam ? live.Route is "relay" or "direct" or "local" ? live.Route : "unknown" : "udp";
                output.AppendLine("transport=" + (live.Steam ? "steam" : "udp") + " route=" + report.Route +
                    " rtt-ms=" + live.Ping + " silence-ms=" + live.Gap + " queue-ms=" + live.Queue);
                if (!live.Steam)
                    output.AppendLine("udp-sent=" + live.Sent + " udp-ack-timeouts=" + live.Lost +
                        " udp-bytes-out=" + live.Bytes);
            }
        }
        if (report.Route == null) {
            report.Route = recent.Route;
            report.Ping = recent.Ping;
        }
        if (report.Api == "?") report.Api = recent.Api ?? "?";
        try { report.Install(game, output); }
        catch (Exception) { report.Healthy = false; output.AppendLine("installation=unreadable"); }
        output.AppendLine("mod-version=" + report.Mod + " loaded-api=" + report.Api);
        output.AppendLine("last-setup=" + LastOperation.Read(home, false) +
            " last-update=" + LastOperation.Read(home, true));
        report.Samples = recent.Rows + previous.Rows;
        report.Exceptions = recent.Exceptions + previous.Exceptions;
        output.AppendLine("Steam UTC HHmmss / -1 = unavailable");
        output.AppendLine("link local/remote = Steam delivery quality (0-10000, affected by ordering) / queueUs = estimated send wait (us)");
        output.AppendLine("app native/dispatch/slow = peak receive wait / dispatch wait / frame interval (ms)");
        output.AppendLine("[current]\n" + recent.Summary());
        output.AppendLine("[previous]\n" + previous.Summary());
        report.Body = output.ToString();
        if (report.Body.Length > 65536) throw new InvalidDataException();
        return report;
    }

    internal static string Folder(string home) {
        var folder = Path.Combine(home, "Reports");
        NoLinks(folder);
        Directory.CreateDirectory(folder);
        return folder;
    }

    internal string Export(string home) {
        var folder = Folder(home);
        // Reports belong to the player. Never rotate or overwrite an existing export.
        if (Directory.EnumerateFiles(folder, "Report-*.zip").Take(20).Count() >= 20) throw new ReportFullException();
        var file = Path.Combine(folder, "Report-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff",
            CultureInfo.InvariantCulture) + ".zip");
        var temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        using (var buffer = new MemoryStream()) {
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true)) {
                var entry = zip.CreateEntry("report.txt");
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(Body);
            }
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                try { buffer.WriteTo(stream); }
                catch { stream.Dispose(); File.Delete(temporary); throw; }
            }
            try { File.Move(temporary, file); }
            finally { File.Delete(temporary); }
        }
        return file;
    }
}
