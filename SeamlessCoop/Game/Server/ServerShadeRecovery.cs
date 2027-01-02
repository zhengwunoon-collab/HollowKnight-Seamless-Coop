using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Game.Server.Save;
using Hkmp.Logging;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;

namespace Hkmp.Game.Server;

internal abstract partial class ServerManager {
    // Retain assignments until the room empties, even after the Shade has been replaced.
    private readonly Dictionary<string, List<(string member, uint generation)>> _shadeSlots = new();
    private uint _shadeRevision;

    // A listen host keeps native PlayerData when connecting to its own server.
    // Deliver any pending entitlement through the existing in-game owner claim.
    protected virtual bool OwnsLocalSave(string member) => false;
    protected virtual bool OwnsLocalSaveCampaign => false;
    internal bool ManagedCampaign => OwnsLocalSaveCampaign;

    private void SendShades(ServerPlayerData peer, string summoned = null) {
        var scene = peer.CurrentScene;
        if (string.IsNullOrEmpty(scene) || peer.Room.Lease == 0) return;
        if (!_shadeSlots.TryGetValue(scene, out var slots))
            _shadeSlots.Add(scene, slots = new List<(string, uint)>());
        ServerSaveData.Shades.TryGetValue(peer.AuthKey, out var own);
        var roster = new ShadeRoster { Room = peer.Room, Revision = checked(++_shadeRevision),
            Owner = own?.Owner ?? Guid.Empty, OwnerGeneration = own?.Generation ?? 0, OwnerSequence = own?.Sequence ?? 0,
            Pending = own?.Status == ShadeStatus.AwaitingOwner };
        foreach (var entry in ServerSaveData.Shades) {
            var life = entry.Value;
            if (life.Status != ShadeStatus.Living || life.Appearance?.Scene != scene) continue;
            if (scene == ShadeRoster.RitualRoom && _playerData.Values.Any(p =>
                    p.AuthKey == entry.Key && p.SummoningShade == life.Generation)) continue;
            var key = (entry.Key, life.Generation);
            var slot = slots.IndexOf(key);
            if (slot < 0) {
                slot = slots.Count;
                if (slot >= OrdinarySpawnCatalog.Authored - ShadeRoster.FirstSlot)
                    throw new InvalidOperationException("Room Shade actor slots exhausted");
                slots.Add(key);
            }
            roster.Actors.Add(new ShadeActor((ushort)(ShadeRoster.FirstSlot + slot), life.Owner, life.Generation,
                summoned == entry.Key ? life.Appearance.AtSpawnPoint() : life.Appearance));
        }
        _netServer.GetUpdateManagerForClient(peer.Id)?.SetShades(roster);
    }

    private void NotifyShadeRooms(string member, string previousScene, string scene) {
        foreach (var peer in _playerData.Values)
            if (peer.AuthKey == member || peer.CurrentScene == scene || peer.CurrentScene == previousScene) SendShades(peer);
    }

    // A departure between Yes and Spawn ends only the presentation delay.
    // The move and its payment are already durable, including on full restart.
    private void RevealShade(ServerPlayerData peer) {
        if (peer.SummoningShade == 0) return;
        peer.SummoningShade = 0;
        foreach (var other in _playerData.Values)
            if (other.CurrentScene == ShadeRoster.RitualRoom)
                SendShades(other, peer.CurrentScene == ShadeRoster.RitualRoom ? peer.AuthKey : null);
    }

    private bool IsShadeSlot(ushort id) => ServerSaveData.TeammateShadeRecovery && ShadeRoster.Contains(id);

    private bool IsRetiredShade(string scene, ushort id) {
        if (!IsShadeSlot(id)) return false;
        var index = id - ShadeRoster.FirstSlot;
        if (!_shadeSlots.TryGetValue(scene, out var slots) || index >= slots.Count) return true;
        var (member, generation) = slots[index];
        return !ServerSaveData.Shades.TryGetValue(member, out var life) ||
            life.Status != ShadeStatus.Living || life.Generation != generation || life.Appearance?.Scene != scene;
    }

    private void CommitShadeTerminal(ServerPlayerData authority, ushort id) {
        var slot = id - ShadeRoster.FirstSlot;
        if (!authority.IsSceneHost || slot < 0 || !_shadeSlots.TryGetValue(authority.CurrentScene, out var slots) ||
            slot >= slots.Count) return;
        var (member, generation) = slots[slot];
        var current = ServerSaveData.Shades[member];
        if (!ServerSaveData.DefeatShade(member, current.Owner, generation)) return;
        OnWorldChanged();
        Logger.Info($"[T29] terminal owner={current.Owner:N} generation={generation} actor={id} lease={authority.Room.Lease}");
        NotifyShadeRooms(member, authority.CurrentScene, null);
    }

    private void OnShadeChange(ushort id, ShadeChange data) {
        if (!ServerSaveData.TeammateShadeRecovery || !_playerData.TryGetValue(id, out var peer) ||
            peer.PendingAdmission || data.Sequence <= peer.ShadeSequence || data.GiftLogin != peer.Gifts.Login || data.Pool is < 0 or > 9999999) return;
        var character = data.Character != null ? CharacterRecord.Read(data.Character) : null;
        if (data.Character != null && (!peer.CharacterRecords || character == null ||
            data.Kind is ShadeChangeKind.Summon or ShadeChangeKind.Reveal)) return;
        var member = peer.AuthKey;
        ServerSaveData.Shades.TryGetValue(member, out var life);
        if (data.Sequence <= (life?.Sequence ?? 0)) return;
        if (data.Kind is ShadeChangeKind.Summon or ShadeChangeKind.Reveal) {
            // Jiji sends only a ritual edge. There is no wallet to rebase against
            // this login's gifts (a net giver would otherwise appear overdrawn).
            if (data.Wallet != 0 || data.Pool != 0 || data.Limited || data.Appearance != null ||
                data.Loot != null || data.Economy != null) return;
            if (peer.CurrentScene != ShadeRoster.RitualRoom || peer.Room.Visit == 0 ||
                life == null || data.Generation != life.Generation) return;
            peer.ShadeSequence = data.Sequence;
            if (data.Kind == ShadeChangeKind.Reveal) {
                if (peer.SummoningShade == data.Generation) RevealShade(peer);
                return;
            }

            // If assistance won the race to the original Shade, return the
            // authoritative egg count. Never revive a paid out generation.
            if (ServerSaveData.SummonShade(member, data.Generation)) {
                peer.SummoningShade = data.Generation;
                ServerSaveData.Shades[member] = ServerSaveData.Shades[member] with { Sequence = data.Sequence };
                OnWorldChanged();
                NotifyShadeRooms(member, life.Appearance.Scene, null);
            } else {
                var eggs = SaveDataMapping.Instance.PlayerDataIndices.GetByFirst("rancidEggs");
                _netServer.GetUpdateManagerForClient(id)?.SetSaveUpdate(eggs,
                    EncodeUtil.EncodeSaveDataValue(ReadPersonalInt(member, "rancidEggs")));
                SendShades(peer);
            }
            return;
        }
        // Add even gifts whose delivery is still in flight. Client snapshots exclude applied gifts.
        var wallet = (long)data.Wallet + peer.Gifts.Net;
        if (wallet is < 0 or > GeoGift.Limit) return;
        data.Wallet = (int)wallet;
        if (data.Loot != null && (!ServerSaveData.FixedLoot || !ValidateFixedLoot(member, data.Loot))) return;
        if (data.Economy is {} economy && !AcceptNailEconomy(peer, data, economy)) return;
        if (data.Kind == ShadeChangeKind.Birth) {
            var appearance = data.Appearance;
            if (appearance == null || !data.Limited || string.IsNullOrEmpty(appearance.Scene) || appearance.Scene == "None" ||
                data.Generation == 0 || !ServerSaveData.BeginShade(member, data.Generation - 1, data.Pool)) return;
            var born = ServerSaveData.Shades[member] with { Appearance = appearance };
            ServerSaveData.Shades[member] = born;
            if (!BossRoster.Trial(peer.CurrentScene) && !BossRoster.DreamBattle(peer.CurrentScene) &&
                BossRoster.SupportsAdmission(peer.CurrentScene) && _arenaLives.TryGetValue(peer.CurrentScene, out var attempt)) {
                attempt.MarkShade(id, peer.Room.Visit, born.Owner, born.Generation);
                if (attempt.Eliminated(member) && ServerSaveData.Returns.TryGetValue(member, out var pending) &&
                    pending.Scene == peer.CurrentScene && pending.Kind == ReturnKind.Victory)
                    ServerSaveData.Returns[member] = VictoryReturn(attempt, member, pending);
            }
            WritePersonal(member, "shadeScene", appearance.Scene);
            WritePersonal(member, "shadeMapZone", appearance.MapZone);
            WritePersonal(member, "shadePositionX", appearance.X);
            WritePersonal(member, "shadePositionY", appearance.Y);
            for (var i = 0; i < ShadeAppearance.StatNames.Length; i++) {
                var name = ShadeAppearance.StatNames[i];
                if (ShadeChange.PersonalField(name)) WritePersonal(member, name, appearance.Stats[i]);
            }
            WritePersonal(member, "geoPool", data.Pool);
            WritePersonal(member, "soulLimited", true);
            Logger.Info($"[T29] birth owner={born.Owner:N} generation={born.Generation} scene={appearance.Scene} stored={data.Pool}");
        } else {
            if (data.Generation != (life?.Generation ?? 0)) return;
            if (data.Kind == ShadeChangeKind.Recovered) {
                if (life?.Status != ShadeStatus.AwaitingOwner || data.Limited || data.Pool != 0) return;
                ServerSaveData.Shades[member] = life with { Status = ShadeStatus.Recovered };
                WritePersonal(member, "shadeScene", "None");
                WritePersonal(member, "geoPool", 0);
                WritePersonal(member, "soulLimited", false);
            } else if (data.Kind != ShadeChangeKind.Personal || life?.Status == ShadeStatus.AwaitingOwner ||
                       life?.Status == ShadeStatus.Recovered && data.Limited) return;
        }
        WritePersonal(member, "geo", data.Wallet);
        if (character != null) {
            // Same lock and all existing admission, economy and replay checks.
            ServerSaveData.Characters[member] = data.Character;
            peer.ActiveVisitor = (bool)character["active"];
            MemberSaveDue = true;
            // Coalescing hint only. Never acknowledge disk persistence here.
            var receipt = new byte[12];
            BitConverter.GetBytes(data.GiftLogin).CopyTo(receipt, 0);
            BitConverter.GetBytes(data.Sequence).CopyTo(receipt, 8);
            _netServer.GetUpdateManagerForClient(id)?.SetSaveUpdate(CharacterRecord.Index, receipt);
        }
        if (data.Economy is {} accepted) {
            peer.NailEconomyActive = true;
            WritePersonal(member, "ore", accepted.Ore);
            if (accepted.Grade == NailEconomy.OroLesson) {
                ServerSaveData.GrantNpcAbility(member, NpcGrant.Oro);
                AcknowledgePurchase(peer, accepted.Grade);
            } else if (NailEconomy.Service(accepted.Grade) is { } service) {
                WritePersonal(member, service.Paid, true);
                AcknowledgePurchase(peer, service.Charm);
                Logger.Info($"[T63] paid charm={service.Charm} peer={id} seq={data.Sequence} geo={data.Wallet}");
            } else if (NailEconomy.Toll(accepted.Grade) is { } toll) {
                peer.PaidTolls.Add(toll.Code);
                var fields = SaveDataMapping.Instance.PlayerDataIndices;
                if (toll is NailEconomy.Gate or NailEconomy.Bench) {
                    // Commit both ends of a gate, or the machine and paid flag
                    // of a respawn bench, before publishing either.
                    var (first, second) = toll is NailEconomy.Gate gate
                        ? (GateIndex(gate, NailEconomy.Terminal), GateIndex(gate, NailEconomy.OtherTerminal))
                        : (ServerSaveData.BenchIndex((NailEconomy.Bench)toll), fields[toll.Opened]);
                    TryCommitWorldFlag(first);
                    TryCommitWorldFlag(second);
                    PublishWorldFlag(first);
                    PublishWorldFlag(second);
                } else if (toll == NailEconomy.Station(toll.Scene)) {
                    // The native count and the paid flag belong to this same
                    // wallet commit. Never count the concurrent confirmation.
                    var count = fields["stationsOpened"];
                    var world = ServerSaveData.GlobalSaveData;
                    var next = world.TryGetValue(count, out var current) ? BitConverter.ToInt32(current, 0) + 1 : 1;
                    world[count] = BitConverter.GetBytes(next);
                    foreach (var player in _playerData.Values)
                        _netServer.GetUpdateManagerForClient(player.Id)?.SetSaveUpdate(count, world[count]);
                }
                if (toll is not (NailEconomy.Gate or NailEconomy.Bench)) CommitEncounterClear(fields[toll.Opened]);
                AcknowledgePurchase(peer, toll.Code);
            } else if (accepted.Grade != 0) {
                WritePersonal(member, "nailSmithUpgrades", (int)accepted.Grade);
                WritePersonal(member, "nailDamage", 5 + 4 * accepted.Grade);
                WritePersonal(member, "honedNail", true);
                AcknowledgePurchase(peer, accepted.Grade);
                Logger.Info($"[T44] commit peer={id} grade={accepted.Grade} seq={data.Sequence} geo={data.Wallet} ore={accepted.Ore}");
            }
        }
        if (data.Loot is { Count: > 0 }) {
            var saved = ServerSaveData.PlayerSaveData[member];
            var updates = _netServer.GetUpdateManagerForClient(peer.Id);
            foreach (var receipt in data.Loot) {
                if (!saved.TryGetValue(receipt.Key, out var stored) || stored[0] < receipt.Value) {
                    saved[receipt.Key] = [receipt.Value];
                    Logger.Info($"[T55] peer={id} wallet={data.Wallet} sequence={data.Sequence} receipt={receipt.Key}/{receipt.Value}");
                }
                updates?.SetSaveUpdate(receipt.Key, saved[receipt.Key]);
            }
        }
        peer.ShadeSequence = data.Sequence;
        if (ServerSaveData.Shades.TryGetValue(member, out var latest))
            ServerSaveData.Shades[member] = latest with { Sequence = data.Sequence };
        if (data.Kind == ShadeChangeKind.Personal) return;
        OnWorldChanged();
        NotifyShadeRooms(member, life?.Appearance?.Scene, data.Appearance?.Scene);
    }

    private bool AcceptNailEconomy(ServerPlayerData peer, ShadeChange change, NailEconomy economy) {
        if (!peer.NailEconomyOffered || economy.Ore < 0) return false;
        if (economy.Grade == NailEconomy.OroLesson) {
            if (!peer.MixedQuests || change.Kind != ShadeChangeKind.Personal ||
                !ServerSaveData.PlayerSaveData.TryGetValue(peer.AuthKey, out var pupil)) return false;
            var lesson = NpcGrant.Oro;
            if (ServerSaveData.IsSet(pupil, SaveDataMapping.Instance.PlayerDataIndices[lesson.Ability])) {
                AcknowledgePurchase(peer, economy.Grade);
                return false;
            }
            return (peer.CurrentScene == lesson.Key.SceneName || peer.OccupiedRoomsVisited.ContainsKey(lesson.Key.SceneName)) &&
                (long)change.Wallet + NailEconomy.OroPrice == ReadPersonalInt(peer.AuthKey, "geo") &&
                economy.Ore == ReadPersonalInt(peer.AuthKey, "ore");
        }
        if (NailEconomy.Service(economy.Grade) is { } service) {
            if (!peer.MixedQuests || change.Kind != ShadeChangeKind.Personal ||
                !ServerSaveData.PlayerSaveData.TryGetValue(peer.AuthKey, out var data)) return false;
            var map = SaveDataMapping.Instance.PlayerDataIndices;
            if (ServerSaveData.IsSet(data, map[service.Paid])) {
                AcknowledgePurchase(peer, service.Charm);
                return false;
            }
            if (ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, map["destroyedNightmareLantern"])) {
                // Banishment won the race. Return the unpaid original in Town.
                AcknowledgePurchase(peer, 0);
                return false;
            }
            return (peer.CurrentScene == "Grimm_Divine" || peer.OccupiedRoomsVisited.ContainsKey("Grimm_Divine")) &&
                   ServerSaveData.IsSet(data, map[service.Held]) && !ServerSaveData.IsSet(data, map[service.Upgraded]) &&
                   !ServerSaveData.IsSet(data, map[service.Owned]) &&
                   (long)change.Wallet + service.Price == ReadPersonalInt(peer.AuthKey, "geo") &&
                   economy.Ore == ReadPersonalInt(peer.AuthKey, "ore");
        }
        if (NailEconomy.Toll(economy.Grade) is { } toll) {
            if (!peer.MixedQuests || change.Kind != ShadeChangeKind.Personal ||
                peer.CurrentScene != toll.Scene && !peer.OccupiedRoomsVisited.ContainsKey(toll.Scene)) return false;
            var world = ServerSaveData.GlobalSaveData;
            var open = toll is NailEconomy.Gate gate
                ? ServerSaveData.IsSet(world, GateIndex(gate, NailEconomy.Terminal)) ||
                  ServerSaveData.IsSet(world, GateIndex(gate, NailEconomy.OtherTerminal))
                : ServerSaveData.IsSet(world, SaveDataMapping.Instance.PlayerDataIndices[toll.Opened]);
            if (open) {
                // A lost acknowledgement retries the same debit. A second buyer gets their local debit back.
                AcknowledgePurchase(peer, peer.PaidTolls.Contains(toll.Code) ? toll.Code : (byte)(64 + toll.Code));
                return false;
            }
            return (long)change.Wallet + toll.Price == ReadPersonalInt(peer.AuthKey, "geo") &&
                   economy.Ore == ReadPersonalInt(peer.AuthKey, "ore");
        }
        if (economy.Grade > 4) return false;
        if (economy.Grade == 0) return true;
        var previous = ReadPersonalInt(peer.AuthKey, "nailSmithUpgrades");
        if (economy.Grade <= previous) {
            AcknowledgePurchase(peer, (byte)previous);
            return false;
        }
        if (change.Kind != ShadeChangeKind.Personal || economy.Grade != previous + 1 ||
            peer.CurrentScene != "Room_nailsmith" && !peer.OccupiedRoomsVisited.ContainsKey("Room_nailsmith")) return false;
        var cost = NailEconomy.Cost(economy.Grade);
        return (long)change.Wallet + cost.Geo == ReadPersonalInt(peer.AuthKey, "geo") &&
               (long)economy.Ore + cost.Ore == ReadPersonalInt(peer.AuthKey, "ore");
    }

    private static ushort GateIndex(NailEconomy.Gate gate, string terminal) =>
        SaveDataMapping.Instance.PersistentBoolIndices[new PersistentItemKey { Id = terminal, SceneName = gate.Scene }];

    private void AcknowledgePurchase(ServerPlayerData peer, byte grade) =>
        _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(NailEconomy.OfferIndex, [grade]);

    private int ReadPersonalInt(string member, string name) =>
        ServerSaveData.PlayerSaveData.TryGetValue(member, out var save) &&
        save.TryGetValue(SaveDataMapping.Instance.PlayerDataIndices.GetByFirst(name), out var encoded)
            ? (int)EncodeUtil.DecodeSaveDataValue(name, encoded) : 0;

    private bool ValidateFixedLoot(string member, Dictionary<ushort, byte> receipts) {
        var world = ServerSaveData.GlobalSaveData;
        foreach (var receipt in receipts) {
            if (!FixedLootCatalog.Receipts.TryGetValue(receipt.Key, out var entry) || receipt.Value == 0 ||
                !world.TryGetValue(entry.Source.WorldIndex, out var state) || state.Length != 1) return false;
            var prior = (ServerSaveData.PlayerSaveData.TryGetValue(member, out var personal) &&
                personal.TryGetValue(entry.Source.LegacyIndex, out var legacy) ||
                world.TryGetValue(entry.Source.LegacyIndex, out legacy)) && legacy.Length == 1
                ? legacy[0] : entry.Source.InitialState;
            if (receipt.Value > entry.Source.Entitlement(state[0], prior, entry.Denomination)) return false;
        }
        return true;
    }

    private void WritePersonal(string member, string key, object value) {
        if (!ServerSaveData.PlayerSaveData.TryGetValue(member, out var personal))
            ServerSaveData.PlayerSaveData[member] = personal = new Dictionary<ushort, byte[]>();
        personal[SaveDataMapping.Instance.PlayerDataIndices.GetByFirst(key)] = EncodeUtil.EncodeSaveDataValue(value);
    }
}
