# Building Public Beta 0.5.0-rc.35

This source snapshot by NOON is for the rc.35 public beta. It contains the modified HKMP client and embedded host, SSMP adaptations, installer, updater and diagnostic sources, lockfiles, signal artwork, build inputs and third-party notices. You can build the mod from this checkout without original Git history or a signing key.

## Mod and embedded host

Use Windows x64, [SDK 8.0.428](https://dotnet.microsoft.com/download/dotnet/8.0) and your own **Steam Hollow Knight 1.5.12620** files. The expected references include the matching Modding API, MonoMod and MMHOOK assemblies. To obtain those, use the public beta Setup on a development installation, let it finish and use its prepared `hollow_knight_Data\Managed` folder. Keep these files private. Ordinary players can skip this page.

Run the following in PowerShell from the repository root. Set `$managed` to your own prepared directory. The GitHub build embeds the public updater pin.

```powershell
$managed = 'X:\your-game-folder\hollow_knight_Data\Managed'
$pin = (Resolve-Path -LiteralPath 'tooling/player/github-update/pin.txt').Path
$env:DOTNET_CLI_UI_LANGUAGE = 'en-US'
$env:EnableSourceLink = 'false'
$env:EmbedUntrackedSources = 'false'
$env:DeterministicSourcePaths = 'false'
dotnet build SeamlessCoop/SeamlessCoop.csproj -c Release -t:Rebuild "-p:GeneratedAssemblyInfoFile=obj\Release\netstandard2.1\HKMP.AssemblyInfo.cs" -p:HollowKnightUnity6=true "-p:References=$managed" "-p:SeamlessUpdatePin=$pin" -p:RestoreLockedMode=true
```

The output is `SeamlessCoop/bin/Release/netstandard2.1/HKMP.dll`. BouncyCastle.Cryptography 2.5.1 is pinned. The build does not deploy. Omit the `$pin` line and the `SeamlessUpdatePin` argument for a local build with update checks disabled. The [rc.25 source snapshot](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/tree/v0.5.0-rc.25) and its embedded `Source.zip` use `HKMP/HKMP.csproj`. When building the embedded copy, follow its own BUILD.txt. The assembly name remains HKMP.dll for compatibility with existing installs and plugins.

For testing, close the game, retain the original module and substitute your build in the development installation's `Managed\Mods\SeamlessCoop` directory. Keep the platform and dependencies intact. Restore the original module before running Setup to verify or remove the installation. Test network changes with matching peers.

## GitHub updater

- [pin.txt](tooling/player/github-update/pin.txt) contains the SHA-256 of the matching `SeamlessUpdate.exe` and a flag of `0` for a single source. The companion is unchanged from rc.25. Use the one in the rc.35 Setup ZIP. The mod checks its digest before launch.
- [policy.json](tooling/player/github-update/policy.json) contains the production public key, GitHub source and supported platform layout embedded in the companion. See [release.py](tooling/player/release.py) for the companion's build inputs. Both files are public. The private key is excluded from public builds. The raw public key has SHA-256 `d6fa75ca6c9d02ddf271241be02cdcd7a58b56661b223768e5b0591e0435be3c`.
- The companion resolves version tags only in the pinned repository. The release carries `Update-release.signed`, `Update-HKMP.bin` and `Update-BouncyCastle.Cryptography.bin`. The two binary assets are the original mod and dependency bytes in manifest order. Keep compatible companion and layout pins across incremental releases. A change to either requires a new full installer.
- The companion uses the public GitHub Releases API without credentials or player data. It verifies the Ed25519 signature on the release manifest and the length and SHA-256 of each changed file. Incremental updates cover `HKMP.dll` and `BouncyCastle.Cryptography.dll`. Changes to the updater, public key, distribution source or platform require a new full Setup.

## Optional Windows tools

The full packaging pipeline in [package.py](tooling/player/package.py) expects local verification reports. The public helper uses its compiler function and the [rc.35 Setup manifest](tooling/player/rc35-plan.json). Obtain the independent Setup ZIP from this release, verify its SHA-256, and extract it outside the checkout. Use Python 3.12 and the .NET Framework 4.7.2 reference assemblies (the 1.0.3 Microsoft.NETFramework.ReferenceAssemblies.net472 NuGet package, under `build/.NETFramework/v4.7.2`). Provide the directory containing `dotnet.exe` and the reference directory containing `mscorlib.dll`.

```powershell
python tooling/player/build_public.py "X:\extracted-setup" "X:\dotnet" "X:\net472-reference-directory" "X:\new-output"
```

This compiles Setup, Diagnostics and the manual preparation executable into a new directory. It does not install or launch them. Setup expects the full release payload alongside it. Keep the original layout and notices when testing, and keep modifications separate from official downloads. For changed payloads, update the matching manifest file hashes before compiling. Never bypass the game version or save isolation checks.

## Other components

- [BUILD.txt](BUILD.txt) is the build note included in Source.zip. Installation generates patched assemblies from local game files using [hk-modding/api](https://github.com/hk-modding/api/tree/468f579f25e63da2188f39fe5ece15c25d2854d7). Source inputs and compiler arguments for Setup and Diagnostics are in [package.py](tooling/player/package.py).
- Setup builds the spectator scenery index locally. [reader.py](tooling/player/reader.py) collects the pinned CPython runtime and wheels used by [prepare_views.py](tooling/player/prepare_views.py). See BUILD.txt and the [license notices](docs/licenses). Never distribute generated game data.
- [Scoped repacker build](tooling/repacker/README.md) · [Third-party credits](THIRD_PARTY.md) · [LGPL 2.1](LICENSE). This fork modifies networking, progression, combat, saves, controls and presentation. HKMP and SSMP retain LGPL-2.1-or-later terms. Recipients may modify and rebuild those components under those terms. Game files and third-party art are outside that grant.
- Setup and Manual include the same `Source.zip`. Use the project path above for both. Verify the source archive against the entry in the extracted kit’s SHA256SUMS.txt. Keep original line endings when rebuilding embedded resources.
