using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using HornetInHallownest.Core;
using HornetInHallownest.Core.SilksongSetup;
using Mono.Cecil;
using static SeamlessCoop.Setup.GameFiles;
using static SeamlessCoop.Setup.Transaction;

namespace SeamlessCoop.Setup;

// Mirrors the Unity 6 (no shim) path of Hornet in Hallownest v0.8.0,
// SilksongAssemblyBuilder.Build + SilksongSetup.RegisterForSerialization (MIT).
// Only the player's local installer can create the game-derived files.
internal sealed class HornetInstall {
    private const string Mod = @"Mods\SeamlessHornet\";
    private const string Settings = Mod + "HornetInHallownest.GlobalSettings.json";
    private const string Receipt = "Hornet.json";
    private const string Scripts = "ScriptingAssemblies.json";
    private const string Fingerprint = "Silksong.support.fingerprint";
    private const string Data = "Hollow Knight Silksong_Data";
    private static readonly string[] PrefixInputs = {
        "Assembly-CSharp", "Assembly-CSharp-firstpass", "PlayMaker", "ConditionalExpression",
        "TeamCherry.NestedFadeGroup", "TeamCherry.Localization", "TeamCherry.SharedUtils"
    };
    private static readonly string[] Dependencies = {
        "Unity.Addressables", "Unity.ResourceManager", "Unity.Profiling.Core", "Unity.Mathematics",
        "Unity.Burst", "Unity.Burst.Unsafe", "Newtonsoft.Json.UnityConverters", "TeamCherry.Splines",
        "Coffee.SoftMaskForUGUI"
    };
    private static readonly string[] Cache = { "fingerprint", "monoscripts.silksong.bundle", "silksong-resources.bundle" };
    private readonly string _managed, _package, _scripts, _original, _receipt;
    private readonly Plan _plan;
    private readonly JavaScriptSerializer _json = new();
    private string Target(string name) => Path.Combine(_managed, name);
    private IEnumerable<string> Files => PrefixInputs.Select(n => "Silksong." + n + ".dll")
        .Concat(Dependencies.Select(n => n + ".dll")).Concat(_plan.hornet.Keys.Select(n => Mod + n))
        .Concat(new[] { Fingerprint });
    private IEnumerable<string> Caches => Cache.Select(n => Target(Mod + @"cache\" + n));
    internal IEnumerable<string> Paths => Files.Select(Target).Concat(Caches)
        .Concat(new[] { Target(Settings), _receipt, _scripts, _original });

    internal HornetInstall(string managed, string backup, string package, Plan plan) {
        _managed = managed;
        _package = package;
        _plan = plan;
        _receipt = Path.Combine(backup, Receipt);
        _original = Path.Combine(backup, Scripts);
        _scripts = Path.Combine(Directory.GetParent(managed).FullName, Scripts);
    }

    internal static bool Valid(string path) => !string.IsNullOrWhiteSpace(path) &&
        File.Exists(Path.Combine(path, "Hollow Knight Silksong.exe")) &&
        File.Exists(Path.Combine(path, Data, "boot.config")) &&
        Directory.Exists(Path.Combine(path, Data, @"StreamingAssets\aa\StandaloneWindows64")) &&
        Dependencies.Concat(PrefixInputs).All(n => File.Exists(Path.Combine(path, Data, "Managed", n + ".dll")));

    internal static string Find() => SteamLibraries().Select(p =>
        Path.Combine(p, @"steamapps\common\Hollow Knight Silksong")).FirstOrDefault(Valid);

    internal static bool Installed(string game) => game != null && File.Exists(Path.Combine(game, Installer.Backup, Receipt));

    private static Dictionary<string, object> ReadConfig(string path) {
        CheckPath(path);
        if (!File.Exists(path)) return new Dictionary<string, object>();
        if (new FileInfo(path).Length > 1048576) throw new Failure("receipt");
        return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path))
            ?? throw new Failure("receipt");
    }

    internal static string ExistingPath(string game) {
        if (!Installed(game)) return null;
        try {
            if (ReadConfig(Path.Combine(game, @"hollow_knight_Data\Managed", Settings))
                .TryGetValue("SilksongPath", out var path)) return path as string;
        } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
            e is ArgumentException || e is InvalidOperationException || e is Failure) { }
        return null;
    }

    internal static bool Standalone(string path) {
        if (Path.GetFileName(path).Equals("HornetInHallownest.dll", StringComparison.OrdinalIgnoreCase)) return true;
        try {
            using var dll = AssemblyDefinition.ReadAssembly(path);
            return dll.Name.Name.Equals("HornetInHallownest", StringComparison.OrdinalIgnoreCase);
        } catch (BadImageFormatException) { return false; }
    }

    internal static bool OwnedModule(string path, string managed, string backup, Plan plan) =>
        File.Exists(Path.Combine(backup, Receipt)) && plan.hornet.Keys.Any(n =>
            path.Equals(Path.Combine(managed, Mod, n), StringComparison.OrdinalIgnoreCase));

    private sealed class Registry {
        public string[] names { get; set; }
        public int[] types { get; set; }
    }

    private string Register(string source) {
        var registry = _json.Deserialize<Registry>(File.ReadAllText(source));
        if (registry?.names == null || registry.types == null || registry.names.Length != registry.types.Length ||
            registry.names.Any(n => n.StartsWith("Silksong.", StringComparison.OrdinalIgnoreCase)))
            throw new Failure("hornetConflict");
        // Match upstream JObject.ToString including line endings to avoid a spurious restart.
        var names = registry.names.Concat(PrefixInputs.Select(n => "Silksong." + n + ".dll"));
        var types = registry.types.Concat(Enumerable.Repeat(16, PrefixInputs.Length));
        return "{\r\n  \"names\": [\r\n    " + string.Join(",\r\n    ", names.Select(n => _json.Serialize(n))) +
            "\r\n  ],\r\n  \"types\": [\r\n    " + string.Join(",\r\n    ", types) + "\r\n  ]\r\n}";
    }

    internal void Stage(string silk, string work, Dictionary<string, string> originals, Action<string, string> replace) {
        CheckPath(_receipt);
        var installed = File.Exists(_receipt);
        if (silk == null && !installed) return;
        if (silk != null && !Valid(silk)) throw new Failure("silkMissing");
        foreach (var path in Paths) {
            CheckPath(path);
            if (Directory.Exists(path)) throw new Failure("conflict", Path.GetFileName(path));
            if (File.Exists(path)) originals[path] = Sha256(path);
        }
        var prev = installed ? _json.Deserialize<Dictionary<string, string>>(File.ReadAllText(_receipt)) : null;
        if (installed && (prev == null || !prev.ContainsKey("original") || !prev.ContainsKey(Scripts) ||
            !originals.TryGetValue(_original, out var saved) || saved != prev["original"] ||
            (originals.TryGetValue(_scripts, out var live) && live != prev[Scripts] && live != saved)))
            throw new Failure("receipt");
        if (!installed && (originals.ContainsKey(_original) || !originals.ContainsKey(_scripts) ||
            Caches.Any(File.Exists))) throw new Failure("hornetConflict");
        foreach (var name in Files)
            if (originals.TryGetValue(Target(name), out var hash) &&
                (!installed || !prev.TryGetValue(name, out var old) || hash != old))
                throw new Failure("conflict", Path.GetFileName(name));
        if (silk == null) {
            replace(_scripts, _original);
            foreach (var path in Files.Select(Target).Concat(Caches).Where(File.Exists)) replace(path, null);
            replace(_original, null);
            replace(_receipt, null);
            return;
        }
        var root = Path.Combine(Path.GetFullPath(silk), Data);
        string Input(string name) => Path.Combine(root, "Managed", name + ".dll");
        string Temp(string name) => Path.Combine(work, "hi-" + Path.GetFileName(name));
        var original = installed ? _original : _scripts;
        File.WriteAllText(Temp(Scripts), Register(original));
        if (!installed) replace(_original, _scripts);
        replace(_scripts, Temp(Scripts));
        using (var resolver = new StrictAssemblyResolver(Directory.GetFiles(_managed, "*.dll"))) {
            var assemblies = PrefixInputs.Select(n => resolver.Read(Input(n))).ToList();
            AssemblyPrefixer.Prefix("Silksong", assemblies);
            foreach (var assembly in assemblies) resolver.Register(assembly);
            foreach (var assembly in assemblies) assembly.Write(Temp(assembly.Name.Name + ".dll"));
        }
        foreach (var name in Dependencies) File.Copy(Input(name), Temp(name + ".dll"));
        foreach (var pair in _plan.hornet) {
            var module = Path.Combine(_package, "Hornet", pair.Key);
            CheckPath(module);
            File.Copy(module, Temp(pair.Key));
            if (Sha256(Temp(pair.Key)) != pair.Value) throw new Failure("payload", pair.Key);
        }
        using (var mod = AssemblyDefinition.ReadAssembly(Temp("HornetInHallownest.dll")))
            File.WriteAllText(Temp(Fingerprint), File.ReadAllText(Path.Combine(root, "boot.config")) + "\nmod " + mod.Name.Version);
        var config = ReadConfig(Target(Settings));
        config["SilksongPath"] = Path.GetFullPath(silk);
        if (!config.ContainsKey("StartAsHornet")) config["StartAsHornet"] = false;
        File.WriteAllText(Temp(Settings), _json.Serialize(config));
        replace(Target(Settings), Temp(Settings));
        var receipt = new Dictionary<string, string> { ["original"] = originals[original], [Scripts] = Sha256(Temp(Scripts)) };
        foreach (var name in Files) {
            receipt[name] = Sha256(Temp(name));
            replace(Target(name), Temp(name));
        }
        File.WriteAllText(Temp(Receipt), _json.Serialize(receipt));
        replace(_receipt, Temp(Receipt));
    }
}
