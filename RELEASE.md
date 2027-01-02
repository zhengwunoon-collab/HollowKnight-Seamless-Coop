# [下载 Windows 安装包 · Download Setup for Windows x64](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.38/SeamlessCoop-Setup-0.5.0-rc.38.zip)

[手动安装 · Manual](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.38/SeamlessCoop-Manual-0.5.0-rc.38.zip) · [安装包校验 · SHA-256](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.38/SHA256SUMS-0.5.0-rc.38.txt) · [全部附件 · All checksums](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.38/SHA256SUMS-All-0.5.0-rc.38.txt)

**v0.5.0-rc.38 · Windows x64 · Steam 1.5.12620 · 公开测试版 / Public beta**

## 简体中文

本次更新简化了 IP 直连，修复了神居部分门槛、个人碎片漏领和多人战斗不同步的问题。建议全队一起更新，尤其是准备挑战愚人试炼或梦魇之王格林的队伍。

### 用邀请加入房间

- **房主**打开「IP 直连 → 创建房间」，填写昵称，通常保留默认端口 26950。选好战役进入游戏，在暂停菜单打开「队友 → 房间邀请」，核对地址，复制邀请并私发给队友。仍可同时开放 Steam 和 IP 连接。
- **队友**打开「IP 直连 → 加入房间」，填写昵称，粘贴完整邀请，核对目标后点「连接」。粘贴本身不会发起连接。「最近加入」不保存房间码。
- **无法粘贴或有旧版队友时**，请房主私发可用地址、连接端口和房间码，队友在加入页展开手动输入，填完三项后点「连接」。请勿公开房间码或整条邀请。
- 如有多张网卡，请选队友能访问的网络。使用虚拟局域网时，双方必须加入同一个网络。公网映射或 SakuraFrp 请使用 UDP，把对外地址和端口一起粘贴到邀请页，例如 `play.example.org:31000`。对外端口可以与本地监听端口不同。邀请不会自动打通网络。

### 队友传送与角色切换

- 房主开启队友传送后，队友跑动或起跳时也可以尝试传送。游戏会在队友附近找安全地面。已通关、允许传送的首领房间可以重新集合。
- 探索中挥空、靠近普通敌人不会触发战斗限制。实际受到伤害后请等 3 秒。可以坐在长椅上发起传送或切换，角色会先起身。首领战、封闭挑战、对决、死亡观战等限制仍然有效，护送娇嫩的花时不能传送。
- 修复了黄蜂在队友菜单背后误出招的问题。菜单和切换快捷键使用相同的检查，操作受阻时会说明原因。

### 战役、碎片与个人奖励

- 分头击败战士之梦后，符合条件的共享胜利也计入全队神居准入。旧战役由房主载入，队友重新加入后可直接到门前检查。个人图鉴、成就和精华仍按各自资格处理。第五扇门仍要求本人取得虚空之心。
- 修复旧个人记录遮盖残破容器等已完成战斗的问题。失落近亲仍是独立的梦境挑战。
- 修复部分面具碎片和容器碎片在拾取中断时提前记为已领取的问题。如果同一分支的历史记录能证实中断，原地点会重新开放拾取。请回去检查。请保留原战役和备份，无需重开或手动改档。追平仅补符合条件的来源，不会按缺额凭空发放。
- 达到解救数量后，缺少面具碎片、幼虫之歌或蜕变挽歌的玩家，请本人回幼虫之家检查。已完成送花的战役可回灰色哀悼者的住处。格林之子请在剧情允许时到帐篷领取。易碎护符仍需个人购买，坚固升级仍需本人找迪万办理。
- 修复赠送吉欧后吉吉可能拒绝腐臭蛋召唤的问题。更新后重进战役，检查暗影位置和剩余蛋数。若暗影已在吉吉屋内，直接回屋回收。队友已协助回收的暗影不会再次出现。

### 战斗、观战与连接

- 减少乱序位置更新造成的敌人回跳，以及 Steam 暂时无法发送时积压的过时位置。攻击、伤害、切房和存档事件继续可靠传输。本地弱网测试验证了这些改动。异地 Steam 体验仍受线路、丢包和帧率影响。
- 修复愚人试炼的蜈蚣开场提前出现、对应波次缺失，以及模拟者离场时跳回入口的问题。
- 修复后入场的玩家看不到梦魇之王格林冲刺火焰并缺失对应伤害的问题。修正同一发火蝠命中时伤害数值不一致的问题。旧版玩家负责模拟时仍可能缺少火焰。
- 修复死亡观战者被选为新的战斗模拟者、倒地位置唤醒敌人，以及梦境战斗离线期间队友团灭后重连黑屏的问题。跨房观战可显示更多独立弹体，复杂场景仍可能缺少部分细节。
- 修复部分 Boss 入场标题偶尔显示占位文字的问题。切换黄蜂时，如果左移绑定为 L，重叠的工具快捷键会让行。游戏中改键后请重新切换角色。
- 连接提示会区分邀请无效和入房途中断开。遇到卡顿或队友消失，请两端立即各导出诊断，记下场景和谁先进入。若随后掉线，再各导出一次。若仍缺碎片，请在正常切房后、仍联机时由双方导出诊断。

### 安装与更新

请先备份联机存档。已安装 GitHub 版 rc.37 的玩家，在标题画面选择「无缝联机 → 模组更新 → 下载更新 → 退出并安装」。手动安装前请先退出游戏。Windows GitHub 版保留签名自动更新，已启用的黄蜂组件可随之更新。首次启用黄蜂需要完整 Setup 和本机的《丝之歌》。普通小骑士不需要安装《丝之歌》。

战役格式、Boss 血量规则和个人虚空之心要求保持不变。感谢 Jakob Hellermann 和 [Hornet in Hallownest](https://github.com/jakobhellermann/hkmod-HornetInHallownest) 的贡献者。许可及第三方声明随包提供。

## English

This update simplifies IP invitations, restores missed campaign access and personal pickups, and fixes several combat synchronization issues. Please update the whole party, especially before the Trial of the Fool or Nightmare King Grimm.

### Invite a teammate

- **Host** · Open IP Direct Connect → Create Room. Enter a nickname and keep port 26950 unless you need a different one. Select your campaign. Pause, open Teammates → Invitation, check the address and copy the invitation. Send it privately. You can still host over Steam and IP together.
- **Guest** · Open IP Direct Connect → Join Room. Enter a nickname, paste the full invitation, check the destination and press Connect. Pasting alone will never connect you. Recent rooms do not store room codes.
- **If paste is unavailable or a teammate uses an older build**, ask the host to send the address, connection port and room code privately. Expand manual entry on the Join screen, fill in all three fields and press Connect. Keep the code and the full invitation private.
- With several adapters, choose a network your teammates can reach. Virtual LAN users must join the same network. For port forwarding or SakuraFrp, use UDP and paste the external host and port together on the invitation screen, for example `play.example.org:31000`. The external port can differ from the listening port. An invitation cannot establish a network route.

### Teammate travel and character switching

- When the host enables travel, you can travel to a running or jumping teammate if there is safe ground nearby. You can also regroup in eligible boss rooms after the campaign has cleared them.
- Swinging at empty air or standing near enemies no longer counts as combat. Wait three seconds after taking damage while exploring. You can request travel or switch characters from a bench. Your character stands up first. Boss fights, enclosed challenges, duels and death spectating still block these actions. Carrying a Delicate Flower still prevents travel.
- Fixed Hornet attacking behind the Teammates menu. The menu and switch shortcut use the same checks and explain why an action is unavailable.

### Campaigns, fragments and personal rewards

- Qualifying shared victories count towards Godhome access even when different teammates defeat different Warrior Dreams. For older campaigns, have the host load the save, rejoin and check the door. Journal kills, achievements and Essence remain personal. Pantheon Five still requires your own Void Heart.
- A stale personal record can no longer hide campaign victories such as Broken Vessel. Lost Kin remains a separate Dream encounter.
- Fixed interrupted Mask Shard and Vessel Fragment pickups being recorded too early in some cases. Return to the original location if an earlier save on the same branch can confirm the interruption. Progress matching uses eligible sources. Missing capacity alone does not grant a reward. Keep your campaign and backups. No restart from scratch or manual save editing is required.
- Once enough grubs have been rescued, visit Grubfather yourself for an eligible Mask Shard, Grubsong or Grubberfly’s Elegy. After a successful flower delivery, check the Grey Mourner’s home. Visit Grimm’s tent for Grimmchild while the quest permits. Buy your own Fragile Charms and pay Divine for upgrades.
- Fixed Jiji sometimes failing to summon your Shade after you gave away Geo. Rejoin and check the Shade marker and your remaining Rancid Eggs. If the Shade is already in Jiji’s room, recover it there. A Shade recovered with a teammate’s help will stay gone.

### Combat, spectating and connections

- Reduced enemy snapbacks from out-of-order positions and buildup of stale positions when Steam temporarily refuses sends. Attacks, damage, room changes and saves retain their delivery guarantees. These changes were tested under controlled local network conditions. Routing, packet loss and frame stalls can still affect Steam play between different PCs.
- Fixed Garpedes appearing early, missing their wave or snapping back to the entrance when control of the Trial of the Fool changes hands.
- Late arrivals now see the flames from Nightmare King Grimm’s dashes and take damage on contact. Fixed the same Fire Bat hit costing one player a mask and another two. An older client controlling the fight may still omit the trail.
- Fixed dead spectators being picked to take over combat simulation, downed bodies waking enemies, and a black screen when rejoining after a Dream Boss wipe while away. Cross-room views show more independent projectiles but may still miss details in complex rooms.
- Fixed occasional placeholder text during boss introductions. When switching to Hornet, a conflicting tool shortcut now yields to movement bound to L. Switch characters again after changing bindings in game.
- Connection messages distinguish invalid invitations from interruptions during admission. If combat stalls or teammates disappear, both players should export diagnostics immediately and note the room and who entered first. Export again after a disconnect. For missing fragments, both players should export while connected after a normal room change.

### Installation and updates

Back up your co-op saves first. On GitHub rc.37, use **Seamless Co-op → Mod updates → Download update → Quit and install** from the title screen. Close the game before a manual install. GitHub Windows builds retain signed updates for the core and enabled Hornet components. First-time Hornet setup requires the full Setup installer and a local Silksong installation. Regular Knights do not need Silksong.

Campaign format, boss health scaling and personal Void Heart requirements are unchanged. Thanks to Jakob Hellermann and the contributors to [Hornet in Hallownest](https://github.com/jakobhellermann/hkmod-HornetInHallownest). Licenses and third-party notices are included.

## 离线更新 · Offline updates

两份签名离线包只用于更新已有安装。首次启用黄蜂请使用完整安装包。 / Both signed offline packages update existing installations. Use Setup to enable Hornet for the first time.

[仅本体 · Core only](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.38/SeamlessCoop-0.5.0-rc.38.scupdate) · [已安装黄蜂 · Core with installed Hornet](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.38/SeamlessCoop-Hornet-0.5.0-rc.38.scupdate)
