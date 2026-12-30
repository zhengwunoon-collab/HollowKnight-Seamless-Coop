using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
namespace SeamlessCoop.Setup;

internal static partial class PlatformBuild {
    private const string Getter = "System.String UnityEngine.Application::get_persistentDataPath()";

    internal static void Redirect(string input, string output, string profile) {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(input));
        using var assembly = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { AssemblyResolver = resolver });
        var module = assembly.MainModule;
        var target = new MethodDefinition("SeamlessProfileDirectory",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.String);
        module.GetType("Platform").Methods.Add(target);
        var il = target.Body.GetILProcessor();
#if MAC_HELPER
        // A .NET 8 installer cannot import System.Private.CoreLib into Unity's Mono player.
        TypeReference Core(string name, string ns = "System") =>
            new(ns, name, module, module.TypeSystem.CoreLibrary);
        var environment = Core("Environment");
        var folder = Core("SpecialFolder", "");
        folder.DeclaringType = environment;
        folder.IsValueType = true;
        var get = new MethodReference("GetFolderPath", module.TypeSystem.String, environment);
        get.Parameters.Add(new ParameterDefinition(folder));
        var combine = new MethodReference("Combine", module.TypeSystem.String, Core("Path", "System.IO"));
        combine.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        combine.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        il.Emit(OpCodes.Ldc_I4, (int) Environment.SpecialFolder.LocalApplicationData);
        il.Emit(OpCodes.Call, get);
        il.Emit(OpCodes.Ldstr, profile);
        il.Emit(OpCodes.Call, combine);
#else
        il.Emit(OpCodes.Ldc_I4, (int) Environment.SpecialFolder.LocalApplicationData);
        il.Emit(OpCodes.Call, module.ImportReference(typeof(Environment).GetMethod("GetFolderPath",
            new[] { typeof(Environment.SpecialFolder) })));
        il.Emit(OpCodes.Ldstr, profile);
        il.Emit(OpCodes.Call, module.ImportReference(typeof(Path).GetMethod("Combine", new[] { typeof(string), typeof(string) })));
#endif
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
}
