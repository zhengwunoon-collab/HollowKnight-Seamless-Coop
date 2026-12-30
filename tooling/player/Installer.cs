using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using static SeamlessCoop.Setup.GameFiles;
using static SeamlessCoop.Setup.Transaction;

namespace SeamlessCoop.Setup;

internal sealed class Plan {
    public Dictionary<string, string> hornet { get; set; }
    public Dictionary<string, string> files { get; set; }
    public Dictionary<string, string> vanilla { get; set; }
    public string[] hooks { get; set; }
    public bool manual { get; set; }
    public string unity { get; set; }
    public string version { get; set; }

    internal static T Read<T>(string resource) {
        using var stream = typeof(Plan).Assembly.GetManifestResourceStream(resource);
        using var reader = new StreamReader(stream);
        return new JavaScriptSerializer().Deserialize<T>(reader.ReadToEnd());
    }
}

// Adapted from HKMultiplayerMOD af1e0ef0 Installer.cs (MIT, Yesid Robayo).
// Pin the input set, save originals once and track each installed digest.
// Only generated destinations from the embedded plan can enter the transaction.
internal sealed class Installer {
    internal const string Backup = "SeamlessCoop-Backup";
    private const string Core = "Assembly-CSharp.dll";
    private const string Lang = "TeamCherry.Localization.dll";
    private readonly Plan _plan = Plan.Read<Plan>("plan");
    private readonly string _game, _managed, _backup, _receipt, _profile, _vanilla;
    private readonly string _package = AppDomain.CurrentDomain.BaseDirectory;

    internal Installer(string game, string local, string low) {
        _game = ToGameDir(game) ?? throw new Failure("choose");
        _managed = Path.Combine(_game, @"hollow_knight_Data\Managed");
        _backup = Path.Combine(_game, Backup);
        _receipt = Path.Combine(_backup, "installed.json");
        _profile = Path.Combine(local, PlatformBuild.Profile);
        _vanilla = Path.Combine(low, @"Team Cherry\Hollow Knight");
    }

    private string Target(string name) => Path.Combine(_managed, name);
    private string Original(string name) => Path.Combine(_backup, name);
    private string Previous(string name) => Original("previous-" + name);
    internal Action PreparingViews { get; set; }
    internal string SilksongPath { get; set; }
    internal Func<string, bool> ConfirmReplacement { get; set; }
    internal bool Installed => File.Exists(_receipt);
    internal bool PrepareOnly { get; private set; }

    internal static IEnumerable<string> Files(string dir) {
        CheckPath(dir);
        if (!Directory.Exists(dir)) yield break;
        foreach (var file in Directory.GetFiles(dir)) {
            CheckPath(file);
            yield return file;
        }
        foreach (var child in Directory.GetDirectories(dir))
        foreach (var file in Files(child)) yield return file;
    }

    private string Inventory() {
        CheckPath(_vanilla);
        if (!Directory.Exists(_vanilla)) return "";
        return string.Join("\n", Directory.GetFiles(_vanilla).OrderBy(p => p).Where(p =>
            Path.GetFileName(p).StartsWith("user", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(p).IndexOf(".dat", StringComparison.OrdinalIgnoreCase) >= 0)
            .Select(p => Path.GetFileName(p) + "|" + Sha256(p)));
    }

    private void PrepareProfile() {
        Directory.CreateDirectory(_profile);
        var settings = Path.Combine(_profile, "HkmpMod.GlobalSettings.json");
        if (File.Exists(settings)) return;
        if (Directory.EnumerateFileSystemEntries(_profile).Any()) throw new Failure("profile");
        using (var writer = new StreamWriter(new FileStream(settings, FileMode.CreateNew, FileAccess.Write)))
            writer.Write("{\"FullSynchronisation\":true,\"ConnectPort\":-1}");
        using var marker = File.Open(Path.Combine(_profile, "configured"), FileMode.CreateNew);
    }

    private void CheckMods(bool installed) {
        var mods = Target("Mods");
        CheckPath(mods);
        if (!Directory.Exists(mods)) return;
        // Match Modding API ModLoader's search depth and exact Disabled exclusion.
        foreach (var folder in Directory.GetDirectories(mods)) {
            CheckPath(folder);
            if (folder == Path.Combine(mods, "Disabled")) continue;
            foreach (var path in Directory.GetFiles(folder, "*.dll")) {
                CheckPath(path);
                if (installed && path.Equals(Target(PlatformBuild.ModDir + "HKMP.dll"), StringComparison.OrdinalIgnoreCase)) continue;
                if (installed && HornetInstall.OwnedModule(path, _managed, _backup, _plan)) continue;
                if (HornetInstall.Standalone(path)) throw new Failure("hornetConflict");
                if (PlatformBuild.Conflicts(path)) throw new Failure("conflict", Path.GetFileName(path));
            }
        }
    }

    // Only platform dependencies in Managed can predate this installation.
    // Keep their ownership separate from the updater's installed-file receipt.
    private Dictionary<string, string> ReadPrevious(string record, HashSet<string> shared) {
        CheckPath(record);
        if (Directory.Exists(record)) throw new Failure("receipt");
        var previous = new Dictionary<string, string>();
        if (File.Exists(record)) {
            if (new FileInfo(record).Length > 16384) throw new Failure("receipt");
            try {
                previous = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(record));
            } catch (Exception e) when (e is ArgumentException || e is InvalidOperationException) {
                throw new Failure("receipt");
            }
            if (previous == null || previous.Count == 0 || !shared.IsSupersetOf(previous.Keys))
                throw new Failure("receipt");
        }
        foreach (var name in shared) {
            var path = Previous(name);
            CheckPath(path);
            if (previous.TryGetValue(name, out var expected)) {
                if (!File.Exists(path) || Sha256(path) != expected) throw new Failure("receipt");
            } else if (Exists(path)) throw new Failure("receipt");
        }
        return previous;
    }

    internal void Run(bool remove) => Exclusive(() => Apply(remove));

    private void Apply(bool remove) {
        if (GameProcesses(_game) > 0) throw new Failure("close");
        CheckPath(_managed);
        CheckPath(_backup);
        CheckPath(_receipt);
        if (!Directory.Exists(_managed) || !File.Exists(Path.Combine(_game, @"hollow_knight_Data\Plugins\x86_64\steam_api64.dll")))
            throw new Failure("choose");
        var shared = new HashSet<string>(_plan.files.Keys.Where(k => k.StartsWith("Runtime/"))
            .Select(Path.GetFileName).Concat(_plan.hooks.Select(n => "MMHOOK_" + n)));
        var names = new HashSet<string>(shared) { Core, Lang };
        foreach (var key in _plan.files.Keys.Where(k => k.StartsWith("Mod/")))
            names.Add(PlatformBuild.ModDir + Path.GetFileName(key));
        var previousRecord = Original("previous.json");
        const string updater = PlatformBuild.ModDir + "SeamlessUpdate.exe";
        var allowed = names.Concat(new[] { PlatformBuild.Views, updater }).Select(Target)
            .Concat(new[] { Original(Core), Original(Lang), _receipt, previousRecord }).Concat(shared.Select(Previous));
        var hornet = new HornetInstall(_managed, _backup, _package, _plan);
        var transaction = new Transaction(_game, allowed.Concat(hornet.Paths));
        var wasRecovering = transaction.Pending;
        transaction.Recover();
        if (wasRecovering) RemoveEmpty();
        var before = Inventory();
        var installed = Installed;
        // Recovery can undo an interrupted first install or removal.
        PrepareOnly = _plan.manual && !installed;
        if (!installed && (remove || Directory.Exists(_backup))) throw new Failure("receipt");
        var json = new JavaScriptSerializer();
        var originals = new Dictionary<string, string>();
        var previous = installed ? ReadPrevious(previousRecord, shared) : new Dictionary<string, string>();
        if (installed) {
            originals[_receipt] = Sha256(_receipt);
            if (previous.Count > 0) originals[previousRecord] = Sha256(previousRecord);
            foreach (var pair in previous) originals[Previous(pair.Key)] = pair.Value;
            var old = json.Deserialize<Dictionary<string, string>>(File.ReadAllText(_receipt));
            if (old == null) throw new Failure("receipt");
            if (old.ContainsKey(updater) && !names.Contains(updater) && !remove) throw new Failure("switchChannel");
            if (!old.ContainsKey(updater)) names.Remove(updater);
            else names.Add(updater);
            if (old.ContainsKey(PlatformBuild.Views)) names.Add(PlatformBuild.Views);
            if (!names.SetEquals(old.Keys)) throw new Failure("receipt");
            foreach (var file in new[] { Core, Lang }) {
                CheckPath(Original(file));
                if (!File.Exists(Original(file)) || Sha256(Original(file)) != _plan.vanilla[file])
                    throw new Failure("receipt");
                originals[Original(file)] = _plan.vanilla[file];
            }
            foreach (var name in names) {
                var file = Target(name);
                CheckPath(file);
                if (!File.Exists(file)) {
                    // Only the same build can prove a repair is not a downgrade without the DLL.
                    if (name == Core || name == Lang || Directory.Exists(file) ||
                        !remove && name == PlatformBuild.ModDir + "HKMP.dll" && old[name] != _plan.files["Mod/HKMP.dll"])
                        throw new Failure("changed", name);
                    continue;
                }
                var digest = Sha256(file);
                // Steam verification can put the exact stock assemblies back.
                var stock = (name == Core || name == Lang) && digest == _plan.vanilla[name];
                if (digest != old[name] && !stock) throw new Failure("changed", name);
                originals[file] = digest;
                if (!remove && name == PlatformBuild.ModDir + "HKMP.dll") {
                    var current = System.Diagnostics.FileVersionInfo.GetVersionInfo(file).ProductVersion;
                    try {
                        if (ReleaseVersion.Compare(current, _plan.version) > 0) throw new Failure("newer");
                    } catch (FormatException) {
                        throw new Failure("receipt");
                    }
                }
            }
        } else {
            originals[Target(Core)] = _plan.vanilla[Core];
            originals[Target(Lang)] = _plan.vanilla[Lang];
            foreach (var name in names) {
                var file = Target(name);
                CheckPath(file);
                if (name == Core || name == Lang || !Exists(file)) continue;
                if (!shared.Contains(name) || !File.Exists(file)) throw new Failure("conflict", name);
                previous.Add(name, Sha256(file));
                originals[file] = previous[name];
            }
        }
        if (!remove && _plan.files.ContainsKey("Mod/SeamlessUpdate.exe") && names.Add(updater)) {
            CheckPath(Target(updater));
            if (Exists(Target(updater))) throw new Failure("conflict", updater);
        }
        if (!remove && names.Add(PlatformBuild.Views)) {
            CheckPath(Target(PlatformBuild.Views));
            if (Exists(Target(PlatformBuild.Views))) throw new Failure("conflict", PlatformBuild.Views);
        }
        if (!remove) {
            CheckMods(installed);
            if (Sha256(Path.Combine(_game, "UnityPlayer.dll")) != _plan.unity) throw new Failure("version", "UnityPlayer.dll");
            foreach (var file in Files(_profile)) CheckPath(file);
        }
        // A unique staging directory on the game's volume permits atomic replacements.
        var work = Path.Combine(_game, "SeamlessCoop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try {
            var files = remove ? null : PlatformBuild.Prepare(_package, _plan, work,
                name => installed && (name == Core || name == Lang) ? Original(name) : Target(name), PreparingViews);
            if (!remove && !names.SetEquals(files.Keys)) throw new Failure("payload");
            if (!installed && previous.Count > 0) {
                var different = previous.Keys.Where(n => previous[n] != Sha256(files[n])).OrderBy(n => n).ToArray();
                if (different.Length > 0) {
                    if (ConfirmReplacement == null) throw new Failure("conflict", different[0]);
                    if (!ConfirmReplacement(string.Join(", ", different))) throw new OperationCanceledException();
                    CheckMods(false);
                }
            }
            if (!installed) {
                CheckPath(_backup);
                if (Exists(_backup)) throw new Failure("receipt");
            }
            if (GameProcesses(_game) > 0) throw new Failure("close");
            if (!remove) PrepareProfile();
            var changes = new List<KeyValuePair<string, string>>();
            void Replace(string path, string source) => changes.Add(new KeyValuePair<string, string>(path, source));
            hornet.Stage(remove ? null : SilksongPath, work, originals, Replace);
            if (!installed) {
                foreach (var name in new[] { Core, Lang }) Replace(Original(name), Target(name));
                if (previous.Count > 0) {
                    foreach (var name in previous.Keys) Replace(Previous(name), Target(name));
                    var record = Path.Combine(work, "previous.json");
                    File.WriteAllText(record, json.Serialize(previous));
                    Replace(previousRecord, record);
                }
            }
            // Enable the redirected assembly last. Restore the stock entry point first.
            foreach (var name in names.OrderBy(n => n == Core ? (remove ? -1 : 1) : 0)) {
                if (PrepareOnly && name.StartsWith(PlatformBuild.ModDir)) continue;
                Replace(Target(name), !remove ? files[name] : name == Core || name == Lang ? Original(name) :
                    previous.ContainsKey(name) ? Previous(name) : null);
            }
            if (!remove) {
                var record = Path.Combine(work, "installed.json");
                var hashes = names.ToDictionary(n => n, n => Sha256(files[n]));
                File.WriteAllText(record, json.Serialize(hashes));
                Replace(_receipt, record);
            } else {
                foreach (var name in new[] { Core, Lang }) Replace(Original(name), null);
                foreach (var name in previous.Keys) Replace(Previous(name), null);
                if (previous.Count > 0) Replace(previousRecord, null);
                Replace(_receipt, null);
            }
            if (GameProcesses(_game) > 0) throw new Failure("close");
            transaction.Write(changes, () => {
                if (Inventory() != before) throw new Failure("inventory");
                foreach (var pair in previous)
                    if (Sha256(remove ? Target(pair.Key) : Previous(pair.Key)) != pair.Value) throw new Failure("receipt");
                if (remove && new[] { Core, Lang }.Any(n => Sha256(Target(n)) != _plan.vanilla[n]))
                    throw new Failure("receipt");
            }, originals);
        } finally {
            if (!transaction.Pending && (remove || !installed)) RemoveEmpty();
            foreach (var file in Directory.GetFiles(work)) File.Delete(file);
            if (!Directory.EnumerateFileSystemEntries(work).Any()) Directory.Delete(work);
        }
    }

    private void RemoveEmpty() {
        foreach (var path in new[] { _backup, Target(PlatformBuild.ModDir), Target("Mods") }) {
            CheckPath(path);
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
}
