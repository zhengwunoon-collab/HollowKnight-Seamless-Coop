// Adapted from HKMultiplayerMOD Game/World/AbsentEssence.cs (Yesid Robayo, MIT).
// Use the actual native Get and the member receipt instead of inferring a grant from location.
using System;
using System.Collections.Generic;
using Hkmp.Logging;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Ui;
using Hkmp.Util;
using HutongGames.PlayMaker.Actions;

namespace Hkmp.Game.Client.Save;

internal sealed class AbsentEssence {
    private readonly NetClient _net;
    private readonly ulong _login;
    private uint _sequence;
    private byte _issued;
    private byte _applied;
    private byte _sent;
    private int _balance;
    private byte _reservedWakes;
    private byte _sentWakes;
    private byte _ghosts;
    private byte _graves;
    internal bool Graves { get; private set; }
    internal bool GhostClaims { get; private set; }

    internal static AbsentEssence Load(NetClient net, ulong login, Dictionary<ushort, byte[]> save) {
        if (login == 0 || !save.ContainsKey(WarriorEssence.ReceiptIndex)) return null;
        var index = SaveDataMapping.Instance.PlayerDataIndices[WarriorEssence.Balance];
        var balance = save.TryGetValue(index, out var value) ? BitConverter.ToInt32(value, 0) : 0;
        // A native host image can be newer than the last committed member receipt.
        PlayerData.instance.dreamOrbs = balance;
        var ghosts = save.Remove(WarriorEssence.OfferIndex, out var enabled) && enabled is [2] or [3];
        var wakes = DreamWake.Claims(save, ghosts);
        foreach (var wake in ghosts ? DreamWake.All : DreamWake.Both)
            PlayerData.instance.SetBoolInternal(wake.Claim, (wakes & wake.Bit) != 0);
        return new AbsentEssence(net, login, WarriorEssence.Receipt(save), balance) {
            GhostClaims = ghosts, Graves = enabled is [3], _sentWakes = wakes
        };
    }

    private AbsentEssence(NetClient net, ulong login, int receipt, int balance) {
        _net = net;
        _login = login;
        _graves = WarriorEssence.UnpaidGraves(receipt);
        _issued = (byte)receipt;
        _reservedWakes = (byte)(receipt >> 16);
        _applied = _sent = (byte)(receipt >> 8);
        _balance = balance;
    }

    internal void Receive(byte[] receipt) {
        if (Graves ? receipt.Length != 12 || BitConverter.ToUInt64(receipt, 4) != _login :
            receipt.Length != sizeof(int)) return;
        _graves |= receipt[3];
        _issued |= receipt[0];
        _reservedWakes |= receipt[2];
    }

    internal bool PersonalGrave(string field) =>
        Graves && field != null && (_graves & ~_issued) != 0 &&
        WarriorEssence.Warriors.TryGetValue(field, out var warrior) &&
        (_graves & ~_issued & warrior.Bit) != 0 && PlayerData.instance.hasDreamNail &&
        PlayerData.instance.GetInt(field) == WarriorEssence.Absorbed;

    // Xero, Gorb and Marmu also gate the entire additive scene on the
    // absorption flag. Only this Knight can see the unfinished conversation.
    internal void LoadGrave(On.SceneAdditiveLoadConditional.orig_OnEnable orig, SceneAdditiveLoadConditional loader) {
        var field = loader.needsPlayerDataInt;
        if (!PersonalGrave(field) || WarriorEssence.Warriors[field].Scenes is not [_, var content] ||
            loader.sceneNameToLoad != content ||
            WarriorEssence.Field(loader.gameObject.scene.name) != field) {
            orig(loader);
            return;
        }
        loader.needsPlayerDataInt = "";
        try { orig(loader); } finally { loader.needsPlayerDataInt = field; }
    }

    // Both Inspect and Dream Nail must see defeated (1). Never rewind
    // PlayerData or the encounter, even for the duration of a callback.
    internal void ReadGrave(On.HutongGames.PlayMaker.Actions.GetPlayerDataInt.orig_OnEnter orig, GetPlayerDataInt action) {
        if (action.State?.Name is "Init" or "Convo Choice" or "Wounded?" or "Defeated?" &&
            action.Fsm.Name == "Conversation Control" && action.Owner.name == "Ghost Warrior NPC" &&
            PersonalGrave(action.intName.Value) &&
            action.Owner.scene.name == WarriorEssence.Warriors[action.intName.Value].Scenes[^1]) {
            action.storeValue.Value = 1;
            action.Finish();
            return;
        }
        orig(action);
    }

    internal static void GraveRetry() => UiManager.InternalChatBox?.AddMessage(UiManager.Label("graveRetry"));

    internal void OnNativeGet(On.HutongGames.PlayMaker.Actions.PlayerDataIntAdd.orig_OnEnter orig,
        PlayerDataIntAdd action) {
        if (action.intName?.Value != WarriorEssence.Balance || action.State?.Name != "Get" ||
            action.Fsm.Name != "Conversation Control") {
            orig(action);
            return;
        }
        if (action.Owner.name != "Ghost Warrior NPC") {
            if (GhostClaims) {
                foreach (var ghost in DreamWake.Ghosts) {
                    if (action.Owner.name != ghost.Entrance ||
                        action.amount.Value != ghost.Orbs) continue;
                    var pd = PlayerData.instance;
                    if (((_ghosts | _sentWakes) & ghost.Bit) != 0) {
                        action.Finish();
                        return;
                    }
                    // Get pays before Collected writes the personal flag. Bind
                    // the flag to the successful native credit, not a later tick.
                    var before = pd.dreamOrbs;
                    orig(action);
                    if (pd.dreamOrbs == before + ghost.Orbs) _ghosts |= ghost.Bit;
                    return;
                }
            }
            orig(action);
            return;
        }

        var field = action.Fsm.Variables.GetFsmString("PD Int Name").Value;
        if (!WarriorEssence.Warriors.TryGetValue(field, out var warrior) ||
            !Array.Exists(warrior.Scenes, scene => scene == action.Owner.scene.name) ||
            action.amount.Value != warrior.Amount) {
            orig(action);
            return;
        }
        if (PersonalGrave(field)) {
            // Preserve native animation, sound and cleanup. Settle applies
            // the actual credit only after the server checkpoint succeeds.
            var room = _net.UpdateManager.Room;
            if (action.Owner.activeInHierarchy && SaveManager.CanSettleReward() && room.Generation != 0)
                _net.UpdateManager.SetSaveUpdate(WarriorEssence.OfferIndex, Finale.Signal(_login, room, warrior.Bit));
            else GraveRetry();
            action.Finish();
            return;
        }
        if ((_applied & warrior.Bit) != 0 || PlayerData.instance.GetInt(field) != 1 ||
            !action.Owner.activeInHierarchy || !SaveManager.CanSettleReward()) {
            action.Finish();
            return;
        }
        _applied |= warrior.Bit;
        orig(action);
    }

    internal void OnCollected(SetPlayerDataInt action) {
        var field = action.intName.Value;
        if (action.value.Value != WarriorEssence.Absorbed || action.State?.Name != "Collected" ||
            action.Fsm.Name != "Conversation Control" || action.Owner.name != "Ghost Warrior NPC" ||
            !WarriorEssence.Warriors.TryGetValue(field, out var warrior) || (_graves & warrior.Bit) != 0) return;
        // The absorber may be a guest in the simulator's room.
        _net.UpdateManager.SetSaveUpdate(SaveDataMapping.Instance.PlayerDataIndices[field],
            BitConverter.GetBytes(WarriorEssence.Absorbed));
    }

    private byte SettleWakes(PlayerData pd) {
        var paid = _sentWakes;
        foreach (var wake in DreamWake.Both) {
            if ((paid & wake.Bit) != 0) continue;
            if (!pd.GetBoolInternal(wake.Claim)) {
                // Let the native Get Up listener run first. A rejoining
                // participant can instead settle safely at their checkpoint.
                if ((_reservedWakes & wake.Bit) == 0 || !HeroController.instance.acceptingInput ||
                    HeroController.instance.controlReqlinquished || SceneUtil.GetCurrentSceneName() == wake.Battle) continue;
                pd.SetBoolInternal(wake.Claim, true);
                global::GameManager.instance.IntAdd(WarriorEssence.Balance, wake.Orbs);
                Logger.Info($"[T54] personal wake +{wake.Orbs} source={wake.Claim}");
            }
            paid |= wake.Bit;
        }
        return (byte)(paid | _ghosts);
    }

    internal void Settle(PlayerData pd) {
        if ((_issued & ~_applied) != 0) {
            foreach (var warrior in WarriorEssence.Warriors.Values) {
                if ((_issued & ~_applied & warrior.Bit) == 0) continue;
                global::GameManager.instance.IntAdd(WarriorEssence.Balance, warrior.Amount);
                _applied |= warrior.Bit;
                if (Graves && (_graves & warrior.Bit) != 0) {
                    // Native Get displayed the pre-commit balance. Refresh the same
                    // counter only after this member's one-time credit has landed.
                    PlayMakerFSM.BroadcastEvent("DREAM ORB COLLECT");
                    UiManager.InternalChatBox?.AddMessage(UiManager.Label("gravePaid", warrior.Amount));
                }
                Logger.Info($"[T54] personal Essence +{warrior.Amount} claimed={_applied}");
            }
        }
        // Do not persist a native Get ahead of its world commit. Retrying after
        // disconnect restores both the personal total and claims from the same save.
        var wakes = SettleWakes(pd);
        if ((_applied & ~_issued) != 0 || _sent == _applied && _balance == pd.dreamOrbs && _sentWakes == wakes) return;
        _sentWakes = wakes;
        _sent = _applied;
        _balance = pd.dreamOrbs;
        var update = new EssenceUpdate(_login, ++_sequence, _balance, _applied) { Wakes = wakes };
        _net.UpdateManager.SetSaveUpdate(WarriorEssence.ReceiptIndex, update.Bytes());
    }
}
