using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using static SeamlessCoop.Setup.GameFiles;

namespace SeamlessCoop.Setup;

// Same PR164 post-build and early redirection as the qualified Profile.ps1.
// No game-derived assemblies are included in the distribution.
internal static class PlatformBuild {
    internal const string Views = Hkmp.Support.ViewIndex.FileName;
    internal const string Profile = @"SeamlessCoopSteam\Profile";
    internal const string ModDir = @"Mods\SeamlessCoop\";
    private const string Getter = "System.String UnityEngine.Application::get_persistentDataPath()";

    private static void Redirect(string input, string output) {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(input));
        using var assembly = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { AssemblyResolver = resolver });
        var module = assembly.MainModule;
        var target = new MethodDefinition("SeamlessProfileDirectory",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.String);
        module.GetType("Platform").Methods.Add(target);
        var il = target.Body.GetILProcessor();
        il.Emit(OpCodes.Ldc_I4, (int) Environment.SpecialFolder.LocalApplicationData);
        il.Emit(OpCodes.Call, module.ImportReference(typeof(Environment).GetMethod("GetFolderPath",
            new[] { typeof(Environment.SpecialFolder) })));
        il.Emit(OpCodes.Ldstr, Profile);
        il.Emit(OpCodes.Call, module.ImportReference(typeof(Path).GetMethod("Combine", new[] { typeof(string), typeof(string) })));
        il.Emit(OpCodes.Ret);

        var expected = new HashSet<string> {
            "DesktopPlatform::Awake", "Platform::get_UserDataDirectory", "GameManager::ModdedSavePath",
            "Modding.Mod::GetGlobalSettingsPath", "Modding.ModHooks::.cctor",
            "Modding.Logger::InitializeFileStream", "Modding.Logger::ClearOldModlogs", "Modding.Logger::.cctor",
            "ConfigManager::.cctor", "INIParser::Open", "HutongGames.PlayMaker.Actions.TakeScreenshot::OnEnter"
        };
        foreach (var type in module.GetTypes())
        foreach (var method in type.Methods.Where(m => m.HasBody))
        foreach (var call in method.Body.Instructions) {
            if (call.OpCode != OpCodes.Call || call.Operand is not MethodReference m || m.FullName != Getter) continue;
            if (!expected.Remove(type.FullName + "::" + method.Name)) throw new Failure("isolation");
            call.Operand = target;
        }
        if (expected.Count > 0) throw new Failure("isolation");
        assembly.Write(output);
        using var checkedCopy = AssemblyDefinition.ReadAssembly(output);
        if (checkedCopy.MainModule.GetMemberReferences().Any(r => r.FullName == Getter)) throw new Failure("isolation");
    }

    // An active second multiplayer runtime, or a mod bypassing Platform's root,
    // cannot share the save-isolation guarantee. Never move or disable a mod.
    internal static bool Conflicts(string file) {
        if (new[] { "HKMP", "HKMultiplayer", "HKMultiplayerMOD", "HollowKnightCoop" }
            .Contains(Path.GetFileNameWithoutExtension(file), StringComparer.OrdinalIgnoreCase)) return true;
        try {
            using var dll = AssemblyDefinition.ReadAssembly(file);
            return dll.MainModule.GetMemberReferences().Any(m => m.FullName == Getter ||
                m.DeclaringType?.FullName == "Steamworks.SteamRemoteStorage") ||
                new[] { "HKMP", "HKMultiplayer", "HKMultiplayerMOD", "HollowKnightCoop" }
                    .Contains(dll.Name.Name, StringComparer.OrdinalIgnoreCase);
        } catch (BadImageFormatException) {
            return false; // Native dependencies have no managed metadata.
        }
    }

    internal static Dictionary<string, string> Prepare(string root, Plan plan, string work, Func<string, string> original,
        Action preparingViews) {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string InBuild(string name) => Path.Combine(work, name);
        foreach (var entry in plan.vanilla) {
            var source = original(entry.Key);
            if (!File.Exists(source) || Sha256(source) != entry.Value) throw new Failure("version", entry.Key);
            File.Copy(source, InBuild(entry.Key));
        }
        foreach (var entry in plan.files) {
            if (entry.Key.StartsWith("Build/Reader/", StringComparison.Ordinal)) continue;
            var src = plan.manual && entry.Key.StartsWith("Mod/")
                ? Path.Combine(root, "..", "SeamlessCoop", Path.GetFileName(entry.Key))
                : Path.Combine(root, entry.Key);
            if (!File.Exists(src) || Sha256(src) != entry.Value) throw new Failure("payload", entry.Key);
            var name = Path.GetFileName(src);
            if (entry.Key.StartsWith("Mod/")) {
                files.Add(ModDir + name, src);
            } else {
                File.Copy(src, InBuild(name));
                if (entry.Key.StartsWith("Runtime/")) files.Add(name, InBuild(name));
            }
        }
        void Tool(string tool, string args, string executable = null) {
            using var process = Process.Start(new ProcessStartInfo(executable ?? InBuild(tool + ".exe"), args) {
                WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true
            });
            process.WaitForExit();
            if (process.ExitCode != 0) throw new Failure("build", tool);
        }
        var data = Directory.GetParent(original("TeamCherry.TK2D.dll")).Parent.FullName;
        foreach (var name in new[] { "globalgamemanagers", "globalgamemanagers.assets", "resources.assets", "resources.assets.resS" })
            if (!File.Exists(Path.Combine(data, name))) throw new Failure("version", name);
        var current = Path.Combine(data, "Managed", Views);
        bool CurrentViews() {
            if (!File.Exists(current)) return false;
            using var file = new BinaryReader(File.OpenRead(current));
            if (file.BaseStream.Length <= 8 || file.ReadUInt32() != 0x3232324d) return false;
            file.BaseStream.Position = 0;
            try {
                // A receipt proves ownership, not that every directory entry
                // is readable. Use the spectator's bounded reader before reuse.
                Hkmp.Support.ViewIndex.Read(file);
                return true;
            } catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {
                return false;
            }
        }
        if (CurrentViews()) {
            // Installer has already verified the receipt and exact base game.
            files.Add(Views, current);
        } else {
            preparingViews?.Invoke();
            const string prefix = "Build/Reader/";
            var reader = Path.Combine(root, "Build", "Reader");
            // This directory is an executable dependency. Reject additional importable
            // files and links as well as missing or changed modules before running it.
            var expected = new HashSet<string>(plan.files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)));
            foreach (var path in Installer.Files(reader)) {
                var name = prefix + path.Substring(reader.Length + 1).Replace('\\', '/');
                if (!expected.Remove(name) || Sha256(path) != plan.files[name]) throw new Failure("payload", name);
            }
            if (expected.Count != 0) throw new Failure("payload", expected.First());
            var script = Path.Combine(reader, "prepare_views.py");
            var generator = Path.Combine(reader, "TypeTreeGeneratorAPI.dll");
            Tool("prepare_views.py", $"-I -B \"{script}\" \"{data}\" --generator \"{generator}\" --output {Views}",
                Path.Combine(reader, "python.exe"));
            files.Add(Views, InBuild(Views));
        }
        const string core = "Assembly-CSharp.dll";
        const string lang = "TeamCherry.Localization.dll";
        Tool("PrePatcher", core + " Assembly-CSharp-patched.dll");
        File.Copy(InBuild("Assembly-CSharp-patched.dll"), InBuild(core), true);
        Tool("MonoMod.Patcher", lang);
        File.Copy(InBuild("MONOMODDED_" + lang), InBuild(lang), true);
        Tool("MonoMod.Patcher", core);
        Tool("PostPatcher", "MONOMODDED_Assembly-CSharp.dll Assembly-CSharp-postpatched.dll");
        Redirect(InBuild("Assembly-CSharp-postpatched.dll"), InBuild("isolated.dll"));
        files.Add(lang, InBuild(lang));
        foreach (var name in plan.hooks) {
            Tool("MonoMod.RuntimeDetour.HookGen", "--private " + name);
            files.Add("MMHOOK_" + name, InBuild("MMHOOK_" + name));
        }
        files.Add(core, InBuild("isolated.dll"));
        return files;
    }
}
