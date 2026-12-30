// Adapted from HKMultiplayerMOD f982e76b (MIT, Yesid Robayo). See THIRD_PARTY.md.
// Vitals.Entry, Vitals.Update, Zones and SessionMenu.AppendGear.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Hkmp.Game.Settings;
using Hkmp.Networking.Packet.Data;
using Hkmp.Ui;
using Hkmp.Util;
using UnityEngine;
using static Hkmp.Ui.UiManager;
using GameText = TeamCherry.Localization.Language;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class PartnerTools {
    private const int MaxCharms = 40;
    private const uint Heart = 1, Greed = 2, Strength = 4, VoidHeart = 8, Melody = 16;

    internal sealed class Entry {

        public byte Health;
        public byte MaxHealth;
        public byte Blue;
        public byte Soul;
        public byte MaxSoul;
        public byte Reserve;

        public byte Zone;

        public byte NailLevel;

        public byte CharmSlots;

        public readonly byte[] Charms = new byte[MaxCharms];

        public byte CharmCount;
        internal uint Forms;

        internal ushort MapRoom;
        internal byte Status;
        internal uint Visit;

        public bool SameAs(Entry other) =>
            Health == other.Health && MaxHealth == other.MaxHealth && Blue == other.Blue && Soul == other.Soul &&
            MaxSoul == other.MaxSoul && Reserve == other.Reserve && Zone == other.Zone && NailLevel == other.NailLevel &&
            CharmSlots == other.CharmSlots && SameCharms(other);

        private bool SameCharms(Entry other) {
            if (CharmCount != other.CharmCount || Forms != other.Forms) {
                return false;
            }

            for (var i = 0; i < CharmCount; i++) {
                if (Charms[i] != other.Charms[i]) {
                    return false;
                }
            }

            return true;
        }

        public void CopyFrom(Entry other) {
            Health = other.Health;
            MaxHealth = other.MaxHealth;
            Blue = other.Blue;
            Soul = other.Soul;
            MaxSoul = other.MaxSoul;
            Reserve = other.Reserve;
            Zone = other.Zone;
            NailLevel = other.NailLevel;
            CharmSlots = other.CharmSlots;
            CharmCount = other.CharmCount;
            Forms = other.Forms;
            Array.Copy(other.Charms, Charms, CharmCount);
        }

        public void Write(BinaryWriter writer) {
            writer.Write(Health);
            writer.Write(MaxHealth);
            writer.Write(Blue);
            writer.Write(Soul);
            writer.Write(MaxSoul);
            writer.Write(Reserve);
            writer.Write(Zone);
            writer.Write(NailLevel);
            writer.Write(CharmSlots);
            writer.Write(CharmCount);
            for (var i = 0; i < CharmCount; i++) {
                writer.Write(Charms[i]);
            }
        }

        public void Read(BinaryReader reader) {
            Health = reader.ReadByte();
            MaxHealth = reader.ReadByte();
            Blue = reader.ReadByte();
            Soul = reader.ReadByte();
            MaxSoul = reader.ReadByte();
            Reserve = reader.ReadByte();
            Zone = reader.ReadByte();
            NailLevel = reader.ReadByte();
            CharmSlots = reader.ReadByte();
            var count = reader.ReadByte();
            CharmCount = 0;
            for (var i = 0; i < count; i++) {
                var charm = reader.ReadByte();
                if (charm is >= 1 and <= MaxCharms && CharmCount < MaxCharms) {
                    Charms[CharmCount++] = charm;
                }
            }
        }
    }

    internal readonly ModSettings Settings;
    private readonly Action<ObservationId, Observation> _send;
    private readonly ConcurrentQueue<(ObservationId Kind, Observation Packet)> _incoming = new();
    private readonly Dictionary<ClientPlayerData, Entry> _entries = new();
    private readonly Dictionary<ushort, ClientPlayerData> _members = new();
    private readonly Entry _sample = new(), _local = new();
    private float _nextSample, _refresh;
    private uint _visit;

    internal PartnerTools(ModSettings settings, Action<ObservationId, Observation> send) {
        Settings = settings;
        _send = send;
    }

    internal ClientPlayerData Player(ushort id) => _members.TryGetValue(id, out var player) ? player : null;
    internal Entry Get(ClientPlayerData player) =>
        player != null && _entries.TryGetValue(player, out var entry) ? entry : null;

    internal void Receive(ObservationId kind, Observation packet) {
        if (kind is ObservationId.Hazards or ObservationId.Quick) packet.QueuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_incoming.Count < 128) _incoming.Enqueue((kind, packet));
    }

    private void Send(ObservationId kind, byte[] data, uint sequence = 0) =>
        _send(kind, new Observation { Reliable = true, Token = _visit, Sequence = sequence, Data = data });

    internal void Update(IEnumerable<ClientPlayerData> players, EntityManager manager) {
        var visit = manager.LocalVisit;
        if (_visit != visit) {
            ResetDialogue();
            ResetPets();
            _visit = visit;
            _refresh = 0;
            ResetCues();
        }
        foreach (var player in players) {
            if (Player(player.Id) == player) continue;
            Forget(player.Id);
            _members[player.Id] = player;
            _refresh = 0;
        }
        while (_incoming.TryDequeue(out var item)) {
            var packet = item.Packet;
            var peer = Player(packet.Peer);
            if (peer == null || peer.IsInLocalScene && peer.RoomVisit != packet.Token) continue;
            if (item.Kind == ObservationId.Quick) {
                ReceiveSignal(peer, packet);
                continue;
            }
            using var reader = new BinaryReader(new MemoryStream(packet.Data));
            if (PartnerData.Valid(item.Kind, packet.Data)) {
                if (item.Kind == ObservationId.Hazards) {
                    if (peer.IsInLocalScene && packet.Sequence == visit && manager.IsSceneHostDetermined && !manager.IsSceneHost)
                        manager.Hazards.OnPhases(reader, manager.LocalRoom.Lease, manager.LocalRtt + packet.QueueDelay);
                } else if (item.Kind == ObservationId.Companions) {
                    if (peer.IsInLocalScene && packet.Sequence == visit) ReadPets(peer, reader);
                } else if (item.Kind == ObservationId.Dialogue) {
                    if (peer.IsInLocalScene && packet.Sequence == visit) OnPage(peer, packet.Data);
                } else if (item.Kind == ObservationId.Gate) ReadGate(peer, reader);
                else if (item.Kind == ObservationId.Pins) OnMarkers(peer, reader);
                else {
                    var entry = new Entry();
                    entry.Read(reader);
                    entry.Forms = PartnerData.CharmForms(packet.Sequence);
                    entry.MapRoom = reader.ReadUInt16();
                    entry.Status = reader.ReadByte();
                    entry.Visit = packet.Token;
                    _entries[peer] = entry;
                }
            }
        }

        var pd = PlayerData.instance;
        var hero = HeroController.instance;
        var gm = global::GameManager.instance;
        if (!hero || pd == null || !gm) {
            ResetCues();
            return;
        }
        if (!gm.IsInSceneTransition) {
            if (Tent && !pd.gotCharm_40 && manager.IsSceneHostDetermined && manager.Shades.Purchase.MixedQuests)
                CollectGrimmchild(manager, hero, pd);
            UpdatePets(hero);
            if (manager.IsSceneHostDetermined && manager.IsSceneHost)
                manager.Hazards.Update(manager.LocalRoom, players, _send);
        }
        UpdateDialogue();
        UpdateCues(hero, gm, manager.Shades);
        var now = Time.unscaledTime;
        if (now < _nextSample) return;
        _nextSample = now + .25f;
        var resend = now >= _refresh;
        if (resend) _refresh = now + 8f;
        CheckPins(pd, now, resend);
        if (!gm.IsInSceneTransition) UpdateGates(gm, pd, now, resend);
        var vitals = PlayableHero.Vitals(pd);
        _sample.Health = (byte) Mathf.Clamp(vitals.Health, 0, 255);
        _sample.MaxHealth = (byte) Mathf.Clamp(vitals.Maximum, 0, 255);
        _sample.Blue = (byte) Mathf.Clamp(vitals.Blue, 0, 255);
        _sample.Soul = (byte) Mathf.Clamp(pd.MPCharge, 0, 255);
        _sample.MaxSoul = (byte) Mathf.Clamp(pd.maxMP, 0, 255);
        _sample.Reserve = (byte) Mathf.Clamp(pd.MPReserve, 0, 255);
        _sample.Zone = gm.sm ? (byte) gm.sm.mapZone : (byte) pd.mapZone;
        _sample.NailLevel = (byte) Mathf.Clamp(pd.nailSmithUpgrades, 0, 255);
        _sample.CharmSlots = (byte) Mathf.Clamp(pd.charmSlots, 0, 255);
        _sample.CharmCount = 0;
        _sample.Forms = PartnerData.CharmTag;
        if (pd.equippedCharms != null) {
            foreach (var charm in pd.equippedCharms) {
                if (charm is >= 1 and <= MaxCharms && _sample.CharmCount < MaxCharms) {
                    _sample.Charms[_sample.CharmCount++] = (byte) charm;
                    _sample.Forms |= charm switch {
                        23 when pd.fragileHealth_unbreakable => Heart,
                        24 when pd.fragileGreed_unbreakable => Greed,
                        25 when pd.fragileStrength_unbreakable => Strength,
                        36 when pd.royalCharmState == 4 => VoidHeart,
                        40 when pd.grimmChildLevel == 5 => Melody,
                        _ => 0u
                    };
                }
            }
        }
        var status = (byte) (hero.cState.dead || pd.health == 0 && pd.healthBlue == 0 ? 1 :
            gm.IsInSceneTransition ? 2 : pd.atBench ? 3 :
            manager.StorySeat?.Sitting == true ? PartnerData.StorySeat : SessionMenu.Spectator?.Watching != null ? 4 : 0);
        var map = gm.gameMap ? gm.gameMap.GetComponent<GameMap>() : null;
        var scene = map && map.inRoom ? map.doorScene : gm.sceneName;
        var room = map && !gm.IsInSceneTransition && !string.IsNullOrEmpty(scene) &&
            EncodeUtil.TryGetStringIndex(scene, out var index) ? index : ushort.MaxValue;
        if (!resend && _sample.SameAs(_local) && _local.Status == status && _local.MapRoom == room) return;
        _local.MapRoom = room;
        _local.CopyFrom(_sample);
        _local.Status = status;
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        _local.Write(writer);
        writer.Write(room);
        writer.Write(status);
        Send(ObservationId.Vitals, bytes.ToArray(), _local.Forms);
    }

    internal void Forget(ushort id) {
        if (!_members.TryGetValue(id, out var peer)) return;
        _members.Remove(id);
        _entries.Remove(peer);
        if (_gates.Remove(peer, out var gate)) DestroyCopy(gate);
        if (_companions.Remove(peer, out var view)) view.Destroy();
        if (_partners.Remove(peer)) _dirty = true;
        RemoveCue(peer);
        if (_speaker == peer) HidePanel();
    }

    internal void Clear() {
        ResetDialogue();
        ReleasePets();
        foreach (var gate in _gates.Values) DestroyCopy(gate);
        _gates.Clear();
        _visit = 0;
        _members.Clear();
        _entries.Clear();
        _incoming.Clear();
        ResetCues();
        _partners.Clear();
        ClosePins();
    }

    // Mirror the native UI Charms FSM using the wearer's state, never the viewer's.
    private static string CharmName(byte id, uint forms) {
        var key = $"CHARM_NAME_{id}";
        if (id == 36 && forms == 0) {
            return GameText.Get(key + "_B", "UI") + " / " + GameText.Get(key + "_C", "UI");
        }
        key += id switch {
            23 when (forms & Heart) != 0 => "_G",
            24 when (forms & Greed) != 0 => "_G",
            25 when (forms & Strength) != 0 => "_G",
            36 => (forms & VoidHeart) != 0 ? "_C" : "_B",
            40 when (forms & Melody) != 0 => "_N",
            _ => ""
        };
        return GameText.Has(key, "UI") ? GameText.Get(key, "UI") : $"#{id}";
    }

    internal string Summary(ClientPlayerData player, bool detail) {
        var entry = Get(player);
        if (entry == null) return Label("gearPending");
        var status = Label(entry.Status switch {
            1 => "peerDead", 2 => "peerMoving", 3 => "peerBench", 4 => "peerWatch", _ => "peerActive"
        });
        var vitals = Label("peerVitals", entry.Health, entry.MaxHealth, entry.Blue, entry.Soul, entry.MaxSoul, entry.Reserve);
        if (!detail) return Label("peerShort", status, entry.Health + entry.Blue, entry.Soul + entry.Reserve);
        var zone = Zones.Name(entry.Zone);
        var charms = new List<string>();
        for (var i = 0; i < entry.CharmCount; i++) {
            charms.Add(CharmName(entry.Charms[i], entry.Forms));
        }
        return string.Join("\n", player.Username, status + "  " + zone, vitals,
            Label("gearNail", entry.NailLevel, entry.CharmSlots),
            charms.Count == 0 ? Label("gearEmpty") : string.Join("  ·  ", charms));
    }
}

internal static class Zones {
    private const string Sheet = "Map Zones";

    private static readonly Dictionary<byte, string> Names = new();

    private static TeamCherry.Localization.LanguageCode _language;

    public static string Name(byte zone) {
        var language = TeamCherry.Localization.Language.CurrentLanguage();
        if (language != _language) {
            _language = language;
            Names.Clear();
        }

        if (Names.TryGetValue(zone, out var name)) {
            return name;
        }

        var key = ((GlobalEnums.MapZone) zone).ToString();
        name = GameText.Has(key, Sheet) ? GameText.Get(key, Sheet).Replace("<br>", " ").Trim() : string.Empty;
        if (name.Length == 0 || name.Contains("#!#")) {
            var words = key.Replace('_', ' ').ToLowerInvariant();
            name = words.Length > 0 ? char.ToUpperInvariant(words[0]) + words.Substring(1) : key;
        }

        Names[zone] = name;
        return name;
    }

    public static void Clear() => Names.Clear();
}
