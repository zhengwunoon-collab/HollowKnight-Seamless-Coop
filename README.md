<h1 align="center">Hollow Knight Seamless Co-op<br>空洞骑士无缝联机</h1>

<p align="center">
  <a href="https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/stats/"><img src="https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/downloads.svg" height="19" alt="Total ZIP downloads"></a>
  <a href="https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases"><img src="https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/version.svg" height="19" alt="Latest version"></a>
  <a href="https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/stargazers"><img src="https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/stars.svg" height="19" alt="GitHub Stars"></a>
</p>

<p align="center">
  <a href="https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/"><img src="docs/download.svg" width="480" alt="下载完整安装包 · Download Setup for Windows x64 (ZIP)"></a>
</p>

<p align="center">
  <strong><a href="https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/">下载最新版 · Download ZIP</a></strong> · <a href="https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases">备用下载 / Releases</a>
</p>

<p align="center">
  <strong>💜 帮 NOON 回回血 · Support NOON</strong><br>
  <a href="https://ifdian.net/a/NOONZ666"><strong>⚡ 爱发电</strong></a>　·　<a href="https://www.patreon.com/cw/NOONZ666/membership"><strong>🧡 Patreon</strong></a><br>
  <sub>所有版本同步免费开放，赞助完全自愿。 · All releases are free for everyone. Support is optional.</sub>
</p>

**2–6 人联机**　关闭游戏，完整解压，运行 `Setup.exe`，从 Steam 启动。 [中文安装与联机指南](README.zh-CN.md)

**2–6 players**　Close the game, extract all files, run `Setup.exe`, then launch from Steam. [Installation guide](#install-or-update)

> **找不到 Setup.exe？** 绿色 **Code → Download ZIP** 下载的是源码。请点上方安装包按钮。<br>
> **Missing Setup.exe?** The green **Code → Download ZIP** gives you source code. Use the Setup button above.

[常见问题](FAQ.zh-CN.md) · [FAQ](FAQ.md) · [What's new](CHANGELOG.md) · [SHA-256](https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/checksums/) · [Report a bug](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/issues/new/choose)

Play the original **Hollow Knight** with up to six Knights. Split up to explore, then regroup for a boss. The host keeps the world. Each player keeps their own character, equipment and Geo in that campaign. This unofficial mod is by **NOON**.

**Windows** · Each player needs Steam Hollow Knight 1.5.12620, Windows x64, .NET Framework 4.7.2 or newer and the same mod version.

**rc.38** adds Direct IP invitations, improves teammate travel and character switching, and fixes missed Godhome access, personal pickups and combat sync. Please update the whole party. [Changes and recovery steps for older campaigns](CHANGELOG.md)

## Install or update

**[Experimental macOS download](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.37)** · Choose the macOS test ZIP on the release page. Follow its README for manual installation and updates. Real Mac hardware validation is pending. Use a separate test account and saves.

**Playing as Hornet for the first time?** Install Silksong locally, remove any standalone Hornet in Hallownest installation, then select Hornet in the full Windows Setup above. The updater will keep the installed component current. Friends playing as the Knight can join without Silksong.

**Updating GitHub rc.37, rc.36, rc.35 or rc.30?** Back up your profiles. On the title screen, choose **Seamless Co-op → Mod updates → Download update → Quit and install**. You can update without loading a save. Installed Hornet components are preserved.

**Played a private build with the same version number?** Download the full ZIP above, run `Setup.exe` and choose **Update** in the same game folder.

**Use the full Setup ZIP** for a first install, rc.24, offline updates or installation conflicts. Download it also if you need the new standalone `Setup.exe` or `Diagnostics.exe`. In-game updates leave the extracted tools unchanged.

1. Close the game and any mod managers. Wait for Steam Cloud to finish. If it reports a conflict, keep both copies and resolve it first. [Back up each player's co-op profile](#saves-and-privacy).
2. Extract the **entire Setup ZIP** outside the game folder. Run the new `Setup.exe` and confirm the game folder. Choose **Install** for a new installation or **Update** for an existing one.
3. Allow a few minutes for Setup to build the local scenery index. Launch from Steam and check that everyone sees the same mod version on the title screen.
4. Keep the extracted folder and `SeamlessCoop-Backup`. Use **Uninstall** in Setup to return to the original game.

Setup reuses matching dependencies. If it asks to replace a different version of `Mono.Cecil.dll`, review the list and confirm to back up the originals. Uninstalling with Setup restores them. If Setup still flags a modified game or a conflicting mod, use the original mod manager to restore the game or disable the conflict. Keep only one multiplayer mod active.

<details>
<summary>Advanced · Manual installation</summary>

**[Manual ZIP](https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/manual/)** — For a new manual installation, run `Platform\Setup.exe` → **Prepare**, then copy the adjacent `SeamlessCoop` folder into `hollow_knight_Data\Managed\Mods`. Pick one installation method. Copying the DLL alone skips save isolation. Files beginning with `Update-` are for the in-game updater. GitHub's source archives are for developers.

</details>

## Future updates

By default, once the title screen is idle, the mod checks GitHub's public Releases API for **both test and stable releases**. GitHub is the only source. The updater uses no account token and sends no player information, saves or logs.

- Open **Seamless Co-op → Mod updates** to check manually or review an offer. Choose **Download update** to fetch only changed mod files. The updater verifies the Ed25519 signature on the manifest and each file's SHA-256 checksum.
- Confirm **Quit and install** separately or choose **Later**. If GitHub is unavailable, you can keep playing. For recovery or a platform change, use the latest full Setup.
- Under **Options → Mods → Hollow Knight Seamless Co-op → Mod updates**, turn off **Check at startup** to stop automatic checks or **Test releases** for stable releases only.

## Play together

- **Host** — Select **Seamless Co-op → Host via Steam → Host privately · Invite only**. Create or continue a Co-op Save. In game, use **Pause → Teammates → Invite via Steam**.
- **Guest** — Accept the Steam invite, then select **Review Steam invitation → Accept invitation** in the co-op menu. Use distinct nicknames. A reopened session needs a fresh invite.
- **Direct IP**. The host selects **Create Room**. In game, open **Pause → Teammates → Invitation**, check the address and send the copied invitation privately. Teammates select **Join Room → Paste Invitation**, check the destination and choose **Connect**. Manual entry accepts the host address, port and room code.
- **Regroup**. The host can enable **Teammate teleport** per campaign. It starts off. Choose **Pause → Teammates → Warp** in eligible areas. Your teammate can be running or jumping if there is safe ground nearby. Wait three seconds after taking damage to travel or switch characters. Encounters, duels and death spectating still block both actions. Carrying an intact Delicate Flower prevents travel.
- **Find your Knight** — Enable **Personal settings → Mark my Knight** for a small gold arrow that only you see.
- **Signals** — Press 1 to rally, 2 to request healing, 3 to attack or 4 for a question mark. On a controller hold L3 and flick the right stick up, left, right or down respectively. Center it between signals. Remap or mute them in **Personal settings → Signals**. Signals from other rooms point toward the sender when a direction is available, even without a map or Compass.
- **Teammates** — Inspect gear, give Geo or spectate. Your Knight can still take damage while you watch. Friendly knockback and voluntary matches are optional. Match health and Soul are temporary. Enemies and hazards still hurt.

## Saves and privacy

- **Start Game** reads and writes the original save slots. If prompted, choose **Original game saves** or **Earlier solo saves (Seamless Co-op)**. The two sets stay separate even if they use the same slot number.
- **Seamless Co-op** keeps campaigns separate. To start a new campaign with existing progress, choose **Copy a vanilla save** in an empty co-op slot. The original and its backups stay untouched. Later progress is independent.
- With the game closed, back up `%USERPROFILE%\AppData\LocalLow\Team Cherry\Hollow Knight` and `%LOCALAPPDATA%\SeamlessCoopSteam\Profile`. The second folder holds your co-op identity, settings, campaigns and earlier solo saves. Keep it private. Steam Cloud does not back it up. Uninstalling leaves both folders intact. Achievements and some preferences may be shared.

If you select a custom skin, supported PNG sheets can be sent to requesting teammates. Use only artwork you have permission to share. Stay with the original appearance to avoid sharing custom art.

In crowded rooms, open **Options → Mods → Hollow Knight Seamless Co-op → Personal settings**. Adjust **Teammate transparency** (0–80%, default 0%) next to **Mark my Knight**. Only your view changes.

## Limits and help

- Campaign coverage is incomplete. Keep a backup before irreversible choices. Large parties, other mods, different game builds and individual network routes can behave differently.
- Cross-room spectating covers supported gameplay rooms. Dreams, cinematics and Pantheons are excluded. Scenery and boss effects may differ.
- If an invite fails, check both versions and the Steam overlay, then invite again. If Setup stops, keep backups and retry Setup with the game closed before launching.
- Use **Seamless Co-op → Help & feedback → Save report** or run `Diagnostics.exe` if the game cannot start. Review `report.txt` in the ZIP. The tool never sends a report automatically. [Open an issue](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/issues/new/choose) with versions, host/guest role, connection method, room, steps, expected and actual behavior. Share only information you are comfortable making public. Omit saves, raw logs, addresses, codes and identities.

## Source and credits

[Build instructions](BUILD.md) · [Release notes](RELEASE.md) · [License](LICENSE) · [Third-party notices](THIRD_PARTY.md)

[Release history](CHANGELOG.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md)

A modified HKMP fork with SSMP transport adaptations (LGPL-2.1-or-later), MIT-licensed work from HKMultiplayerMOD and the Hollow Knight Modding API. Individual components retain their licenses. Hollow Knight belongs to Team Cherry. This independent project is unaffiliated with Team Cherry or Valve.

## Support NOON · 帮 NOON 回回血

I wanted to explore Hallownest with friends and still get lost on my own. That’s why we can take different paths, send a rally signal at a boss door, and meet up for the fight.

If that sounds like a night you’ve had with friends, you can treat me to a cup of tea. I’m maintaining Hollow Knight Seamless Co-op and working on co-op for Silksong. Thanks for playing! Everyone gets each beta and update for free at the same time.

[🧡 Patreon](https://www.patreon.com/cw/NOONZ666/membership) · [⚡ 爱发电](https://ifdian.net/a/NOONZ666)
