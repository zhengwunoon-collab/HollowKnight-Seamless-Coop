// MatchHostLevel.Sitting, Request, OnData, Summarize, Confirm and session reset
// adapted from HKMultiplayerMOD 999e9563 (MIT, Copyright 2026 Yesid Robayo).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Hkmp.Game.Server;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using UnityEngine;
using GameText = TeamCherry.Localization.Language;
using static Hkmp.Ui.UiManager;

namespace Hkmp.Game.Client.Save;

internal sealed class MatchSource(ushort id, bool host, string name) {
    internal ushort Id => id;
    internal bool Host => host;
    internal string Name => name;
}

internal sealed class MatchHostLevel(NetClient net, ulong login) {
    internal bool Host { get; private set; }
    internal bool Allowed { get; private set; }
    internal bool SupportsExtras { get; private set; }
    internal bool MatchedMap { get; private set; }
    internal byte CharmGuard { get; private set; }
    internal MatchExtras Extras { get; private set; }
    internal bool SupportsPeers { get; private set; }
    internal bool Committing => _committing;
    internal MatchSource[] Sources { get; private set; } = [];
    private int _roster;
    private MatchSource _source;
    private MatchCategory _categories;
    internal bool SupportsKingsoul { get; private set; }
    private int Detail => (_categories & MatchCategory.Kingsoul) != 0 ? 20 : 18;
    internal bool NeedsRoyalConsent => WaitingConfirm && Detail == 20 && _preview[MatchLevel.Header + 19] != 0;
    private byte[] _receipt;
    private CurrentSave _offered;
    private string _status = string.Empty;
    private byte[] _preview;
    internal string Status => _pending
        ? WaitingConfirm ? Summarize(_preview) : Label("matchRetry")
        : _status.Length == 0 ? string.Empty : Label(_status) +
            (_status == "matchCurrent" && SupportsPeers && _preview != null ? Summarize(_preview, true) : "");
    private int _revision = -1, _request;
    private uint _visit;
    private bool _waiting, _pending, _committing;
    private float _pendingUntil;
    internal bool WaitingConfirm => _pending && Time.unscaledTime < _pendingUntil;

    internal static MatchHostLevel Load(NetClient net, ulong login, Dictionary<ushort, byte[]> save) {
        if (login == 0 || !save.TryGetValue(MatchLevel.Index, out var bytes)) return null;
        save.Remove(MatchLevel.Index);
        var match = new MatchHostLevel(net, login);
        match.Receive(bytes, null);
        return match._revision < 0 ? null : match;
    }

    private bool _resting;
    internal bool Resting {
        get => _resting;
        set {
            if (_resting && !value && (_waiting || _pending)) Cancel();
            _resting = value;
        }
    }

    private bool Sitting() {
        var pd = PlayerData.instance;
        var hero = HeroController.instance;
        return Resting && pd != null && hero != null && pd.atBench && PlayableHero.BenchControl(hero) &&
            !hero.cState.dead && !hero.cState.transitioning;
    }

    private void Send(MatchAction action, int number, MatchExtras extras = MatchExtras.None) =>
        net.UpdateManager.SetSaveUpdate(MatchLevel.Index, new MatchLevel(action, login, _visit, number).Offer(extras));

    internal void FetchSources() {
        if (!SupportsPeers || _committing) return;
        Cancel();
        Sources = [];
        if (!Allowed || !net.IsConnected) { _status = "matchOff"; return; }
        if (!Sitting()) { _status = "matchBench"; return; }
        _visit = net.UpdateManager.Room.Visit;
        _waiting = true;
        _status = "matchWait";
        _roster = ++_request;
        Send(MatchAction.Sources, _roster);
    }

    internal void RequestPeer(MatchSource source, MatchCategory categories) {
        if (!SupportsPeers || _committing) return;
        Cancel();
        if (!Allowed || !net.IsConnected) { _status = "matchOff"; return; }
        if (!Sitting()) { _status = "matchBench"; return; }
        if (!Sources.Contains(source)) { _status = "matchSourceLeft"; return; }
        if (categories == MatchCategory.None || (categories & ~MatchLevel.Available(SupportsKingsoul)) != 0) return;
        _source = source;
        _categories = categories;
        Extras = (MatchExtras)(((int)categories >> 7) & 3);
        _visit = net.UpdateManager.Room.Visit;
        _waiting = true;
        _status = "matchWait";
        _request++;
        SendSelection(MatchAction.Request);
    }

    private void SendSelection(MatchAction action) => net.UpdateManager.SetSaveUpdate(MatchLevel.Index,
        new MatchLevel(action, login, _visit, _request).Selection(_roster, _source.Id, _categories));

    internal void Toggle() {
        if (Host && net.IsConnected) Send(Allowed ? MatchAction.Disable : MatchAction.Enable, _revision);
    }

    internal void Request(MatchExtras extras = MatchExtras.None) {
        if (SupportsPeers || _committing || !SupportsExtras && extras != MatchExtras.None) return;
        Cancel();
        Extras = extras;
        if (!net.IsConnected || Host || !Allowed) { _status = "matchOff"; return; }
        if (!Sitting()) { _status = "matchBench"; return; }
        _visit = net.UpdateManager.Room.Visit;
        _waiting = true;
        _pending = false;
        _status = "matchWait";
        Send(MatchAction.Request, ++_request, Extras);
    }

    internal void Cancel() {
        if (_committing) return;
        if ((_waiting || _pending) && net.IsConnected) Send(MatchAction.Cancel, _request);
        _pending = _waiting = false;
        _preview = _receipt = null;
        _offered = null;
        _status = string.Empty;
    }

    internal void Confirm() => Commit(false);
    internal void ConfirmKingsoul() => Commit(true);

    private void Commit(bool royalConsent) {
        if (_committing) return;
        if (!WaitingConfirm || NeedsRoyalConsent != royalConsent || !Sitting() || !Allowed || !net.IsConnected ||
            net.UpdateManager.Room.Visit != _visit) {
            Cancel();
            _status = "matchRetry";
            return;
        }
        _pending = false;
        _committing = true;
        _status = "matchWait";
        if (SupportsPeers) SendSelection(royalConsent ? MatchAction.ConfirmKingsoul : MatchAction.Confirm);
        else Send(MatchAction.Confirm, _request, Extras);
    }

    internal void Receive(byte[] bytes, Action<ushort, byte[]> apply) {
        var msg = MatchLevel.Read(bytes);
        if (msg.Login != login) return;
        if (msg.Action == MatchAction.Settings && (bytes.Length - MatchLevel.Header is 2 or 3 ||
                bytes.Length == MatchLevel.Header + 4 && bytes[MatchLevel.Header + 3] is 3 or 4 ||
                bytes.Length == MatchLevel.Header + 5 && bytes[MatchLevel.Header + 3] == 4)) {
            if (msg.Request <= _revision) return;
            SupportsPeers = bytes.Length >= MatchLevel.Header + 4;
            CharmGuard = bytes.Length == MatchLevel.Header + 5 ? bytes[MatchLevel.Header + 4] : (byte)0;
            SupportsKingsoul = SupportsPeers && bytes[MatchLevel.Header + 3] == 4;
            SupportsExtras = bytes.Length >= MatchLevel.Header + 3;
            MatchedMap |= SupportsExtras && bytes[MatchLevel.Header + 2] == 1;
            _revision = msg.Request;
            Allowed = bytes[MatchLevel.Header] == 1;
            Host = bytes[MatchLevel.Header + 1] == 1;
            if (_pending || _waiting) {
                _pending = _waiting = false;
                _status = Allowed ? "matchRetry" : "matchOff";
            }
            return;
        }
        if (msg.Request != _request || msg.Visit != _visit || (!_waiting && !_committing)) return;
        if (msg.Action == MatchAction.Sources && SupportsPeers && _waiting && msg.Request == _roster) {
            var list = new Packet(bytes.Skip(MatchLevel.Header).ToArray());
            var count = list.ReadByte();
            var members = new MatchSource[count];
            for (var i = 0; i < count; i++)
                members[i] = new MatchSource(list.ReadUShort(), list.ReadBool(), list.ReadString());
            Sources = members;
            _waiting = false;
            _status = count == 0 ? "matchNoSource" : string.Empty;
        } else if (msg.Action == MatchAction.Preview && _waiting &&
            (SupportsPeers ? bytes.Length > MatchLevel.Header + Detail :
                bytes.Length == MatchLevel.Header + (Extras == MatchExtras.None ? 7 : 13))) {
            _waiting = false;
            if (SupportsPeers) {
                _receipt = bytes.Skip(MatchLevel.Header + Detail).ToArray();
                _offered = new CurrentSave();
                _offered.ReadData(new Packet(_receipt));
                if (!ValidPreview(_offered.SaveData, bytes, _categories)) {
                    _status = "matchRetry";
                    return;
                }
            }
            _pending = true;
            _pendingUntil = Time.unscaledTime + MatchLevel.ConfirmSeconds;
            _preview = bytes;
        } else if (msg.Action == MatchAction.Applied && _committing && apply != null) {
            _committing = false;
            var receipt = bytes.Skip(MatchLevel.Header).ToArray();
            if (SupportsPeers && (_receipt == null || !_receipt.SequenceEqual(receipt))) {
                _status = "matchRetry";
                return;
            }
            var data = _offered;
            _offered = null;
            if (!SupportsPeers) {
                data = new CurrentSave();
                data.ReadData(new Packet(receipt));
                if (data.SaveData.Any(entry => !MatchProgress.IsGain(entry.Key, entry.Value, Extras))) {
                    _status = "matchRetry";
                    return;
                }
            }
            MatchedMap |= data.SaveData.Remove(SaveDataMapping.Instance.MatchedMap);
            if (data.SaveData.Remove(SaveDataMapping.Instance.MatchedCharms, out var guard)) CharmGuard = guard[0];
            foreach (var entry in data.SaveData) apply(entry.Key, entry.Value);
            // The bench's native Update Map ran before the offer. Use the same
            // placement rules once, after both room lists and all flags applied.
            if ((Extras & MatchExtras.Maps) != 0 && PlayerData.instance is { hasMap: true } pd) {
                pd.UpdateGameMap();
                var map = MapManager.GetGameMap();
                if (map) map.SetupMap(false);
            }
            if (Host) Server.Save.CampaignFiles.OwnerApplied();
            _status = "matchDone";
        } else if (msg.Action == MatchAction.Departed && SupportsPeers) {
            _waiting = _committing = false;
            _status = "matchSourceLeft";
        } else if (msg.Action is MatchAction.Refused or MatchAction.Current) {
            _preview = bytes.Length == MatchLevel.Header + Detail ? bytes : null;
            _waiting = _committing = false;
            _status = msg.Action == MatchAction.Current ? "matchCurrent" : "matchRetry";
        }
    }

    // Bind the visible consent to the exact receipt before enabling either button.
    internal static bool ValidPreview(Dictionary<ushort, byte[]> gains, byte[] preview, MatchCategory selected) {
        if (gains.Any(e => !MatchProgress.SelectedGain(e.Key, e.Value, selected))) return false;
        if ((selected & MatchCategory.Kingsoul) == 0) return true;
        var fields = SaveDataMapping.Instance.PlayerDataIndices;
        var before = preview[MatchLevel.Header + 18];
        var after = preview[MatchLevel.Header + 19];
        if (!gains.TryGetValue(fields["royalCharmState"], out var state))
            return before == 0 && after == 0 && !gains.ContainsKey(fields["gotQueenFragment"]) &&
                !gains.ContainsKey(fields["gotCharm_36"]);
        return before < 3 && after != before && (before | after) == after &&
            BitConverter.ToInt32(state, 0) == after;
    }

    // Read the same UI keys as the native inventory. No names or extra data
    // travel over the wire. Keep the translated count if a label is missing.
    internal static string ItemKey(string field, byte[] value) => field switch {
        "hasDash" => "INV_NAME_DASH",
        "hasShadowDash" => "INV_NAME_SHADOWDASH",
        "hasWalljump" => "INV_NAME_WALLJUMP",
        "hasDoubleJump" => "INV_NAME_DOUBLEJUMP",
        "hasSuperDash" => "INV_NAME_SUPERDASH",
        "hasAcidArmour" => "INV_NAME_ACIDARMOUR",
        "hasKingsBrand" => "INV_NAME_KINGSBRAND",
        "hasLantern" => "INV_NAME_LANTERN",
        "hasCyclone" => "INV_NAME_ART_CYCLONE",
        "hasDashSlash" => "INV_NAME_ART_DASH",
        "hasUpwardSlash" => "INV_NAME_ART_UPPER",
        "fireballLevel" => "INV_NAME_SPELL_FIREBALL" + value[0],
        "quakeLevel" => "INV_NAME_SPELL_QUAKE" + value[0],
        "screamLevel" => "INV_NAME_SPELL_SCREAM" + value[0],
        _ when field.StartsWith("gotCharm_", StringComparison.Ordinal) => "CHARM_NAME_" + field.Substring(9),
        _ => null
    };

    internal string RoyalDifference => Label("matchRoyalChange",
        Label("matchStage" + _preview[MatchLevel.Header + 18]),
        Label("matchStage" + _preview[MatchLevel.Header + 19]));

    private string Summarize(byte[] bytes, bool hintsOnly = false) {
        var text = new StringBuilder();
        void Add(string part) {
            if (text.Length > 0 || hintsOnly) text.Append(SupportsPeers ? "\n" : ", ");
            text.Append(part);
        }
        void Items(MatchCategory category, int count, string fallback) {
            if (_offered == null) { Add(fallback); return; }
            var names = new List<string>();
            foreach (var pair in _offered.SaveData) {
                if (!SaveDataMapping.Instance.PlayerDataIndices.TryGetValue(pair.Key, out var field) ||
                    MatchProgress.Category(field) != category) continue;
                var key = ItemKey(field, pair.Value);
                if (key != null && GameText.Has(key, "UI")) names.Add(GameText.Get(key, "UI"));
            }
            if (names.Count != count) { Add(fallback); return; }
            var line = "";
            foreach (var name in names) {
                if (line.Length > 0 && line.Length + name.Length > 44) { Add(line); line = ""; }
                line += (line.Length > 0 ? "  ·  " : "") + name;
            }
            Add(line);
        }
        var fields = bytes.Length == MatchLevel.Header + 7 ? 7 : 12;
        if (SupportsPeers) {
            if (NeedsRoyalConsent) Add(RoyalDifference);
            var bits = bytes[MatchLevel.Header + 13];
            if ((bits & 1) != 0) Add(Label("matchBasicNail"));
            if ((bits & 2) != 0) Add(Label("matchDreamUpgrade"));
            if ((bits & 4) != 0) Add(Label("matchDreamGate"));
            if ((bits & 8) != 0) Add(Label("matchNeedNail"));
            if ((bits & 16) != 0) Add(Label("matchNeedCharms"));
            if ((bits & 32) != 0) Add(Label("matchNeedPass"));
            var arts = bytes[MatchLevel.Header + 16];
            var items = bytes[MatchLevel.Header + 17];
            if (arts != 0) Items(MatchCategory.Nail, arts, Label("matchNail", "+" + arts));
            if (items != 0) Items(MatchCategory.Basic, items, Label("matchBasic", "+" + items));
            if (bytes[MatchLevel.Header + 15] != 0)
                Add(Label("matchNailGrade", bytes[MatchLevel.Header + 14], bytes[MatchLevel.Header + 15]));
        }
        for (var i = 0; i < fields; i++) {
            if (SupportsPeers && i == 3) continue;
            var count = i == 11 ? BitConverter.ToUInt16(bytes, MatchLevel.Header + i) : bytes[MatchLevel.Header + i];
            if (count == 0) continue;
            var fallback = SupportsPeers && i == 0 ? Label("matchMovement", "+" + count) : Label("matchGain" + i, count);
            if (SupportsPeers && !hintsOnly && i <= 2)
                Items(i == 0 ? MatchCategory.Movement : i == 1 ? MatchCategory.Spells : MatchCategory.Charms, count, fallback);
            else Add(fallback);
        }
        return text.ToString();
    }
}
