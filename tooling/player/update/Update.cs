// Adapted from HKMultiplayerMOD 09e8ae3 UpdateCheck.Fetch, Updater.Download,
// Run, SameFile and NoteAddedForUninstall. MIT, Yesid Robayo.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using static SeamlessCoop.Setup.GameFiles;
using static SeamlessCoop.Setup.Transaction;

namespace SeamlessCoop.Setup;

internal sealed class Policy {
    public string Key { get; set; }
    public string Layout { get; set; }
    public string Unity { get; set; }
    public string[] Roots { get; set; }
    public string[] Names { get; set; }
    public Dictionary<string, string> Originals { get; set; }
    public string[] Complete { get; set; }
    public string[] Failed { get; set; }
    public string[] Title { get; set; }
    public bool Development { get; set; }
}

internal sealed class Update {
    private const string Mod = @"Mods\SeamlessCoop\";
    private const string Helper = Mod + "SeamlessUpdate.exe";
    private readonly string _game, _managed, _receipt, _stage, _track;
    private readonly Policy _trust;
    private readonly JavaScriptSerializer _json = new();
    private readonly Action<int> _progress;
    private const string Component = @"Mods\SeamlessHornet\";
    private const string Support = "Silksong.support.fingerprint";
    private string CharacterReceipt => Path.Combine(Path.GetDirectoryName(_receipt), "Hornet.json");
    private bool Installed {
        get {
            CheckPath(CharacterReceipt);
            return File.Exists(CharacterReceipt);
        }
    }
    private string Target(string name) => Path.Combine(_managed, name == Support ? name :
        (Release.Character.Contains(name) ? Component : Mod) + name);

    private void IncludeCharacter(byte[] index) {
        Offer.AddCharacter(index, _trust);
        foreach (var name in Release.Character) {
            CheckPath(Target(name));
            if (Changed(name)) Bytes += Offer.Files[name].Size;
        }
    }
    private string Cache(string name) => Path.Combine(_stage, name);
    internal string Current => FileVersionInfo.GetVersionInfo(Target("HKMP.dll")).ProductVersion;
    internal int Bytes { get; private set; }
    internal Release Offer { get; private set; }
    private int _received;

    internal Update(Policy trust, string game, string local, string track, Action<int> progress) {
        _trust = trust;
        _track = track;
        _progress = progress;
        _game = Path.GetFullPath(game).TrimEnd('\\');
        _managed = Path.Combine(_game, @"hollow_knight_Data\Managed");
        _receipt = Path.Combine(_game, @"SeamlessCoop-Backup\installed.json");
        _stage = Path.Combine(local, @"SeamlessCoopSteam\Updates", Release.Sha256(Encoding.UTF8.GetBytes(_game)));
        if (track != "stable" && track != "preview" || ToGameDir(_game) != _game) throw new Failure("platform");
        CheckPath(_managed);
        CheckPath(_receipt);
        CheckPath(_stage);
    }

    private bool Changed(string name) => !File.Exists(Target(name)) ||
        !string.Equals(Sha256(Target(name)), Offer.Files[name].Hash, StringComparison.OrdinalIgnoreCase);

    private void ReadIndex(byte[] index, string requested) {
        if (index.Length <= 88 || index.Length > Release.Limit + 88) throw new Failure("invalid");
        Offer = Release.Verify(index.Skip(88).ToArray(), index.Take(88).ToArray(), _trust, _track, Current);
        if (requested != null && Offer.Id != requested) throw new Failure("expired");
        Bytes = Offer.Files.Keys.Where(Changed).Sum(k => Offer.Files[k].Size);
        if (!Changed("HKMP.dll")) throw new Failure("invalid");
    }

    private static byte[] ReadBytes(Stream stream, int limit, bool exact, Action<int> progress = null) {
        var data = new byte[limit];
        var total = 0;
        while (total < limit) {
            var n = stream.Read(data, total, Math.Min(65536, limit - total));
            if (n == 0) break;
            total += n;
            progress?.Invoke(n);
        }
        if (exact && total < limit || !exact && stream.ReadByte() >= 0) throw new Failure("size");
        if (total < limit) Array.Resize(ref data, total);
        return data;
    }

    private byte[] Download(string address, int size, bool exact) {
        var location = new Uri(address);
        var timer = Stopwatch.StartNew();
        for (var redirect = 0; redirect <= 2; redirect++) {
            if ((!_trust.Development || !location.IsLoopback) && location.Scheme != Uri.UriSchemeHttps ||
                location.UserInfo.Length != 0) throw new Failure("platform");
            var request = (HttpWebRequest) WebRequest.Create(location);
            request.UserAgent = "SeamlessCoop-Update/1";
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 10000;
            request.UseDefaultCredentials = false;
            using var response = (HttpWebResponse) request.GetResponse();
            if ((int) response.StatusCode is 301 or 302 or 303 or 307 or 308) {
                var next = new Uri(location, response.Headers["Location"]);
                if (location.Host != "github.com" || !next.IsDefaultPort ||
                    next.Host != "release-assets.githubusercontent.com" && next.Host != "objects.githubusercontent.com")
                    throw new Failure("platform");
                location = next;
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > size ||
                exact && response.ContentLength >= 0 && response.ContentLength != size) throw new Failure("size");
            using var stream = response.GetResponseStream();
            var data = ReadBytes(stream, size, exact, n => {
                if (timer.Elapsed.TotalSeconds > (exact ? 120 : 15)) throw new Failure("network");
                if (exact) Report(n);
            });
            if (exact && stream.ReadByte() >= 0) throw new Failure("size");
            return data;
        }
        throw new Failure("network");
    }

    private int _lastPercent = -1;
    private void Report(int amount) {
        _received += amount;
        var percent = Math.Min(99, (int) (_received * 100L / Math.Max(Bytes, 1)));
        if (percent != _lastPercent) _progress(_lastPercent = percent);
    }

    private void Store(string name, byte[] data) {
        CheckPath(_stage);
        Directory.CreateDirectory(_stage);
        var file = Cache(name);
        CheckPath(file);
        var part = Cache(Guid.NewGuid().ToString("N") + ".part");
        try {
            using (var output = File.Open(part, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                output.Write(data, 0, data.Length);
                output.Flush(true);
            }
            if (File.Exists(file)) File.Replace(part, file, null);
            else File.Move(part, file);
        } finally { File.Delete(part); }
    }

    private void StoreAsset(string name, byte[] data) {
        if (data.Length != Offer.Files[name].Size || Release.Sha256(data) != Offer.Files[name].Hash)
            throw new Failure("hash");
        Store(name + ".bin", data);
    }

    // Adapted from HKMultiplayerMOD UpdateCheck.Fetch (09e8ae3, MIT).
    // GitHub's latest endpoint omits betas. Only take a canonical version from
    // the listing. Never follow a remote asset URL or use unsigned file data.
    internal static string GitHubRepository(string root) {
        var match = Regex.Match(root, @"\Ahttps://github\.com/([\w.-]+/[\w.-]+)/releases/download\z");
        return match.Success ? match.Groups[1].Value : null;
    }

    private sealed class Listing {
        public bool draft { get; set; }
        public bool prerelease { get; set; }
        public string tag_name { get; set; }
    }

    internal static string Newest(string json, bool preview) {
        var serializer = new JavaScriptSerializer { MaxJsonLength = 4194304, RecursionLimit = 16 };
        string best = null;
        foreach (var item in serializer.Deserialize<Listing[]>(json)) {
            if (item == null || item.draft || item.prerelease && !preview || item.tag_name == null ||
                item.tag_name.Length > 97 || !Regex.IsMatch(item.tag_name,
                    @"\Av(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}(?:-rc\.(?:0|[1-9][0-9]*))?\z")) continue;
            var version = item.tag_name.Substring(1);
            if (item.prerelease != version.Contains("-rc.")) continue;
            if (best == null || ReleaseVersion.Compare(version, best) > 0) best = version;
        }
        return best ?? throw new Failure("current");
    }

    private string Discover(string repository) {
        var preview = _track == "preview";
        var api = "https://api.github.com/repos/" + repository + "/releases";
        try {
            var response = Download(api + (preview ? "?per_page=20" : "/latest"), 4194304, false);
            var json = new UTF8Encoding(false, true).GetString(response);
            return Newest(preview ? json : "[" + json + "]", preview);
        } catch (WebException e) when (!preview && e.Response is HttpWebResponse { StatusCode: HttpStatusCode.NotFound }) {
            e.Response.Dispose();
            throw new Failure("current");
        }
    }

    internal void Online(string requested, bool mirror) {
        if (mirror && _trust.Roots.Length < 2) throw new Failure("network");
        var root = _trust.Roots[mirror ? 1 : 0];
        var path = root + "/" + _track + "/";
        string version = null;
        if (GitHubRepository(root) is { } repository) {
            version = Discover(repository);
            if (ReleaseVersion.Compare(version, Current) <= 0) throw new Failure("current");
            path = root + "/v" + version + "/Update-";
        }
        var index = Download(path + "release.signed", Release.Limit + 88, false);
        ReadIndex(index, requested);
        if (version != null && Offer.Version != version) throw new Failure("invalid");
        byte[] character = null;
        if (Installed) {
            character = Download(path + "hornet.signed", 1024, false);
            IncludeCharacter(character);
        }
        if (requested == null) return;
        foreach (var name in Offer.Files.Keys.Where(Changed)) {
            var file = Offer.Files[name];
            var asset = version == null ? file.Hash : Path.GetFileNameWithoutExtension(name);
            StoreAsset(name, Download(path + asset + ".bin", file.Size, true));
        }
        if (character != null) Store("hornet.signed", character);
        Store("release.signed", index);
    }

    internal void Offline(Stream stream) {
        // Same signed bytes as the online channel. No archive paths or decompressor.
        var size = BitConverter.ToInt32(ReadBytes(stream, 4, true), 0);
        if (size < 89 || size > Release.Limit + 88) throw new Failure("size");
        var index = ReadBytes(stream, size, true);
        ReadIndex(index, null);
        foreach (var name in Release.Names) {
            var data = ReadBytes(stream, Offer.Files[name].Size, true);
            if (Changed(name)) StoreAsset(name, data);
            else if (Release.Sha256(data) != Offer.Files[name].Hash) throw new Failure("hash");
        }
        if (Installed) {
            var length = BitConverter.ToInt32(ReadBytes(stream, 4, true), 0);
            if (length <= 88 || length > 1024) throw new Failure("invalid");
            var character = ReadBytes(stream, length, true);
            IncludeCharacter(character);
            foreach (var name in Release.Character) {
                var data = ReadBytes(stream, Offer.Files[name].Size, true);
                if (Changed(name)) StoreAsset(name, data);
                else if (Release.Sha256(data) != Offer.Files[name].Hash) throw new Failure("hash");
            }
            Store("hornet.signed", character);
        }
        if (stream.ReadByte() >= 0) throw new Failure("size");
        Store("release.signed", index);
    }

    internal void Apply(string requested) => Exclusive(() => {
        if (GameProcesses(_game) != 0) throw new Failure("close");
        var journal = new Transaction(_game, Release.Names.Concat(Release.Character).Select(Target)
            .Concat(new[] { _receipt, CharacterReceipt, Target(Support) }));
        journal.Recover();
        var file = Cache("release.signed");
        CheckPath(file);
        using (var input = File.OpenRead(file)) ReadIndex(ReadBytes(input, Release.Limit + 88, false), requested);
        if (requested == null || Sha256(Path.Combine(_game, "UnityPlayer.dll")) != _trust.Unity)
            throw new Failure("platform");
        foreach (var original in _trust.Originals) {
            var path = Path.Combine(Path.GetDirectoryName(_receipt), original.Key);
            CheckPath(path);
            if (Sha256(path) != original.Value) throw new Failure("platform");
        }
        if (new FileInfo(_receipt).Length > Release.Limit) throw new Failure("receipt");
        var record = _json.Deserialize<Dictionary<string, string>>(File.ReadAllText(_receipt));
        var names = new HashSet<string>(_trust.Names, StringComparer.Ordinal);
        if (record == null) throw new Failure("receipt");
        if (record.ContainsKey(Helper)) names.Add(Helper);
        if (!names.SetEquals(record.Keys)) throw new Failure("receipt");
        foreach (var name in names) {
            var path = Path.Combine(_managed, name);
            CheckPath(path);
            if (!File.Exists(path) || Sha256(path) != record[name]) throw new Failure("changed");
        }
        Dictionary<string, string> module = null;
        if (Installed) {
            CheckPath(Cache("hornet.signed"));
            using (var input = File.OpenRead(Cache("hornet.signed"))) IncludeCharacter(ReadBytes(input, 1024, false));
            if (new FileInfo(CharacterReceipt).Length > Release.Limit) throw new Failure("receipt");
            module = _json.Deserialize<Dictionary<string, string>>(File.ReadAllText(CharacterReceipt));
            if (module == null || !module.ContainsKey("original") || !module.ContainsKey("ScriptingAssemblies.json"))
                throw new Failure("receipt");
            foreach (var name in Release.Character.Concat(new[] { Support })) {
                CheckPath(Target(name));
                if (!module.TryGetValue(name == Support ? name : Component + name, out var known) ||
                    !File.Exists(Target(name)) || Sha256(Target(name)) != known) throw new Failure("changed");
            }
        }
        var changes = new List<KeyValuePair<string, string>>();
        foreach (var name in Offer.Files.Keys.Where(Changed)) {
            var staged = Cache(name + ".bin");
            CheckPath(staged);
            if (new FileInfo(staged).Length != Offer.Files[name].Size || Sha256(staged) != Offer.Files[name].Hash)
                throw new Failure("hash");
            if (Release.Character.Contains(name)) module[Component + name] = Offer.Files[name].Hash;
            else record[Mod + name] = Offer.Files[name].Hash;
            changes.Add(new KeyValuePair<string, string>(Target(name), staged));
        }
        string nextCharacter = null;
        if (module != null && Release.Character.Any(Changed)) {
            if (Changed(Release.Character[0])) {
                // Only the suffix is derived from the distributable mod. Preserve the
                // user's local boot.config and let upstream refresh its own caches.
                var version = System.Reflection.AssemblyName.GetAssemblyName(Cache(Release.Character[0] + ".bin")).Version;
                var text = File.ReadAllText(Target(Support));
                var start = text.LastIndexOf("\nmod ", StringComparison.Ordinal);
                if (start < 0) throw new Failure("receipt");
                Store("support", Encoding.UTF8.GetBytes(text.Substring(0, start + 5) + version));
                module[Support] = Sha256(Cache("support"));
                changes.Add(new KeyValuePair<string, string>(Target(Support), Cache("support")));
            }
            nextCharacter = _json.Serialize(module);
            Store("nextHero", Encoding.UTF8.GetBytes(nextCharacter));
            changes.Add(new KeyValuePair<string, string>(CharacterReceipt, Cache("nextHero")));
        }
        var next = _json.Serialize(record);
        Store("next", Encoding.UTF8.GetBytes(next));
        changes.Add(new KeyValuePair<string, string>(_receipt, Cache("next")));
        if (GameProcesses(_game) != 0) throw new Failure("close");
        journal.Write(changes, () => {
            if (Offer.Files.Keys.Any(Changed) || File.ReadAllText(_receipt) != next ||
                nextCharacter != null && (File.ReadAllText(CharacterReceipt) != nextCharacter ||
                    Sha256(Target(Support)) != module[Support]) ||
                ReleaseVersion.Compare(Current, Offer.Version) != 0) throw new Failure("hash");
        });
        foreach (var name in Offer.Files.Keys.Select(n => n + ".bin").Concat(new[] { "next", "nextHero", "support", "hornet.signed", "release.signed" })) {
            try { File.Delete(Cache(name)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    });
}
