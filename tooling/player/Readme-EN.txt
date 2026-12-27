Hollow Knight Seamless Co-op · Windows Steam public beta · @VERSION
Game 1.5.12620 | Use compatible co-op builds

Steam on Windows · Setup package
1. Close the game and any mod managers. Wait until Steam Cloud is up to date. If it reports a conflict, keep both versions and stop. Keep your usual Windows account, saves and Cloud setting.
2. Check the source and archive hash. Extract everything to a local folder outside the game. Do not run from inside the archive. Requires 64-bit Windows and .NET Framework 4.7.2 or newer.
3. Open Setup.exe in the standard package and choose your language. Check the detected folder. If needed, click Browse and select the Hollow Knight folder shown by Steam under Manage → Browse local files.
4. Click Install. If Setup already manages this installation, choose Update in the same folder. The initial spectator index takes a few minutes. Updates reuse a valid index. Setup uses Build/Reader locally. You do not need to install Python.
To repair missing mod files, extract the full kit again and click Update in the original folder. Review any dependency list before approving backup and replacement.
5. Click Play in Steam. Look for @VERSION at the top left of the title screen. No commands or launch options are needed.

Updating from rc.24
Use the full package for your first update from rc.24 and for every Nexus update. This offline method also works for later GitHub versions. Close the game, extract the new full package, run Setup.exe and choose Update for the same game folder. Keep the backup. If interrupted, run Setup again before playing.

In-game updates for the GitHub public beta
Starting with rc.25, the mod checks the GitHub API for stable releases and prereleases by default when the title screen is idle. This check sends no player data. Under Options → Mods → Hollow Knight Seamless Co-op → Mod updates, you can turn off Check at startup or Test releases independently.
On the title screen, choose Seamless Co-op → Mod updates. The button reads Update available if a newer version is found. Review the version and size, then choose Download update. After verification, choose Quit and install to confirm separately or Later to keep playing.

If an earlier test used special launch options, finish that test using its original instructions before installing. Use only one installation method. Manual package users can skip to “Manual package only” below.

Play together
Choose Seamless Co-op. Your nickname defaults to your saved name or an available Steam display name. Use different nicknames. If prompted, the host enables Full Sync under Hosting options in the mod menu.

Host via Steam → Host privately · Invite only → select a Co-op Save. Choose Create save and host or Continue and host. To start from a vanilla save, copy it to an empty slot first. Once in game, pause and select Teammates → Invite via Steam. If nothing opens, check that the Steam overlay is enabled.

As a guest, accept the Steam invitation, then choose Review Steam invitation → Accept invitation in Seamless Co-op. Allow the opening sequence to finish. Request a new invitation after reopening. Readiness is optional. No address or port is required for Steam.

Direct IP play
Use IP connection to host on a port. Choose Host via Steam + IP to allow both methods. In game, open Pause → Teammates → Game code. Give your friend the host address, port and code privately. Guests enter all three and choose Connect. Recent rooms fills the address and port only. If the code fails, check with the host before trying again.
You can play together in all 11 game languages. Setup remembers its own language choice. Use a separate Co-op Save for testing. Only testers need the checklist in the standard package’s Qualification folder.

Help & feedback
On the title screen choose Seamless Co-op → Help & feedback → Save report. If the game won’t start, open Diagnostics.exe in the extracted package. Choose Preview report, then Save report. Use Open reports folder to inspect report.txt in the ZIP. Nothing is sent. If you choose to share the ZIP, describe where you were, what you did, what you expected and what happened. Never attach logs or saves.
During play use Pause → Teammates → Ready check → Connection details → Help & feedback. To compare a shared incident, save a report on each affected computer and note roughly when it happened.
In a session open the pause menu and choose Teammates → Ready check → Connection details → Help & feedback.

Saves
Start Game opens your original saves. If you played solo with an earlier version, choose Earlier solo saves (Seamless Co-op) to continue those saves. Choose Copy a vanilla save in an empty co-op slot to import a copy without changing the original. The two saves then progress independently.
Your co-op identity, settings, separate slots and hosted Co-op Saves are in %LOCALAPPDATA%\SeamlessCoopSteam\Profile. Keep each player's folder private and back it up with the game closed. Steam Cloud still handles vanilla data and does not back up this folder. Achievements and some system preferences can be shared.

Teammates and signals
Pause > Teammates > Gear shows health, Soul, Nail upgrades, notches and equipped charms. Options → Mods → Hollow Knight Seamless Co-op → Personal settings lets you turn on off-screen arrows. Open Signals there to remap controls or mute signal sounds. You still receive signals if you turn off sending.
1 ↑ Rally   2 ← Heal   3 → Attack   4 ↓ Question mark
Hold L3 and flick the right stick. Center it before the next signal. Release L3 to close. Heal is a request only.
Signals from other rooms briefly point toward the sender’s room, even without a map or compass. If the direction is unknown, you still see who sent the signal.
Open your own map to see names and shared pins in visible rooms. Both Knights need Wayward Compass by default. Hosts can change this under Hosting options → Teammates on map. Only the owner spends or removes their pins.

Spectating and appearance
Pause → Teammates → Spectate follows a living teammate in this room or a supported exploration room. Your Knight stays behind and can take damage. Use the switch and exit buttons shown on screen. Dreams, cinematics, Pantheons and additional scenes are unsupported. Some scenery or effects may differ. Boss rooms may show only part of the fight. If a teammate stops sending updates for eight seconds, you switch to another available teammate or leave spectator view.

Friendly knockback and matches
After hosting, open Options → Mods → Hollow Knight Seamless Co-op to change Friendly knockback or Allow catch-up. When allowed, guests can preview and confirm catch-up from Teammates while seated at a bench. Friendly knockback starts off. Exploration only excludes Knights in encounters. When enabled, side slashes push grounded teammates, including those using Focus. Spikes and other hazards still hurt.
In an ordinary room choose Pause → Teammates → Start a match. When it is safe, the invitation opens automatically. Choose Join or Decline. If you back out, reopen it from Pause → Teammates before time runs out. The countdown requires at least two players. Duel or play a free-for-all until one Knight remains. Each Knight has temporary health and Soul. Start with 33 Soul. A Nail swing or Nail Art that hits one or more opponents earns 11, up to 99. Spells do not earn Soul. Spend it on spells or Focus to restore your own match health, even if your normal masks are full. These resources disappear when you leave. Enemies and hazards still deal real damage. After elimination use the on-screen controls to switch targets. Conceding, leaving the room or disconnecting forfeits this match.

Open Options → Mods → Hollow Knight Seamless Co-op → Appearance. Choose a cloak color to adjust its shade. Skin appears when a custom skin is installed. Cycle back to Original to use your cloak. Turning off Teammate skins only changes your view.
To add a skin, put a folder containing Knight.png in hollow_knight_Data\Managed\Mods\SeamlessCoop\CustomKnight. Existing Mods\CustomKnight\Skins and Mods\Disabled\CustomKnight\Skins folders also work. No extra mod is required. Use only skins you may share. Selecting one sends its supported PNG sheets to teammates who request it. A large skin may take time to appear. Missing or unsupported sheets use the existing look. This build supports the Knight and attached sprites, not custom HUDs or every effect.
Close the game before clearing the optional cache at %LOCALAPPDATA%\SeamlessCoop\AtlasCache. Keep the separate save profile intact.

Uninstall and conflicts
Close the game. Use the same or a newer Setup.exe, choose Uninstall and confirm. This restores the backed-up dependencies. Keep SeamlessCoop-Backup in the game folder. Your co-op profile and earlier solo saves are retained.
Stop on a modified file or conflict. Do not force an overwrite. If a different Modding API is installed, use its original manager to restore the supported stock files first. Do not also load HKMP, HKMultiplayerMOD or another multiplayer runtime. Other mods are never disabled automatically. Compatibility must be checked individually. Do not let Lumafly switch or update this installation's API.

Manual package only
Extract the whole archive outside the game. Open Platform\Setup.exe and click Prepare. Then copy only the adjacent SeamlessCoop folder into hollow_knight_Data\Managed\Mods, creating Mods if necessary. Check for Mods\SeamlessCoop\HKMP.dll before pressing Play in Steam. Do not import the entire archive into a mod manager. The manual package also needs the isolated API. Dropping DLLs onto a generic API will not provide isolation. Use Platform\Setup.exe to update or uninstall. If interrupted, keep the backup and working files and do not launch the game.

Licenses and development
Keep LICENSE, THIRD_PARTY.md, docs/licenses, tooling/repacker and the included source (Source.zip on GitHub or the Source folder on Nexus). HKMP and SSMP use LGPL 2.1 or later. Adaptations from HKMultiplayerMOD retain MIT credit. Setup generates patched assemblies locally using your Steam files. No game binaries are included. See BUILD.txt in the source.
