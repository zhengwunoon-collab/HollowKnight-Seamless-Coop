// HKMultiplayerMOD Skins.cs f982e76b (MIT, Yesid Robayo). The canonical
// package carries only whitelisted atlases. Never send local names or paths.
using System;
using Hkmp.Util;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Hkmp.Game.Client.Skin;

internal sealed class Skins {
    internal const int MaxSkinBytes = 32 * 1024 * 1024;

    private const int MaxImageSide = 4096;

    private static readonly byte[] PackageMagic = Encoding.ASCII.GetBytes("HKSK");
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private static readonly string[] SentFiles = {
        "Knight.png", "Sprint.png", "Unn.png", "VS.png", "Wraiths.png", "VoidSpells.png", "Fluke.png", "Hatchling.png"
    };

    internal static readonly Dictionary<string, string> CollectionFiles = new() {
        { "Knight", "Knight.png" },
        { "Knight Dream Gate Cln", "Sprint.png" },
        { "Knight Slug Cln", "Unn.png" },
        { "Spell Effects", "VS.png" },
        { "Spell Effects 2", "Wraiths.png" },
        { "Spell Effects Neutral", "VoidSpells.png" },
        { "Fluke Spell Cln", "Fluke.png" },
        { "Knight Hatchling Cln", "Hatchling.png" }
    };

    internal byte[] Package;
    internal string Hash;
    internal Dictionary<string, byte[]> Files;
    private static List<string> _available = new();
    private static Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);

    private static void RefreshList() {
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in SkinRoots()) {
            try {
                if (!Directory.Exists(root)) {
                    continue;
                }

                foreach (var dir in Directory.GetDirectories(root)) {
                    var name = Path.GetFileName(dir);
                    if (!folders.ContainsKey(name) && File.Exists(Path.Combine(dir, "Knight.png"))) {
                        folders[name] = dir;
                    }
                }
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            }
        }

        _folders = folders;
        _available = folders.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> SkinRoots() {
        // HKMP's Skins directory assigns numeric IDs and writes metadata.
        // Keep CustomKnight folders outside that format.
        yield return Path.Combine(Path.GetDirectoryName(typeof(Skins).Assembly.Location) ?? ".", "CustomKnight");
        var mods = Path.GetDirectoryName(Path.GetDirectoryName(typeof(Skins).Assembly.Location) ?? ".") ?? ".";
        yield return Path.Combine(mods, "CustomKnight", "Skins");
        yield return Path.Combine(mods, "Disabled", "CustomKnight", "Skins");
    }

    internal static string Next(string current) {
        RefreshList();
        var index = _available.IndexOf(current) + 1;
        return index < _available.Count ? _available[index] : string.Empty;
    }

    internal static string Folder(string name) {
        RefreshList();
        return _folders.TryGetValue(name, out var path) ? path : null;
    }

    private static byte[] ReadLimited(string path, int limit) {
        using var file = File.OpenRead(path);
        if (file.Length > limit) return null;
        using var reader = new BinaryReader(file);
        return reader.ReadBytes((int) file.Length);
    }

    internal static Skins ReadFolder(string folder) {
        try {
            var files = new Dictionary<string, byte[]>();
            var total = 0;
            foreach (var file in SentFiles) {
                var path = Path.Combine(folder, file);
                if (!File.Exists(path)) continue;
                var bytes = ReadLimited(path, MaxSkinBytes - total);
                if (bytes == null || !IsAcceptablePng(bytes)) continue;
                files[file] = bytes;
                total += bytes.Length;
            }
            return files.ContainsKey("Knight.png") ? Unpack(Pack(files)) : null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    private static string HashOf(Dictionary<string, byte[]> files) {
        using var sha = SHA256.Create();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
            foreach (var file in SentFiles) {
                writer.Write(file);
                if (files.TryGetValue(file, out var content)) {
                    writer.Write(content.Length);
                    writer.Write(content);
                } else {
                    writer.Write(-1);
                }
            }
        }

        stream.Position = 0;
        return BitConverter.ToString(sha.ComputeHash(stream), 0, 16).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static byte[] Pack(Dictionary<string, byte[]> files) {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
            writer.Write(PackageMagic);
            writer.Write(string.Empty);
            foreach (var file in SentFiles) {
                if (files.TryGetValue(file, out var content)) {
                    writer.Write(content.Length);
                    writer.Write(content);
                } else {
                    writer.Write(-1);
                }
            }
        }

        return stream.ToArray();
    }

    private static Skins Unpack(byte[] package) {
        if (package.Length > MaxSkinBytes + 4096) {
            return null;
        }

        try {
            using var reader = new BinaryReader(new MemoryStream(package), Encoding.UTF8);
            var magic = reader.ReadBytes(PackageMagic.Length);
            if (!magic.SequenceEqual(PackageMagic)) {
                return null;
            }

            if (reader.ReadByte() != 0) return null;
            long pixels = 0;
            var files = new Dictionary<string, byte[]>();
            var total = 0;
            foreach (var file in SentFiles) {
                var length = reader.ReadInt32();
                if (length < -1 || length > MaxSkinBytes - total || length > reader.BaseStream.Length - reader.BaseStream.Position) {
                    return null;
                }

                if (length < 0) {
                    continue;
                }

                total += length;
                var content = reader.ReadBytes(length);
                if (content.Length != length || !IsAcceptablePng(content)) {
                    return null;
                }

                pixels += (long) Dimension(content, 16) * Dimension(content, 20);
                if (pixels > 24 * 1024 * 1024) return null;
                files[file] = content;
            }

            if (!files.ContainsKey("Knight.png")) {
                return null;
            }

            if (reader.BaseStream.Position != package.Length) return null;
            return new Skins { Package = package, Hash = HashOf(files), Files = files };
        } catch (Exception e) when (e is IOException or ArgumentException) {
            return null;
        }
    }

    private static bool IsAcceptablePng(byte[] data) {
        if (data.Length < 24 || data[12] != 'I' || data[13] != 'H' || data[14] != 'D' || data[15] != 'R') {
            return false;
        }

        for (var i = 0; i < PngSignature.Length; i++) {
            if (data[i] != PngSignature[i]) {
                return false;
            }
        }

        if (Dimension(data, 8) != 13 || Dimension(data, 16) is <= 0 or > MaxImageSide ||
            Dimension(data, 20) is <= 0 or > MaxImageSide) return false;
        // Require a complete, single-image PNG before handing it to Unity.
        // Ignore neither a second header nor trailing data after IEND.
        var image = false;
        for (var cursor = 8; cursor <= data.Length - 12;) {
            var length = Dimension(data, cursor);
            if (length < 0 || length > data.Length - cursor - 12) return false;
            var tag = Dimension(data, cursor + 4);
            if (tag == 0x49484452 && cursor != 8 || tag == 0x6163544c) return false;
            if (tag == 0x49444154 && length > 0) image = true;
            cursor += 12 + length;
            if (tag == 0x49454e44) return image && length == 0 && cursor == data.Length;
        }
        return false;
    }

    private static int Dimension(byte[] data, int n) =>
        (data[n] << 24) | (data[n + 1] << 16) | (data[n + 2] << 8) | data[n + 3];

    private const long MaxCacheBytes = 256L * 1024 * 1024;
#if HK_MAC
    internal static readonly string CacheFolder = Path.Combine(MacGamePaths.SaveDirectory, "SeamlessCoop", "AtlasCache");
#else
    internal static readonly string CacheFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SeamlessCoop", "AtlasCache");
#endif
    private static string CachePath(string hash) => Path.Combine(CacheFolder, hash + ".hksk");

    internal static Skins Verified(string hash, byte[] packet) {
        try {
            var data = packet ?? ReadLimited(CachePath(hash), MaxSkinBytes + 4096);
            var skin = data == null ? null : Unpack(data);
            if (skin == null || skin.Hash != hash) return null;
            if (packet != null) SaveCached(hash, packet);
            return skin;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    private static void SaveCached(string hash, byte[] data) {

        try {
            Directory.CreateDirectory(CacheFolder);
            var path = CachePath(hash);
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, data);
            if (File.Exists(path)) {
                File.Delete(path);
            }

            File.Move(temporary, path);
            var files = new DirectoryInfo(CacheFolder).GetFiles("*.hksk")
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            long total = 0;
            foreach (var file in files) {
                total += file.Length;
                if (total > MaxCacheBytes && file.FullName != Path.GetFullPath(path)) {
                    file.Delete();
                }
            }

            foreach (var stale in new DirectoryInfo(CacheFolder).GetFiles("*.tmp")) {
                if ((stale.Name.EndsWith(".hksk.tmp") || stale.Name.EndsWith(".png.tmp")) &&
                    DateTime.UtcNow - stale.LastWriteTimeUtc > TimeSpan.FromHours(1)) {
                    stale.Delete();
                }
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
        }
    }

}
