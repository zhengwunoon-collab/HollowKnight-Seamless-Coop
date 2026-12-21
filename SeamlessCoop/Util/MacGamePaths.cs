#if HK_MAC
using System;
using System.IO;

namespace Hkmp.Util;

internal static class MacGamePaths {
    internal static string SaveDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "Application Support", "unity.Team Cherry.Hollow Knight");

    internal static string ManagedDirectory => Path.GetDirectoryName(typeof(global::GameManager).Assembly.Location);

    internal static string BundleContents => Directory.GetParent(ManagedDirectory).Parent.Parent.FullName;

    internal static string SteamLibrary(string bundleContents) => Path.Combine(bundleContents,
        "Plugins", "steam_api.bundle", "Contents", "MacOS", "libsteam_api.dylib");
}
#endif
