# FAQ

[Back to the guide](README.md) · [中文](FAQ.zh-CN.md)

## Already on GitHub rc.30?

On the title screen, choose **Seamless Co-op → Mod updates → Download update → Quit and install**. If unavailable, use the [full Setup ZIP](README.md#install-or-update).

## Still on a private build?

If you played a private build, download the public Setup ZIP, run `Setup.exe` and choose **Update**.

## Disconnected when someone picked up Shade Cloak?

Have everyone save a report with `Diagnostics.exe` right away. Record the time, who picked it up, who disconnected first and how you connected. Keep saves, raw logs and room codes private.

## Spectator scenery missing and diagnostics report an empty or missing index?

Verify the game files in Steam. Extract the latest full Setup ZIP and run `Setup.exe` to update or repair.

## Rejoined as a new character?

Quit and keep both profiles and backups. Have the original host reopen the same campaign and join from your usual Windows account. If it persists, [report it](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/issues/new) without attaching saves.

## Setup stops at Mono.Cecil.dll?

Close the game and mod manager. Run the latest full Setup. Review the replacement list and confirm to back up and replace the files. Keep `SeamlessCoop-Backup`.

## Looking for your solo saves?

Choose **Start Game**. If prompted, select **Original game saves** or **Earlier solo saves (Seamless Co-op)**.

## Want to play an existing save together?

In an empty co-op slot, choose **Copy a vanilla save**. Continue the copy in co-op.

## Losing sight of your Knight?

Under **Personal settings**, turn on **Mark my Knight** or increase **Teammate transparency**.

## Does it work on Mac?

No. Use the Steam version of Hollow Knight on 64-bit Windows.

## Will an unofficial copy work?

Compatibility isn't guaranteed. Only the Steam version of Hollow Knight 1.5.12620 is supported, even for direct IP connections.

## How do I change my skin?

1. Extract the skin. Put the folder containing `Knight.png` in `hollow_knight_Data\Managed\Mods\SeamlessCoop\CustomKnight` inside your game folder. You don't need to install CustomKnight.
2. Choose your skin under **Options → Mods → Hollow Knight Seamless Co-op → Appearance → Skin**.

## What if teammates can't see my skin?

Ask the host to enable **Allow skins** and teammates to enable **Teammate skins**. They don't need to install your skin. Custom HUDs and some effects don't sync.

## How do we connect with Radmin VPN?

1. The host creates a Radmin VPN network. Teammates join with the network name and password.
2. Everyone opens **Seamless Co-op → IP Direct Connect**.
3. **Host**. Select **Create Room**, enter a nickname and check the port (default `26950`). Once in game, open **Pause → Teammates → Invitation → Cycle adapters**. Choose your Radmin address, select **Copy Invitation** and share it privately.
4. **Teammates**. Choose **Join Room**, enter your nickname and select **Paste Invitation**. Check the destination and choose **Connect**. If pasting fails, select **Enter manually** and use the host’s Radmin address, port and room code.

## What if only teammates and bosses stutter on Steam?

1. Pause background downloads and rejoin.
2. **Optional, unverified.** On a trusted home network, press `Win + R`, type `services.msc` and press Enter. Right-click **UPnP Device Host**, select **Start** and rejoin. If **Start** is unavailable, skip this step. Leave the startup type and router settings unchanged.
3. To report the issue, go to **Pause → Teammates → Ready check → Connection details → Help & feedback → Save report**.
