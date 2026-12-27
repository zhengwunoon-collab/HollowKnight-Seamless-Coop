# [下载完整安装包 · Download Setup for Windows x64](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.35/SeamlessCoop-Setup-0.5.0-rc.35.zip)

**NOON · Public Beta 0.5.0-rc.35 · Steam 1.5.12620 · 2–6 人 / players**

**更新前请关闭游戏，各自备份 `%LOCALAPPDATA%\SeamlessCoopSteam\Profile`。所有队友都要更新。**<br>
**Close the game and back up the profile above on each PC. Everyone needs the update.**

- **GitHub rc.30**　标题画面选 **无缝联机 → 模组更新 → 下载更新 → 退出并安装**，无需读档。<br>
  From the title screen, choose **Seamless Co-op → Mod updates → Download update → Quit and install**.
- **首次安装、同版本号私测包或无法在线更新**　完整解压上方安装包，运行 `Setup.exe`，在游戏目录选择安装或更新，再从 Steam 启动。<br>
  **New install, private build with the same version number or no online update?** Extract the full ZIP, run `Setup.exe`, install or update in your game folder, then launch from Steam.

[中文指南](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/blob/main/README.zh-CN.md) · [English guide](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop#readme) · [SHA-256](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.35/SHA256SUMS-0.5.0-rc.35.txt)

## 自 rc.30 以来的变化 · Changes since rc.30

- 修复进入已有人停留的房间时，暗影因游戏资源尚未就绪而没有出现的问题。旧档恢复需要有效的个人暗影记录。
- 改进辐光和无上辐光交接时的平台、虚空上升和攀升检查点恢复。已开始攀升的战斗中，存活玩家重进时使用已抵达的检查点。
- 修复部分玩家仍在连接时房主结束房间留下网络线程的问题。改善生成过大量敌人和物件的房间里，后来者收到的同步数据。建议全员更新。
- 标题页空闲时，网络检查失败会在 15 秒和 60 秒后重试。按渠道保留最多 72 小时的已验签提示。新旧版混用时也会提醒。旧房主通过聊天接收提示，全房可见，使用发送方的语言。关闭自动检查可停止发送。提示不会自动安装更新。备用页面只提供已签名的版本信息。
- 改进二见大黄蜂的迟到入场与战后对话。失败冠军团灭后，场外的队友可接手新一轮战斗。修正部分梦境战血条、提示遮挡和死亡观战后复活位置。
- 修正部分远程敌人追击与开火目标不一致、失去目标时发射异常，以及灵魂圣所部分隐藏敌人的接触判定。
- 改进残破容器战后开门、粪虫防御者的水泵与跨图机关同步、藤蔓平台和参战者成就判定。旧档恢复依赖已记录的击败或机关进度，无法凭队友进度补发个人奖励。
- 双方都支持新版直连时，乱序到达的房间数据可按顺序重组，减少等怪时间。掉线诊断增加黑冲拾取、超时、离开和重连记录，只在本机导出。
- 修正部分跨图观战贴图。安装与修复会检查场景数据，诊断能识别缺失或空索引。更新时更严格地检查安装版本和缺失文件。联机失败会区分模组、游戏、额外模组和房间码问题。

黑冲拾取时队友掉线、失败冠军重进秒死、灵魂圣所的“错误”隐形和 Steam 实际成就解锁仍需验证。若有人掉线，请全员立即用 Diagnostics.exe 保存报告，记下时间、谁拿了黑冲、谁先掉线和连接方式。请勿公开原始日志、存档或房间码。

- Fixed a case where a Shade did not appear because the room received its record before the native prefab was ready. Recovery requires an existing personal Shade record.
- Improved platforms, void rise and climb checkpoints when control of Radiance or Absolute Radiance changes hands. Living players returning during the climb can use an established checkpoint.
- Fixed a server listener that could remain active when closing a room during connection. Improved catch-up in rooms with a long history of spawned enemies and objects. Update the whole party for best results.
- Idle title-screen checks retry after 15 and 60 seconds on network failure. Verified notices can be cached for up to 72 hours per channel. Mixed-version parties can also see reminders. An older host receives a room-wide chat message in the sender’s language. Turning off automatic checks stops you sending these reminders. Notifications do not install updates. The fallback page carries signed version information only.
- Improved late entry and post-fight dialogue for Hornet Sentinel. After a Failed Champion wipe, players outside the arena can take over a fresh attempt. Addressed missing Dream Boss bars, overlapping spectator prompts and revival position drift.
- Fixed pursuit and firing targets diverging in some ranged enemies, firing after a target disappears and some hidden contact hazards in Soul Sanctum.
- Improved Broken Vessel exits, Dung Defender pump and cross-room switch propagation, vine platforms and achievement eligibility for participants. Recovery relies on an existing defeat or switch record. A teammate’s progress alone cannot restore personal rewards.
- On direct connections between supporting builds, out-of-order room data can be reassembled to reduce enemy loading delays. Local diagnostics now record Shade Cloak acquisition, timeouts, departures and reconnection events. Reports are never uploaded automatically.
- Fixed some cross-room spectator textures. Setup checks local scene data and diagnostics detect empty or missing indexes. Installation checks guard against replacing the wrong version when files are missing. Connection messages distinguish mod, game, add-on and room code problems.

We still need reports on peers disconnecting during Shade Cloak acquisition, instant death on Failed Champion re-entry, invisible Mistakes and actual Steam achievement unlocks. After a disconnect, have each player save a report with Diagnostics.exe. Note the time, who took Shade Cloak, who disconnected first and how you connected. Keep raw logs, saves and room codes private.

[反馈问题 · Report a problem](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/issues/new)

- [Manual ZIP · 手动安装包](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.35/SeamlessCoop-Manual-0.5.0-rc.35.zip) is an alternative for a new installation. Run `Platform\Setup.exe` first. Files starting with `Update-` are for the in-game updater only.<br>
  手动安装请先运行 `Platform\Setup.exe`，与完整安装包二选一。`Update-` 开头的文件只供游戏内更新器使用。

---

**Help NOON heal up · 帮助NOON回回血**：[Patreon](https://www.patreon.com/cw/NOONZ666/membership) · [爱发电](https://ifdian.net/a/NOONZ666)

Support is optional. All releases are free for everyone. · 赞助自愿，所有版本同步免费开放。
