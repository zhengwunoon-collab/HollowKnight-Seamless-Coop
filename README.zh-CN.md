<h1 align="center">Hollow Knight Seamless Co-op<br>空洞骑士无缝联机</h1>

<p align="center">
  <a href="https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/stats/"><img src="https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/downloads-zh.svg" height="19" alt="累计下载次数"></a>
  <a href="https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases"><img src="https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/version-zh.svg" height="19" alt="最新版本"></a>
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

**2–6 人联机**　关闭游戏，完整解压，运行 `Setup.exe`，从 Steam 启动。所有人安装同一版即可。

> **找不到 Setup.exe？** 绿色 **Code → Download ZIP** 下载的是源码。请点上方安装包按钮。

[常见问题](FAQ.zh-CN.md) · [安装或更新](#安装或更新) · [邀请朋友](#邀请朋友) · [本次更新](CHANGELOG.zh-CN.md) · [文件校验](https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/checksums/) · [反馈问题](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/issues/new/choose) · [English](README.md)

**NOON** 制作的《空洞骑士》非官方联机模组。最多六名骑士可以一起推进战役，也可以分头探索、相约打 Boss。房主保存共同世界，每位玩家在该战役中保留自己的角色、装备和吉欧。

**Windows 版** · 每位玩家都需要自己的 Steam 版《空洞骑士》1.5.12620、64 位 Windows 和 .NET Framework 4.7.2 或更高版本。所有人请安装同一版模组。

**rc.38** 新增 IP 房间邀请，改进队友传送和黄蜂切换，修复部分神居准入、碎片漏领及战斗同步问题。建议全队一起更新。[更新内容和旧档恢复步骤](CHANGELOG.zh-CN.md)

## 安装或更新

**[macOS 实验版下载](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.37)** · 在发布页选择 macOS 测试包，按包内 README 手动安装和更新。尚未在实体 Mac 上验证，请使用独立测试账号和存档。

**首次启用黄蜂？** 在本机安装《空洞骑士：丝之歌》，移除独立安装的 Hornet in Hallownest，运行上方 Windows 完整安装包中的 `Setup.exe` 并勾选黄蜂。之后更新助手会一并更新已安装的组件。只玩小骑士的队友无需安装《丝之歌》。

**更新 GitHub 版 rc.37、rc.36、rc.35 或 rc.30？** 请先备份联机档案。在标题画面选择 **无缝联机 → 模组更新 → 下载更新 → 退出并安装**。无需读档。已启用的黄蜂组件会保留。

**用过同版本号的私测包？** 请下载上方完整包，运行 `Setup.exe`，在原游戏目录选择 **更新**。

**首次安装、从 rc.24 升级、离线更新或遇到安装冲突**，请下载完整安装包。需要新版 `Setup.exe` 或 `Diagnostics.exe` 时也请下载完整包，游戏内更新不会替换解压目录里的工具。

1. 关闭游戏和模组管理器，等 Steam 云同步完成。遇到云冲突请先保留两份数据并解决冲突。已有联机档案的玩家请先[各自备份](#存档和隐私)。
2. 将 **Setup 压缩包完整解压**到游戏目录以外。运行新版 `Setup.exe`，核对游戏目录。首次安装选“安装”，已安装的选“更新”。
3. 建立本机场景索引可能要几分钟。完成后从 Steam 启动，在标题画面确认所有人的模组版本一致。
4. 保留解压目录和游戏目录里的 `SeamlessCoop-Backup`。想回到原版时，在安装程序中选择“卸载”。

安装程序会复用相同版本的依赖文件。若提示替换 `Mono.Cecil.dll` 等文件，请核对列表，确认后会先备份再替换，卸载时恢复。若仍提示游戏文件已修改或模组冲突，请用原管理器还原游戏或停用冲突模组。只启用一个联机模组。

<details>
<summary>高级选项 · 手动安装</summary>

**[手动安装包](https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/manual/)** 适合想自己放置模组文件的玩家。首次安装时，先运行 `Platform\Setup.exe` 并点击“准备环境”，再把同级的 `SeamlessCoop` 文件夹复制到 `hollow_knight_Data\Managed\Mods`。两种安装方式选一种即可。单独复制 DLL 会跳过存档隔离。以 `Update-` 开头的文件仅供游戏内更新器使用，GitHub 的 Source code 供开发者使用。

</details>

## 后续更新

标题画面空闲后，模组默认会通过 GitHub 公开的 Releases API 检查**测试版和正式版**。更新只使用 GitHub，无需账号令牌，也不会上传玩家资料、存档或日志。

- 在“无缝联机 → 模组更新”里手动检查或查看新版本。点击“下载更新”后，只下载有变化的模组文件。更新器会验证清单的 Ed25519 签名，并逐个核对文件的 SHA-256。
- 下载后还需单独确认“退出并安装”，也可选“稍后再说”。连不上 GitHub 时仍可继续游戏。需要修复安装或更新运行环境时，请用新版完整安装包。
- 在“选项 → Mods → 空洞骑士无缝联机 → 模组更新”中，关闭“启动时检查更新”即可停用自动检查。只想接收正式版，可关闭“接收测试版”。

## 邀请朋友

- **房主**进入“无缝联机 → 通过 Steam 开房 → 私密开房 · 仅限邀请”，新建或继续联机存档。进游戏后选择“暂停 → 队友 → 通过 Steam 邀请”。
- **客机**先接受 Steam 邀请，再到无缝联机菜单选择“查看 Steam 邀请 → 接受邀请”。请为每位玩家设置不同的昵称。房主重开后需要重新邀请。
- **IP 直连**时，房主选 **创建房间**。进游戏后打开 **暂停 → 队友 → 房间邀请**，确认地址后复制邀请，私发给队友。队友选 **加入房间 → 粘贴邀请**，核对后点 **连接**。也可手动填写地址、端口和房间码。
- **传送到队友身边**默认关闭。房主可在模组设置中按战役开启。打开 **暂停 → 队友 → 传送**，即使队友在跑动或跳跃，只要附近有安全落点，也可以在允许的区域集合。受伤后请等 3 秒再传送或切换角色。战斗、对决和死亡观战期间不可用。护送娇嫩的花时不能传送。
- **标出自己的骑士**在“个人设置”中开启。头顶会出现一枚仅自己可见的金色小箭头。
- **信号**按 1 集合、2 提醒回血、3 进攻、4 发问号。手柄按住 L3，右摇杆分别向上、左、右、下拨，每次回中。可在“个人设置 → 信号”改键或静音。收到其他房间的信号时，只要能确定方位，屏幕边缘就会提示队友所在的方向，无需地图或指南针。
- **队友菜单**可查看装备、赠送吉欧和观战。观战时本体仍会受伤。队友击退和切磋可选，切磋使用临时生命与灵魂，敌人和地形仍会造成真实伤害。

## 存档和隐私

- **开始游戏** 可直接读写原版存档。检测到以前的单人进度时，可选 **原版存档** 或 **旧版无缝联机的单人存档**。两套存档各自保留，同号槽位也不会互相覆盖。
- **无缝联机** 继续独立存档。想沿用原版进度，在联机空槽选 **从原版存档复制**。导入不会改动原档和备份，此后两边进度独立。
- 关闭游戏后，备份 `%USERPROFILE%\AppData\LocalLow\Team Cherry\Hollow Knight` 和 `%LOCALAPPDATA%\SeamlessCoopSteam\Profile`。后者包含联机身份、设置、战役和旧版单人档，请勿分享。Steam 云不会备份这个目录。卸载会保留两个目录。成就和部分偏好可能共用。

选择自定义皮肤时，请求该皮肤的队友可收到受支持的 PNG 图片。请只使用有权分享的素材。保持原版外观即可避免发送自定义图片。

人多时，在 **选项 → Mods → 空洞骑士无缝联机 → 个人设置** 中，找到 **标出自己的骑士** 旁的 **队友透明度**。可选 0% 至 80%，默认 0%，只影响自己的画面。

## 已知限制与反馈

- 全战役尚未完整验证。重大剧情选择前建议备份。多人高负载、其他模组、不同游戏版本和不同网络线路仍可能出现问题。
- 跨房观战支持部分普通房间。梦境、过场和神殿等场景暂不支持，部分景物和 Boss 特效可能与实景有差异。
- 收不到邀请时，先检查版本和 Steam 游戏内界面，再重新邀请。安装中断时保留备份，关闭游戏并重新运行安装程序。
- 选择“无缝联机 → 帮助与反馈 → 保存诊断报告”。游戏无法启动时可打开 `Diagnostics.exe`。工具不会自动发送报告。请先查看 ZIP 中的 `report.txt`，再[提交问题](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/issues/new/choose)，写明版本、房主或客机、联机方式、房间、复现步骤、预期和实际结果。公开反馈中请勿附带存档、原始日志、地址、房间码或身份信息。

## 源码与鸣谢

[构建说明](BUILD.md) · [公测说明](RELEASE.md) · [许可证](LICENSE) · [第三方鸣谢](THIRD_PARTY.md)

[历次更新](CHANGELOG.zh-CN.md) · [参与开发](CONTRIBUTING.md#中文) · [安全问题](SECURITY.md)

本项目基于 HKMP，适配了 SSMP 的传输实现，沿用 LGPL-2.1-or-later，并使用 HKMultiplayerMOD 和 Hollow Knight Modding API 的 MIT 许可成果。各组件保留原许可。《空洞骑士》归 Team Cherry 所有。本项目与 Team Cherry 和 Valve 无隶属关系。

## 帮 NOON 回回血 · Support NOON

我想和朋友一起逛圣巢，也舍不得一个人迷路的乐趣。于是我们可以各走各的路，等谁在 Boss 门口发个集合信号，再赶去一起打。

如果你们也有过这样的夜晚，欢迎请我喝杯奶茶。我在维护《空洞骑士》无缝联机，也在开发《丝之歌》无缝联机。谢谢你们来玩，所有测试版和更新都会同步免费开放。

[⚡ 爱发电](https://ifdian.net/a/NOONZ666) · [🧡 Patreon](https://www.patreon.com/cw/NOONZ666/membership)
