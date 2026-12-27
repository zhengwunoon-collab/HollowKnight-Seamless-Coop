# Release history

[简体中文](CHANGELOG.zh-CN.md) · [Downloads](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases)

These are public Windows builds. Everyone in a session should use the same version. Dates use UTC.

## [v0.5.0-rc.35](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.35) · 2026-12-27 · Public beta

Back up each co-op profile and update the whole group. GitHub rc.30 supports updating directly from the title screen.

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

## [v0.5.0-rc.30](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.30) · 2026-12-22 · Public beta

Back up your co-op profiles and update together. On GitHub rc.29, update from the title screen.

- Fixed a timeout that could disconnect a guest after the connection had already recovered.

## [v0.5.0-rc.29](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.29) · 2026-12-22 · Public beta

Back up your co-op profiles and update together. On GitHub rc.28, update from the title screen.

- In Deepnest, either player can wake a Corpse Creeper. Once it wakes, teammates can hit it and take contact damage.
- Some enemies could ignore a nearby teammate or keep chasing a fallen host. They now check for living Knights in range.
- Fixed an invisible obstacle left behind when a player left the False Knight fight during a knockdown. The gates now open after victory for a teammate who returned after breaking through the wall.

## [v0.5.0-rc.28](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.28) · 2026-12-21 · Public beta

Back up your profiles and update as a group. GitHub rc.27 can update from the title screen. If you used a private rc.28 build, run `Setup.exe` from the full public ZIP.

- Take on the Hall of Gods and Pantheons together or split into separate challenges. Late arrivals inherit the current Pantheon bindings. Hall of Gods medals are personal.
- Bosses keep moving when a teammate takes a hit. The injured Knight still reacts and recoils. Fixed enemies losing their targets after the host dies and Greenpath plants missing teammates.
- Rejoining a fight restores participation and spectator status. Fixed getting stuck when the party wipes during entry and having to reopen the statue menu after returning.
- All online players must agree before entering the Nightmare King fight, banishing the Grimm Troupe or giving the Delicate Flower to the Godseeker.
- New identities are saved before connecting so a crash before the first normal exit is less likely to leave a guest starting over. Previously lost identities cannot be restored automatically.
- Fixed garbled teammate sprites after Shape of Unn, the Nailsmith dialogue freezing after catching up to the Pure Nail, and keyboard rebinding getting stuck on a held key.
- Improved handling of lost or reordered packets to reduce unexpected disconnects.

## [v0.5.0-rc.27](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.27) · 2026-12-20 · Public beta

- Use **Start Game** to read and save original slots. Earlier solo saves remain selectable separately, even with matching slot numbers.
- Co-op campaigns stay separate. Choose **Copy a vanilla save** in an empty co-op slot to leave the original and backups untouched.
- Use the **Teammate transparency** slider in **Personal settings** (0–80%, default 0%). Only your view changes. Names and skill effects stay visible.
- Setup reuses matching dependencies. It asks before backing up and replacing files such as Mono.Cecil.dll and restores them on uninstall.
- Reports show Steam delivery quality per connection and distinguish it from packet loss. Connection routing is unchanged.

GitHub rc.26 can update from the title screen. Download the full Setup ZIP for the new installer or standalone diagnostics.

## [v0.5.0-rc.26](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.26) · 2026-12-20 · Public beta

- Fixed a black screen and sideways drift after travelling to a teammate in another room. Travel now checks both Knights' current state, including whether they have finished fighting. Stand up before travelling.
- Smoothed teammate and enemy movement during repeated gaps in Steam updates. Cross-room spectating now follows movement more smoothly.
- Hosts can set extra Boss HP per additional player from 35% to 150% in Hosting options. The default is 100%. Changing it preserves the remaining health fraction. Native hit and combo stagger thresholds follow the same scaling.
- Available updates are easier to spot on the title screen and in the co-op menu. Everyone in a session needs the same build.

## [v0.5.0-rc.25](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.25) · 2026-12-20 · Public beta

**Updating from rc.24?** Close the game and run the [full Setup](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.25/SeamlessCoop-Setup-0.5.0-rc.25.zip) once. Select the existing installation and choose **Update**. Keep a separate backup of your co-op profile.

- The title screen can now check GitHub for beta and stable releases. You can opt out of betas or disable checks. Downloading and installing each need confirmation. The updater verifies the signed manifest and only downloads changed libraries.
- Hosts can enable teammate teleport for a campaign. It starts off. Both players must be safe, and the destination can be an unvisited room.
- A personal gold arrow can mark your Knight. Signals from another room show a direction when possible, even without a map or Compass.
- A marker helps locate your Shade in the same room. Recovering the last nearby Shade through a teammate now clears lingering Shade music.
- Death spectating follows the survivor's camera and lighting more closely. Cross-room views show more scenery. Some effects and layers can still differ.

[Compare rc.24 and rc.25](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/compare/v0.5.0-rc.24...v0.5.0-rc.25)

## [v0.5.0-rc.24](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.24) · 2026-12-17 · First public beta

- Up to six Knights can join through private Steam invitations or a direct connection.
- The host keeps the campaign. Each Knight retains their own equipment, exploration and personal progression.
- Shared encounters, spectating in supported rooms, map tools, four animated signals, optional friendly knockback and practice matches.
- Eleven game languages, offline installation and local diagnostics. This build has no online updater.
