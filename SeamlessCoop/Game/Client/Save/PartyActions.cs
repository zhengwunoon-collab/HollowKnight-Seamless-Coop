// Adapted from HKMultiplayerMOD PartyActions.cs (MIT, Yesid Robayo, 70c71082).
using System.Collections.Generic;
using System.Linq;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Ui;
using static Hkmp.Ui.UiManager;

namespace Hkmp.Game.Client.Save;

internal sealed class PartyActions {
    private readonly NetClient _net;
    private readonly NailPurchase _purchase;
    internal readonly IEnumerable<ClientPlayerData> Members;
    private GiftBalance _balance;
    private GeoGift _pending;
    private string _recipient;
    internal ulong Login => _balance.Login;
    internal MatchHostLevel Match { get; private set; }
    internal int Applied => _purchase.AppliedGifts;
    internal string Message { get; private set; }

    internal PartyActions(NetClient net, IEnumerable<ClientPlayerData> members, NailPurchase purchase) {
        _net = net;
        Members = members;
        _purchase = purchase;
    }

    internal void Load(bool enabled, Dictionary<ushort, byte[]> save) {
        _balance = enabled && save.TryGetValue(GeoGift.Index, out var offer) ? GiftBalance.Read(offer) : default;
        Match = MatchHostLevel.Load(_net, Login, save);
        Entity.KnightCombat.Instance.Login = Login;
        Message = string.Empty;
    }

    private string _menuState;

    private void TraceMenu(string state) {
        if (_menuState == state) return;
        _menuState = state;
        _net.UpdateManager.TraceSession(state);
    }

    internal void Detach() {
        if (Login != 0) {
            SessionMenu.UpdateInstalled(null);
            TraceMenu("party-out");
        }
        Entity.KnightCombat.Instance.Detach();
        _balance = default;
        Match = null;
        _pending = default;
        _purchase.AppliedGifts = 0;
    }

    internal string Validate(ClientPlayerData target, int amount) {
        var pd = PlayerData.instance;
        var hero = HeroController.instance;
        if (!_net.IsConnected || Login == 0 || !Members.Contains(target)) return Label("offline");
        if (pd == null || hero == null || hero.cState.dead || _purchase.Pending) return Label("unavailable");
        if (_pending.Request != 0) return Label("sending");
        if (amount <= 0 || pd.geo <= 0) return Label("emptyWallet");
        if (pd.geo < amount) return Label("insufficient", amount, pd.geo);
        return null;
    }

    internal string TryGiftGeo(ClientPlayerData target, int amount) {
        var error = Validate(target, amount);
        if (error != null) return error;
        _recipient = target.Username;
        _pending = new GeoGift(Login, checked(System.Math.Abs(_balance.Receipt) + 1), target.Id,
            amount, PlayerData.instance.geo - Applied);
        _net.UpdateManager.SetSaveUpdate(GeoGift.Index, _pending.Bytes());
        Message = Label("sending");
        return null;
    }

    internal void Receive(byte[] bytes) {
        var next = GiftBalance.Read(bytes);
        if (Login == 0 || next.Login != Login || next.Revision <= _balance.Revision) return;
        _balance = next;
        if (_pending.Request != 0 && System.Math.Abs(next.Receipt) == _pending.Request) {
            Message = next.Receipt > 0 ? Label("sent", _pending.Amount, _recipient) : Label("refused");
            _pending = default;
        }
    }

    // As in PartyActions.GiveGeo/Update, wait for the native hero across loads.
    // Keep in-flight local pickups and T44 purchases separate from host delivery.
    internal int Update(bool ready) {
        if (Login == 0) return 0;
        var hero = HeroController.instance;
        var available = ready && hero && !hero.cState.dead;
        var installed = SessionMenu.UpdateInstalled(available ? this : null);
        TraceMenu(installed ? "party-ready" : !ready ? "party-wait" : !hero ? "party-loading" :
            hero.cState.dead ? "party-dead" : "party-ui");
        if (!available || _balance.Net == Applied) return 0;
        var delta = _balance.Net - Applied;
        if (delta > 0) {
            hero.AddGeo(delta);
            InternalChatBox?.AddMessage(Label("received", delta));
        } else {
            hero.TakeGeo(-delta);
        }
        _purchase.AppliedGifts = _balance.Net;
        return delta;
    }
}
