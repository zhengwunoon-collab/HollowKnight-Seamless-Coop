// Adapted from HKMultiplayerMOD PantheonTogether (MIT, Yesid Robayo, c959be1).
// Keep the original selectors. No remote command starts an idle Knight's run.
using System;
using System.Linq;
using Hkmp.Game.Client.Entity;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Ui;
using Hkmp.Util;
using HutongGames.PlayMaker.Actions;
using UnityEngine;
using UnityEngine.EventSystems;
using static Hkmp.Networking.Packet.Data.GodhomeDoor;
using GM = global::GameManager;
using Bindings = BossSequenceController.ChallengeBindings;

namespace Hkmp.Game.Client.Save;

internal sealed class GodhomeEntry {
    private readonly NetClient _net;
    private readonly BossSpectator _boss;
    internal uint Attempt => _run.Attempt;
    private ulong _login;
    private uint _request;
    private Ticket _offer, _run;
    private byte[] _pendingDoor;
    private BossStatue _statue;
    private BossSequenceDoor _door;
    private BossChallengeUI _statueMenu;
    private BossDoorChallengeUI _doorMenu;
    private bool _approved, _submitting, _reviewed, _applying, _rejoining;
    private TransitionPoint _restExit;
    private Collider2D _readyKnight;
    private bool _released;
    private On.TransitionPoint.orig_TryDoTransition _crossGate;

    internal GodhomeEntry(NetClient net, BossSpectator boss) {
        _net = net;
        _boss = boss;
    }

    internal void Connect(ulong login, byte[] offer) {
        Disconnect();
        if (login == 0) return;
        _login = login;
        On.BossChallengeUI.Setup += Statue;
        On.BossChallengeUI.LoadBoss_int_bool += SelectLevel;
        On.BossSequenceDoor.IsEnteringFromGate += Returning;
        On.BossDoorChallengeUI.Setup += Door;
        On.BossDoorChallengeUI.Begin += Begin;
        On.BossDoorChallengeUIBindingButton.OnSubmit += Toggle;
        On.BossSequenceController.SetupNewSequence += Setup;
        On.TransitionPoint.TryDoTransition += WaitForParty;
        On.GameManager.BeginSceneTransition += Transition;
        On.HutongGames.PlayMaker.Actions.PlayerDataBoolTest.OnEnter += Ending;
        if (GodhomeDoor.Read(offer, login, default, out var run) && offer[0] == Resume &&
            SaveDataMapping.Instance.PlayerDataIndices.TryGetValue(run.Field, out string field)) {
            _run = run;
            _rejoining = true;
            var tier = Tier(field);
            _boss.ContinueAt(Foyer(tier), tier switch { 0 => "left1", 5 => "bot1", _ => "top1" }, field);
        }
    }

    internal void Disconnect() {
        if (_login == 0) return;
        On.BossChallengeUI.Setup -= Statue;
        On.BossChallengeUI.LoadBoss_int_bool -= SelectLevel;
        On.BossSequenceDoor.IsEnteringFromGate -= Returning;
        On.BossDoorChallengeUI.Setup -= Door;
        On.BossDoorChallengeUI.Begin -= Begin;
        On.BossDoorChallengeUIBindingButton.OnSubmit -= Toggle;
        On.BossSequenceController.SetupNewSequence -= Setup;
        On.TransitionPoint.TryDoTransition -= WaitForParty;
        On.GameManager.BeginSceneTransition -= Transition;
        On.HutongGames.PlayMaker.Actions.PlayerDataBoolTest.OnEnter -= Ending;
        _login = 0;
        _run = default;
        _rejoining = false;
        Clear();
    }

    private void Clear() {
        _offer = default;
        _pendingDoor = null;
        _statue = null;
        _door = null;
        _statueMenu = null;
        _doorMenu = null;
        _readyKnight = null;
        _restExit = null;
        _crossGate = null;
        _released = _approved = _reviewed = _submitting = false;
    }

    private void Send(byte op, Ticket ticket) =>
        _net.UpdateManager.SetSaveUpdate(GodhomeDoor.Index, ticket.Bytes(op, _login, _net.UpdateManager.Room));

    private void InspectField(string field) {
        if (!SaveDataMapping.Instance.PlayerDataIndices.TryGetValue(field, out ushort index)) return;
        _offer = new Ticket(index, 0, 0, 0, 0, ++_request);
        InspectWhenReady();
    }

    // The native selector can open before this visit has a server generation.
    // The first room bootstrap completes the pending inspection in that case.
    internal void InspectWhenReady() {
        if (_offer.Request != 0 && !_reviewed && _net.UpdateManager.Room.Generation != 0)
            Send(Inspect, _offer);
    }

    private void Statue(On.BossChallengeUI.orig_Setup orig, BossChallengeUI ui, BossStatue statue,
        string sheet, string key, string descriptionSheet, string description) {
        Clear();
        if (statue && !statue.hasNoTiers) {
            _statueMenu = ui;
            _statue = statue;
            InspectField(statue.UsingDreamVersion ? statue.dreamStatueStatePD : statue.statueStatePD);
        }
        orig(ui, statue, sheet, key, descriptionSheet, description);
    }

    // PantheonTogether.InstallHooks. Start checks the gate before the native
    // dream return resolves its per-door suffix. Only open that return path.
    private static bool Returning(On.BossSequenceDoor.orig_IsEnteringFromGate orig, BossSequenceDoor door) =>
        orig(door) || door.dreamReturnGate && GM.instance.GetEntryGateName() == "door_dreamReturn" &&
        PlayerData.instance.bossReturnEntryGate == door.dreamReturnGate.name;

    private void Door(On.BossDoorChallengeUI.orig_Setup orig, BossDoorChallengeUI ui, BossSequenceDoor door) {
        Clear();
        orig(ui, door);
        _door = door;
        _doorMenu = ui;
        InspectField(door.playerDataString);
    }

    private void SelectLevel(On.BossChallengeUI.orig_LoadBoss_int_bool orig, BossChallengeUI ui, int level, bool hide) {
        if (_approved || ui != _statueMenu) { orig(ui, level, hide); return; }
        if (!_reviewed || _submitting || level < 0 || level > 2) return;
        if (_offer.Attempt != 0) level = _offer.Choice;
        else if (level == 2 && !(_statue.UsingDreamVersion ? _statue.DreamStatueState : _statue.StatueState).completedTier2)
            return;
        var boss = _statue.UsingDreamVersion ? _statue.dreamBossScene : _statue.bossScene;
        var field = SaveDataMapping.Instance.PlayerDataIndices[_offer.Field];
        if (Route(field, (byte) level, false)?[0] != Arena(boss, level)) return;
        _submitting = true;
        Send(Enter, _offer with { Choice = (byte) level });
    }

    private static string Arena(BossScene boss, int level) =>
        level switch { 0 => boss.Tier1Scene, 1 => boss.Tier2Scene, _ => boss.Tier3Scene };

    private BossDoorChallengeUIBindingButton[] Buttons =>
        [_doorMenu.boundNailButton, _doorMenu.boundHeartButton, _doorMenu.boundCharmsButton, _doorMenu.boundSoulButton];

    private void Toggle(On.BossDoorChallengeUIBindingButton.orig_OnSubmit orig,
        BossDoorChallengeUIBindingButton button, BaseEventData eventData) {
        if (!_applying && _doorMenu && (_offer.Attempt != 0 || _submitting) && Buttons.Contains(button)) return;
        orig(button, eventData);
    }

    private void Begin(On.BossDoorChallengeUI.orig_Begin orig, BossDoorChallengeUI ui) {
        if (_approved || ui != _doorMenu) { orig(ui); return; }
        if (!_reviewed || _submitting) return;
        if (Tier(_door.playerDataString) == 5 && PlayerData.instance.royalCharmState != 4) {
            ui.Hide();
            return;
        }
        var sequence = _door.bossSequence;
        var route = Route(_door.playerDataString, 0, false);
        if (route == null || route.Length != sequence.Count) return;
        var skip = false;
        for (var i = 0; i < sequence.Count; ++i) {
            if (!sequence.CanLoad(i) && route[i] == "GG_Grey_Prince_Zote") skip = true;
            else if (sequence.GetSceneAt(i) != route[i]) return;
        }
        var bindings = 0;
        var buttons = Buttons;
        for (var i = 0; i < buttons.Length; ++i)
            if (buttons[i].Selected) bindings |= 1 << i;
        _submitting = true;
        Send(Enter, _offer with {
            Choice = _offer.Attempt == 0 ? (byte) bindings : _offer.Choice, Flags = (byte) (skip ? 1 : 0)
        });
    }

    private void ShowOffer(Ticket offer) {
        _offer = offer;
        _reviewed = true;
        if (_statueMenu) {
            var items = new[] { _statueMenu.tier1Button, _statueMenu.tier2Button, _statueMenu.tier3Button };
            if (offer.Attempt == 0) return;
            var item = items[offer.Choice];
            foreach (var other in items) other.SetupNavigation(other == item, item, item);
            _statueMenu.RecordLastSelected(offer.Choice);
            item.button.Select();
            _statueMenu.descriptionText.text = UiManager.Label("joinGodhome");
        } else if (_doorMenu && offer.Attempt != 0) {
            _doorMenu.descriptionText.text = UiManager.Label("joinGodhome");
            var buttons = Buttons;
            _applying = true;
            try {
                for (var i = 0; i < buttons.Length; ++i)
                    if (buttons[i].Selected != ((offer.Choice & 1 << i) != 0)) buttons[i].OnSubmit(null);
            } finally { _applying = false; }
        }
        // Proceed clears selection before Begin. If a teammate started first,
        // the server returns a revised offer for review. Restore the native
        // first control without accepting the new attempt on the player's behalf.
        if (_doorMenu && EventSystem.current && !EventSystem.current.currentSelectedGameObject &&
            _doorMenu.GetComponent<CanvasGroup>().interactable)
            EventSystem.current.SetSelectedGameObject(_doorMenu.boundNailButton.gameObject);
    }

    internal void FinishVisit() {
        if (_pendingDoor == null) return;
        var pending = _pendingDoor;
        _pendingDoor = null;
        Receive(pending);
    }

    internal void Receive(byte[] bytes) {
        if (_login == 0) return;
        var updates = _net.UpdateManager;
        if (updates.Room.Generation == 0) {
            // The reliable redirect can precede the baseline. Revalidate its
            // login, visit and generation once that exact room is ready.
            if (_run.Attempt != 0 && GodhomeDoor.Pending(bytes, _login, updates.PendingVisit))
                _pendingDoor = bytes;
            return;
        }
        if (!GodhomeDoor.Read(bytes, _login, updates.Room, out var ticket)) return;
        if (bytes[0] == Ready) {
            if (_run.Attempt != ticket.Attempt || !_restExit || !_readyKnight) return;
            _released = true;
            _crossGate(_restExit, _readyKnight);
            return;
        }
        if (bytes[0] == Closed && ticket.Attempt != 0 && ticket.Attempt == _run.Attempt) {
            _run = default;
            _rejoining = false;
            _boss.CancelGodhomeReturn();
            // DREAM EXIT consumes ggEndScene, which only exists on an actual
            // final victory. A retired visit has no victory or native end film.
            if (BossSceneController.Instance) GM.instance.StartCoroutine(LeaveExpired(BossSceneController.Instance));
            return;
        }
        if (bytes[0] == Resume && ticket.Attempt == _run.Attempt) {
            if (!_rejoining && ticket.Stage <= _run.Stage) return;
            _run = ticket;
            if (_rejoining) {
                Reenter(SceneUtil.GetCurrentSceneName());
                return;
            }
            var seq = CurrentSequence();
            if (seq && ticket.Stage < seq.Count) ChangeStage(seq, ticket);
            return;
        }
        if (_offer.Request != ticket.Request || _offer.Field != ticket.Field ||
            !(_doorMenu && _doorMenu.isActiveAndEnabled || _statueMenu && _statueMenu.isActiveAndEnabled)) {
            if (bytes[0] == Enter) Send(Leave, ticket);
            return;
        }
        _submitting = false;
        if (bytes[0] == Inspect && (_offer.Attempt == 0 || _offer.Attempt == ticket.Attempt)) {
            ShowOffer(ticket);
            return;
        }
        if (bytes[0] != Enter) {
            if (_statueMenu) _statueMenu.Hide();
            if (_doorMenu) _doorMenu.Hide();
            return;
        }
        _run = ticket;
        _approved = true;
        try {
            if (_statueMenu) _statueMenu.LoadBoss(ticket.Choice);
            else _doorMenu.Begin();
        } finally { _approved = false; }
    }

    private void Setup(On.BossSequenceController.orig_SetupNewSequence orig, BossSequence sequence,
        Bindings bindings, string field, int stage) {
        if (_run.Attempt == 0 || _run.Field != SaveDataMapping.Instance.PlayerDataIndices[field]) {
            orig(sequence, bindings, field, stage);
            return;
        }
        orig(sequence, (Bindings) _run.Choice, field, _run.Stage);
        BossSequenceController.KnightDamaged |= (_run.Flags & Damaged) != 0;
        if (_run.Stage != 0) {
            // Native SetupBossScene only binds on index zero. Do this exactly once
            // on late entry, before the first arena starts, never on normal advances.
            BossSceneController.SetupEvent += self => self.ApplyBindings();
        }
    }

    private static BossSequence CurrentSequence() => Resources.FindObjectsOfTypeAll<BossSequence>()
        .FirstOrDefault(BossSequenceController.CheckIfSequence);

    private void Transition(On.GameManager.orig_BeginSceneTransition orig, GM gm, GM.SceneLoadInfo info) {
        if (_run.Attempt != 0 && BossSequenceController.IsInSequence && _run.Stage > 0 &&
            gm.sceneName is "GG_Boss_Door_Entrance" or "GG_Atrium" or "GG_Atrium_Roof" &&
            CurrentSequence() is { } sequence && info.SceneName == sequence.GetSceneAt(0))
            info.SceneName = sequence.GetSceneAt(_run.Stage);
        orig(gm, info);
    }

    private void WaitForParty(On.TransitionPoint.orig_TryDoTransition orig, TransitionPoint gate, Collider2D body) {
        if (_run.Attempt == 0 || _released || !BossSequenceController.IsInSequence ||
            !BossSceneController.Instance || BossSceneController.Instance.customExitPoint != gate ||
            gate.gameObject.scene.name != "GG_Spa" || gate.isADoor || body.gameObject.layer != 9 ||
            GM.instance.gameState != GlobalEnums.GameState.PLAYING) {
            orig(gate, body);
            return;
        }
        if (_restExit) return;
        _crossGate = orig;
        _restExit = gate;
        _readyKnight = body;
        Send(Ready, _run with { Stage = (byte) (BossSequenceController.BossIndex - 1), Choice = 1 });
        UiManager.InternalChatBox?.AddMessage(UiManager.Label("waitGodhome"));
    }

    private void Ending(On.HutongGames.PlayMaker.Actions.PlayerDataBoolTest.orig_OnEnter orig,
        PlayerDataBoolTest action) {
        if (_run.Attempt != 0 && BossSequenceController.IsInSequence &&
            action.boolName?.Value == "givenGodseekerFlower" && action.Fsm.GameObject.scene.name == "GG_Radiance" &&
            action.State.Name == "Cinematic" && action.Fsm.Name == "Dream Return") {
            var branch = (_run.Flags & Flower) != 0 ? action.isTrue : action.isFalse;
            if (branch != null) action.Fsm.Event(branch);
            action.Finish();
            return;
        }
        orig(action);
    }

    internal void RoomChanged(string scene) {
        Clear();
        if (_run.Attempt == 0) return;
        if (_rejoining && scene == Foyer(Tier(SaveDataMapping.Instance.PlayerDataIndices[_run.Field]))) {
            GM.instance.StartCoroutine(ConfirmReturn(scene));
        } else if (!_rejoining && !scene.StartsWith("GG_", StringComparison.Ordinal) && scene != "")
            _run = default;
        else if (!_rejoining && scene is "GG_Workshop" or "GG_Atrium" or "GG_Atrium_Roof")
            _run = default;
    }

    private System.Collections.IEnumerator ConfirmReturn(string foyer) {
        while (_rejoining && SceneUtil.GetCurrentSceneName() == foyer &&
               (GM.instance.IsInSceneTransition || !HeroController.instance || HeroController.instance.controlReqlinquished ||
                _net.UpdateManager.Room.Generation == 0)) yield return null;
        if (_rejoining && SceneUtil.GetCurrentSceneName() == foyer) Send(Resume, _run);
    }

    private void Reenter(string foyer) {
        _rejoining = false;
        var field = SaveDataMapping.Instance.PlayerDataIndices[_run.Field];
        if (foyer != Foyer(Tier(field))) return;
        if (Tier(field) != 0) {
            var door = Resources.FindObjectsOfTypeAll<BossSequenceDoor>()
                .FirstOrDefault(d => d.gameObject.scene.name == foyer && d.playerDataString == field);
            if (!door || Tier(field) == 5 && PlayerData.instance.royalCharmState != 4) return;
            PlayerData.instance.SetString("bossReturnEntryGate", door.dreamReturnGate.name);
            ChangeStage(door.bossSequence, _run, true);
        } else {
            var statue = Resources.FindObjectsOfTypeAll<BossStatue>().FirstOrDefault(s =>
                s.gameObject.scene.name == foyer && (s.statueStatePD == field || s.dreamStatueStatePD == field));
            if (!statue) return;
            var boss = statue.dreamStatueStatePD == field ? statue.dreamBossScene : statue.bossScene;
            var level = _run.Choice;
            var room = Arena(boss, level);
            StaticVariableList.SetValue("bossSceneToLoad", room);
            BossStatueLoadManager.RecordBossScene(boss);
            PlayerData.instance.SetString("bossReturnEntryGate", statue.dreamReturnGate.name);
            BossSceneController.SetupEvent = self => {
                self.BossLevel = level;
                self.DreamReturnEvent = "DREAM RETURN";
                self.OnBossSceneComplete += self.DoDreamReturn;
            };
            Load(room);
        }
    }

    private System.Collections.IEnumerator LeaveExpired(BossSceneController arena) {
        var gm = GM.instance;
        var login = _login;
        // The transition flag can clear during ENTERING_LEVEL. Wait for the
        // native entry to finish before starting a second dream transition.
        while (arena && (gm.IsInSceneTransition || gm.gameState != GlobalEnums.GameState.PLAYING))
            yield return null;
        if (!arena || login != _login || _run.Attempt != 0 || !HeroController.instance) yield break;
        arena.DreamReturnEvent = "DREAM RETURN";
        arena.DoDreamReturn();
    }

    private void ChangeStage(BossSequence sequence, Ticket ticket, bool reenter = false) {
        var room = sequence.GetSceneAt(ticket.Stage);
        _boss.AdvanceGodhomeReturn(room, (ticket.Flags & NextLife) != 0);
        if (reenter) {
            var field = SaveDataMapping.Instance.PlayerDataIndices[ticket.Field];
            BossSequenceController.SetupNewSequence(sequence, (Bindings) ticket.Choice, field, ticket.Stage);
        } else {
            ContinueSequence(ticket.Stage, (ticket.Flags & Damaged) != 0);
        }
        Load(room);
    }

    private static void ContinueSequence(int stage, bool damaged) {
        // Native FinishBossScene advances the index and reinstalls the setup
        // callback. Starting a fresh sequence here would rebind an already
        // empty charm list and replace the equipment saved at the door.
        Modding.ReflectionHelper.SetField<int>(typeof(BossSequenceController), "bossIndex", stage);
        BossSequenceController.KnightDamaged |= damaged;
        Modding.ReflectionHelper.CallMethod(typeof(BossSequenceController), "SetupBossScene");
    }

    private static void Load(string room) {
        var gm = GM.instance;
        if (gm.sceneName is "GG_Workshop" or "GG_Atrium" or "GG_Atrium_Roof")
            PlayerData.instance.SetString("dreamReturnScene", gm.sceneName);
        HeroController.instance.RelinquishControl();
        gm.BeginSceneTransition(new GM.SceneLoadInfo {
            SceneName = room, EntryGateName = "door_dreamEnter",
            Visualization = GM.SceneLoadVisualizations.GodsAndGlory,
            // PantheonTogether.Enter. The dream door has its own transition
            // and never clears a normal level-exit blackout on direct resume.
            PreventCameraFadeOut = true,
            WaitForSceneTransitionCameraFade = true
        });
    }
}
