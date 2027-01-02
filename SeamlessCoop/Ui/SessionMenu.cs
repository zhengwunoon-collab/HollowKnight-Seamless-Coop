// Adapted from HKMultiplayerMOD (MIT, Yesid Robayo, 70c71082). See THIRD_PARTY.md.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GlobalEnums;
using Hkmp.Game.Client;
using Hkmp.Game.Client.Entity;
using Hkmp.Game.Client.Save;
using Hkmp.Game.Server;
using Hkmp.Networking;
using Hkmp.Networking.Packet.Data;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static Hkmp.Ui.UiManager;

namespace Hkmp.Ui;

internal sealed partial class SessionMenu : GameStyledMenu {
    private static SessionMenu Instance;
    private static PartyActions _actions;
    internal static ServerManager Host;
    internal static ProgressCheck Status;
    internal static BossSpectator Spectator;
    internal static MatchHostLevel CatchUp => _actions?.Match;
    private const int HelpPage = 10;
    private Help _help;
    private MenuButton _helpButton;
    private Text _helpDetails;
    private bool _helpPending;
    private const int GearPage = 8;
    private Text _gear;
    private ClientPlayerData _inspected;
    private static PartnerTools Tools => ObservationClient.Instance.Partners;
    private const int StatusPage = 6, DiagnosticsPage = 7;
    private float _inviteWarning;
    private Text _link, _latency, _progress;
    private bool _checking;
    private MenuButton _statusButton, _readyButton;
    private MenuButton _heroButton;
    private Text _readiness, _memberStatus;
    private const int CombatReplyPage = 9;
    private MenuButton _combatButton, _declineButton;
    private Text _challenge;
    private readonly GameObject[] _replyRows = new GameObject[SessionPopulation.Capacity];
    private readonly Text[] _contestants = new Text[SessionPopulation.Capacity];
    private readonly Text[] _responses = new Text[SessionPopulation.Capacity];
    private uint _replyMatch, _actionMatch;
    private bool _directReply;
    internal static StoryChoice Decisions;
    private uint _decisionId;
    private MenuButton _acceptButton;

    internal static Networking.Transport.SteamSession Steam;
    private MenuButton _invite;
    private const int CodePage = 4, RemovePage = 5;
    private MenuButton _codeButton, _toggleCode, _copyInvitation;
    private Text _code, _copyStatus, _removeQuestion, _endpoint;
    private List<(string Name, string Address)> _adapters;
    private int _adapter, _advertisedPort;
    private string _advertisedHost;
    private ServerPlayerData _removal;

    private const int PartnersPage = 0, AmountPage = 1, ConfirmPage = 2, MatchPage = 3;
    private const int MaxPartnerRows = SessionPopulation.Capacity - 1;
    private static readonly int[] GeoAmounts = { 10, 50, 100, 200, 500, 0 };
    private readonly Text[] _names = new Text[MaxPartnerRows];
    private readonly Text[] _summaries = new Text[MaxPartnerRows];
    private readonly MenuButton[] _travelButtons = new MenuButton[MaxPartnerRows];
    private readonly MenuButton[] _removeButtons = new MenuButton[MaxPartnerRows];
    private readonly MenuButton[] _partnerButtons = new MenuButton[MaxPartnerRows];
    private readonly MenuButton[] _watchButtons = new MenuButton[MaxPartnerRows];
    private readonly GameObject[] _partnerRows = new GameObject[MaxPartnerRows];
    private readonly ClientPlayerData[] _partners = new ClientPlayerData[MaxPartnerRows];
    private Text _ownGeo, _partnersMessage, _recipient, _wallet, _error, _question;
    private MenuButton _matchButton, _matchConfirm, _matchMaps, _matchTram;
    private Text _matchStatus;
    private int _geoIndex, _amount;
    private ClientPlayerData _selected;
    private float _nextRefresh;
    private const string ButtonName = "MultiplayerButton";

    private static PauseMenuButton _pauseButton;
    private static bool _hooked;
    private static readonly List<(RectTransform Rect, Vector2 Position)> OriginalLayout = new();

    private static MenuScreen _pauseRoot;

    // A ready hero and the native pause screen have independent lifetimes.
    // Publish the actions only after the current button and screen are usable.
    internal static bool UpdateInstalled(PartyActions actions) {
        if (actions == null) {
            if (_actions != null && Instance) {
                Instance._replyMatch = 0;
                Instance._selected = null;
                Instance.ClearHostPage();
            }
            _actions = null;
            if (_pauseButton && _pauseButton.gameObject.activeSelf) SetButtonVisible(false);
            return false;
        }

        var ui = UIManager.instance;
        if (!ui || !ui.pauseMenuScreen || !ui.extrasMenuScreen) return false;
        if (_pauseRoot != ui.pauseMenuScreen || !_pauseButton || !Instance) {
            try {
                if (_pauseRoot != ui.pauseMenuScreen || !_pauseButton) {
                    if (_pauseButton) {
                        SetButtonVisible(false);
                        Destroy(_pauseButton.gameObject);
                    }
                    RestoreLayout();
                    Build(ui);
                }
                if (!Instance) {
                    var screen = CreateScreen<SessionMenu>(ui, "MultiplayerSessionScreen", Label("partners"));
                    screen.BuildPartnersPage();
                    MenuLanguage.Bind(screen.gameObject, screen.RefreshTitle);
                    Instance = screen;
                }
            } catch (Exception e) {
                Logging.Logger.Error(e.ToString());
                return false;
            }
        }

        if (!_pauseButton.gameObject.activeSelf) SetButtonVisible(true);
        if (_actions == actions) Instance.TryOpenInvitation();
        _actions = actions;
        return true;
    }

    private static void Build(UIManager ui) {
        if (!_hooked) {
            _hooked = true;
            On.UnityEngine.UI.PauseMenuButton.OnSubmit += (orig, self, eventData) => {
                if (self.name != ButtonName) {
                    orig(self, eventData);
                    return;
                }

                self.ForceDeselect();
                Instance?.OpenFromPause();
            };
        }

        var pause = _pauseRoot = ui.pauseMenuScreen;
        var options = pause.GetComponentsInChildren<PauseMenuButton>(true).First(b => b.name == "OptionsButton");
        var buttonObject = Instantiate(options.gameObject, options.transform.parent);
        buttonObject.name = ButtonName;
        buttonObject.transform.SetSiblingIndex(options.transform.GetSiblingIndex() + 1);
        RemoveLocalization(buttonObject);
        buttonObject.GetComponentInChildren<Text>(true).text = Label("partners");
        _pauseButton = buttonObject.GetComponent<PauseMenuButton>();

        OriginalLayout.Clear();
        foreach (Transform child in options.transform.parent) {
            if (child != buttonObject.transform) {
                OriginalLayout.Add(((RectTransform) child, ((RectTransform) child).anchoredPosition));
            }
        }

        foreach (var fleur in new[] { "TopFleur", "BottomFleur" }) {
            var rect = pause.transform.Find(fleur) as RectTransform;
            if (rect != null) {
                OriginalLayout.Add((rect, rect.anchoredPosition));
            }
        }

        buttonObject.SetActive(false);
        MenuLanguage.Bind(buttonObject);
    }

    private static void RestoreLayout() {
        foreach (var (rect, position) in OriginalLayout) {
            if (rect) rect.anchoredPosition = position;
        }
    }

    private static void SetButtonVisible(bool visible) {
        RestoreLayout();
        _pauseButton.gameObject.SetActive(visible);
        if (visible) {
            foreach (var (rect, position) in OriginalLayout) {
                if (!rect) continue;
                switch (rect.name) {
                    case "ContinueButton":
                    case "OptionsButton":
                    case "TopFleur":
                        rect.anchoredPosition = position + new Vector2(0f, 55f);
                        break;
                    case "ExitButton":
                    case "BottomFleur":
                        rect.anchoredPosition = position - new Vector2(0f, 55f);
                        break;
                }
            }

            var options = OriginalLayout.First(e => e.Rect.name == "OptionsButton");
            ((RectTransform) _pauseButton.transform).anchoredPosition = options.Position - new Vector2(0f, 55f);
        }

        var list = _pauseRoot ? _pauseRoot.GetComponent<MenuButtonList>() : null;
        if (list != null) {
            // Unity can deactivate the button without removing its navigation entry.
            list.ClearSelectables();
            foreach (var item in _pauseRoot.GetComponentsInChildren<PauseMenuButton>(true)) {
                if (item.gameObject.activeSelf) list.AddSelectable(item);
            }
            // RecalculateNavigation also starts the selection coroutine. The
            // hidden pause screen selects on OnEnable, once it can run that coroutine.
            if (list.isActiveAndEnabled) list.RecalculateNavigation();
            else list.SetupActive();
        }
    }

    // Keep user names and localized vitals in separate columns. A long
    // player name must never shrink another field or displace the actions.
    private Text PartnerColumn(GameObject row, int width, int size) {
        var text = AddText(row, string.Empty, size);
        text.alignment = TextAnchor.MiddleLeft;
        text.resizeTextForBestFit = true;
        text.resizeTextMaxSize = size;
        text.resizeTextMinSize = 25;
        text.GetComponent<LayoutElement>().preferredWidth = width;
        return text;
    }

    private static void AddDivider(GameObject page) {
        var line = AddRow(page, "Divider", 18);
        var rule = new GameObject("Rule", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
        rule.transform.SetParent(line.transform, false);
        var image = rule.GetComponent<Image>();
        image.color = new Color(1f, 1f, 1f, .24f);
        image.raycastTarget = false;
        var layout = rule.GetComponent<LayoutElement>();
        layout.preferredHeight = 2;
        layout.preferredWidth = 1920;
    }

    private void BuildPartnersPage() {
        var page = NewPage(PartnersPage);
        // Leave space for the native selection flourishes on both sides of
        // the focused action, including the five-action host layout.
        page.GetComponent<VerticalLayoutGroup>().padding = new RectOffset(-270, -270, 0, 0);
        _ownGeo = AddText(page, string.Empty, 36);
        AddDivider(page);
        for (var i = 0; i < MaxPartnerRows; i++) {
            var row = i;
            _partnerRows[i] = AddRow(page, $"Partner {i + 1}", 84, 15);
            var strip = _partnerRows[i];
            _names[i] = PartnerColumn(strip, 352, 40);
            _summaries[i] = PartnerColumn(strip, 469, 34);
            _partnerButtons[i] = AddButton(strip, Label("giveGeo"), () => SelectPartner(row), 35, 296);
            _watchButtons[i] = AddButton(strip, Label("watch"), () => Watch(row), 35, 253);
            _travelButtons[i] = AddButton(strip, Label("travelGo"), () => Travel(row), 35, 223);
            AddButton(strip, Label("gear"), () => {
                _inspected = _partners[row];
                if (_inspected != null) ShowPage(GearPage);
            }, 35, 252);
            _removeButtons[i] = AddButton(strip, Label("removeShort"), () => ReviewRemoval(row), 35, 249);
        }
        AddDivider(page);
        var controls = AddRow(page, "Session", 84);
        _invite = AddButton(controls, Label("steamInvite"), () => {
            if (Steam?.CanInvite == true) Steam.Invite();
            else _inviteWarning = Time.unscaledTime + 6;
        }, 30, 415);
        _codeButton = AddButton(controls, Label("ipInvite"), ShowCode, 30, 375);
        _statusButton = AddButton(controls, Label("roomPage"), ShowStatus, 30, 415);
        _combatButton = AddButton(controls, string.Empty, CombatAction, 30, 380);
        // A host can have all four actions above at once. Keep matching
        // out of that row and retain the normal partner selection order.
        var footer = AddRow(page, "Progress", 84);
        _matchButton = AddButton(footer, Label("matchPreview"), MatchLevel, 34, 710);
        _partnersMessage = AddText(footer, string.Empty, 32);
        _partnersMessage.GetComponent<LayoutElement>().preferredWidth = 1050;
        _partnersMessage.GetComponent<LayoutElement>().preferredHeight = 84;
        BuildCombatPrompt();

        var amount = NewPage(AmountPage);
        _recipient = AddText(amount, string.Empty, 40);
        _wallet = AddText(amount, string.Empty, 34);
        var labels = GeoAmounts.Select(value => value == 0 ? Label("allGeo") : value.ToString()).ToArray();
        AddOption(amount, Label("amount"), labels, _geoIndex, index => {
            _geoIndex = index;
            _error.text = string.Empty;
        });
        AddButton(amount, Label("review"), Review);
        _error = AddText(amount, string.Empty, 32);

        var confirm = NewPage(ConfirmPage);
        _question = AddText(confirm, string.Empty, 38);
        AddButton(confirm, Label("cancel"), () => ShowPage(PartnersPage));
        AddButton(confirm, Label("send"), Confirm);

        BuildPeerMatchPages();
        var match = NewPage(MatchPage);
        AddText(match, Label("matchLegacy"), 30).GetComponent<LayoutElement>().preferredHeight = 94;
        _matchMaps = AddButton(match, string.Empty, () => SelectExtra(MatchExtras.Maps), 32);
        _matchTram = AddButton(match, string.Empty, () => SelectExtra(MatchExtras.Tram), 32);
        _matchStatus = AddText(match, string.Empty, 28);
        _matchStatus.GetComponent<LayoutElement>().preferredHeight = 148;
        AddText(match, Label("matchScope"), 28).GetComponent<LayoutElement>().preferredHeight = 82;
        AddButton(match, Label("cancel"), CancelMatch);
        _matchConfirm = AddButton(match, Label("matchConfirm"), ConfirmMatch);

        var code = NewPage(CodePage);
        _endpoint = AddText(code, string.Empty, 32);
        _endpoint.supportRichText = false;
        _endpoint.GetComponent<LayoutElement>().preferredHeight = 108;
        _endpoint.resizeTextForBestFit = true;
        _endpoint.resizeTextMinSize = 21;
        _endpoint.resizeTextMaxSize = 32;
        AddText(code, Label("ipChoose"), 28).GetComponent<LayoutElement>().preferredHeight = 76;
        // Keep the common one-adapter path on Copy. Without a destination the
        // existing focus order skips the disabled action and goes to the picker.
        _copyInvitation = AddButton(code, Label("ipCopy"), CopyInvitation);
        var addresses = AddRow(code, "Addresses", 76);
        AddButton(addresses, Label("ipNext"), NextAdapter, 32, 735);
        AddButton(addresses, Label("ipMapped"), PasteMapping, 32, 735);
        _code = AddText(code, string.Empty, 40);
        var codes = AddRow(code, "Code", 76);
        _toggleCode = AddButton(codes, Label("showCode"), ToggleCode, 32, 735);
        AddButton(codes, Label("copyCode"), CopyCode, 32, 735);
        _copyStatus = AddText(code, string.Empty, 30);

        var remove = NewPage(RemovePage);
        _removeQuestion = AddText(remove, string.Empty, 38);
        AddButton(remove, Label("cancel"), OnBack);
        AddButton(remove, Label("removeGuest"), ConfirmRemoval);

        var status = NewPage(StatusPage);
        _readiness = AddText(status, string.Empty, 32);
        _memberStatus = AddText(status, string.Empty, 30);
        _memberStatus.GetComponent<LayoutElement>().preferredHeight = 226;
        var actions = AddRow(status, "Ready and hero", 84);
        _readyButton = AddButton(actions, Label("readyNow"), ToggleReady, 32, 640);
        _heroButton = AddButton(actions, Label("chooseHornet"), SelectHero, 32, 720);
        var tools = AddRow(status, "Room tools", 84);
        AddButton(tools, Label("netAdvanced"), () => ShowPage(DiagnosticsPage), 32, 680);
        AddButton(tools, Label("branchTitle"), OpenCopy, 32, 680);
        BuildCopy();
        var advanced = NewPage(DiagnosticsPage);
        _link = AddText(advanced, string.Empty, 32);
        _latency = AddText(advanced, string.Empty, 32);
        AddButton(advanced, Label("roomDetails"), () => {
            _checking = true;
            Status?.Query();
            RefreshStatus();
        }, 34);
        _progress = AddText(advanced, string.Empty, 32);
        AddButton(advanced, Label("helpFeedback"), () => {
            _help = new Help();
            _help.Prepare(Status?.Client);
            ShowPage(HelpPage);
        }, 34);
        var help = NewPage(HelpPage);
        _helpDetails = AddText(help, string.Empty, 30);
        _helpDetails.GetComponent<LayoutElement>().preferredHeight = 258;
        _helpButton = AddButton(help, Label("reportSave"), () => {
            if (_help?.Saved == true) _help.Prepare(Status?.Client);
            else _help?.Run(Status?.Client);
            DrawHelp();
        }, 34);
        AddButton(help, Label("reportFolder"), () => { _help?.Open(); DrawHelp(); }, 34);

        var gear = NewPage(GearPage);
        _gear = AddText(gear, string.Empty, 42);
        _gear.GetComponent<LayoutElement>().preferredHeight = 510;
        _gear.resizeTextForBestFit = true;
        _gear.resizeTextMinSize = 26;
        _gear.resizeTextMaxSize = 42;
        ShowPage(PartnersPage, instant: true);
    }

    private void BuildCombatPrompt() {
        // Extras and the native Yes/No prompt use the same TopFleur ornament.
        // Keep that frame, clone the prompt's actual buttons and strip their exit triggers.
        var page = NewPage(CombatReplyPage);
        _challenge = AddText(page, string.Empty, 42);
        _challenge.GetComponent<LayoutElement>().preferredHeight = 110;
        for (var i = 0; i < _contestants.Length; i++) {
            var entry = AddRow(page, $"Contestant {i + 1}", 56, 90);
            _replyRows[i] = entry;
            _contestants[i] = PartnerColumn(entry, 670, 36);
            _contestants[i].alignment = TextAnchor.MiddleRight;
            _responses[i] = PartnerColumn(entry, 670, 34);
        }
        AddDivider(page);
        var choices = AddRow(page, "Reply", 108);
        _declineButton = AddReply(false);
        _acceptButton = AddReply(true);

        MenuButton AddReply(bool accept) {
            var prompt = UIManager.instance.returnMainMenuPrompt;
            var source = prompt.controls.transform.Find(accept ? "YesButton" : "NoButton");
            var button = Instantiate(source.gameObject, choices.transform, false).GetComponent<MenuButton>();
            MakeCustom(button, Label(accept ? "combatJoin" : "combatDecline"), () => {
                if (_decisionId != 0) Decide(accept);
                else Reply(accept);
            });
            button.cancelAction = CancelAction.CustomCancelAction;
            button.customCancelAction = _ => OnBack();
            var layout = button.gameObject.AddComponent<LayoutElement>();
            layout.preferredWidth = 490;
            layout.preferredHeight = 84;
            return button;
        }
    }

    private void Decide(bool accept) {
        if (Busy || Decisions?.Pending?.Id != _decisionId) return;
        Decisions.Reply(accept);
        RefreshDecision();
    }

    private void RefreshDecision() {
        if (Decisions?.Pending is not { } ballot || ballot.Id != _decisionId) return;
        _challenge.resizeTextForBestFit = true;
        _challenge.resizeTextMinSize = 25;
        _challenge.resizeTextMaxSize = 38;
        _challenge.text = Label(ballot.Branch switch {
            StoryBallot.Choice.Ritual => "choiceRitual",
            StoryBallot.Choice.Banish => "choiceBanish",
            _ => "choiceFlower"
        }, Decisions.Name(ballot.Initiator));
        var index = 0;
        foreach (var vote in ballot.Votes) {
            _contestants[index].text = Decisions.Name(vote.Key);
            _responses[index].text = Label(vote.Value ? "choiceApproved" : "combatWaiting");
            index++;
        }
        for (var i = 0; i < _replyRows.Length; i++) _replyRows[i].SetActive(i < index);
        SetButtonText(_declineButton, Label("cancel"));
        SetButtonText(_acceptButton, Label(Decisions.Answered ? "combatWaiting" : "choiceConfirm"));
        if (Decisions.Answered && _acceptButton.interactable) _declineButton.Select();
        _acceptButton.interactable = !Decisions.Answered;
    }

    private void TryOpenInvitation() {
        var combat = KnightCombat.Instance;
        var decision = Decisions?.Pending;
        if (decision == null && (!combat.CanReply || combat.MatchId == _replyMatch) || Busy || gameObject.activeInHierarchy ||
            InternalChatBox?.HoldsMovement == true) return;
        var gm = global::GameManager.instance;
        var ui = UIManager.instance;
        if (!gm || !ui || gm.isPaused || gm.gameState != GameState.PLAYING || gm.TimeSlowed ||
            ui.uiState != UIState.PLAYING || ui.IsAnimatingMenus || ui.IsFadingMenu ||
            !gm.inputHandler.pauseAllowed || !gm.inputHandler.acceptingInput ||
            PlayerData.instance.GetBool(nameof(PlayerData.disablePause))) return;
        var input = gm.inputHandler.inputActions;
        var hero = HeroController.UnsafeInstance;
        if (Tools.HideWorldNames || input.pause.IsPressed || input.quickMap.IsPressed || input.openInventory.IsPressed ||
            !KnightContacts.CanChallenge() || !KnightContacts.CanMove(hero, false) ||
            hero.cState.attacking || hero.cState.nailCharging || hero.cState.onConveyor || hero.cState.onConveyorV) return;

        if (decision != null && !Decisions.CanOpen()) return;
        _decisionId = decision?.Id ?? 0;
        _replyMatch = decision == null ? combat.MatchId : 0;
        ShowPage(CombatReplyPage, instant: true);
        Screen.defaultHighlight = _declineButton;
        Busy = _directReply = true;
        // Publish the screen before the fade so PauseManager can dismiss it
        // even if the hero dies or crosses an exit during that animation.
        ui.currentDynamicMenu = Screen;
        SetMenuState?.Invoke(ui, new object[] { MainMenuState.DYNAMIC_MENU });
        ui.UIPauseToDynamicMenu(Screen);
        gm.StartCoroutine(gm.PauseGameToggle());
    }

    private void OnDisable() {
        if (!_directReply) return;
        Busy = _directReply = false;
        if (_decisionId == 0) return;
        if (_decisionId == Decisions?.Pending?.Id) Decisions.Reply(false);
        _decisionId = 0;
        _acceptButton.interactable = true;
        _challenge.resizeTextForBestFit = false;
        SetButtonText(_declineButton, Label("combatDecline"));
        SetButtonText(_acceptButton, Label("combatJoin"));
    }

    private void RefreshCombat() {
        var combat = KnightCombat.Instance;
        _actionMatch = combat.MatchId;
        _combatButton.gameObject.SetActive(combat.Supported &&
            (combat.CanInvite || combat.CanReply || combat.CanLeave));
        SetButtonText(_combatButton, Label(combat.CanReply ? "combatReply" : combat.CanLeave
            ? combat.Playing ? "combatConcede" : "combatWithdraw" : "combatInvite"));
        if (!combat.CanReply || _replyMatch != combat.MatchId) return;
        _challenge.text = Label("combatQuestion", combat.Inviter, combat.SecondsLeft);
        var index = 0;
        foreach (var member in combat.Roster.Take(_contestants.Length)) {
            _contestants[index].text = member.Name;
            _responses[index].text = CombatHud.Response(member.State);
            index++;
        }
        // The question already names the other Knight in a duel.
        for (var i = 0; i < _replyRows.Length; i++) _replyRows[i].SetActive(index > 2 && i < index);
    }

    // Adapted from HKMultiplayerMOD SessionMenu.Duel / Resume (MIT, a0dfef8).
    // A room invitation has one action, irrespective of how many teammates are present.
    private void CombatAction() {
        var combat = KnightCombat.Instance;
        if (Busy || !combat.Supported || _actionMatch != combat.MatchId) return;
        if (combat.CanReply) {
            _replyMatch = combat.MatchId;
            ShowPage(CombatReplyPage);
            return;
        }
        if (combat.CanLeave) combat.Leave();
        else if (combat.CanInvite) combat.Invite();
        else return;
        ResumePlay();
    }

    private void Reply(bool accept) {
        var combat = KnightCombat.Instance;
        if (Busy || !combat.CanReply || _replyMatch != combat.MatchId) return;
        combat.Reply(accept);
        ResumePlay();
    }

    private static void ResumePlay() {
        var gm = global::GameManager.instance;
        if (gm && gm.isPaused && !gm.IsInSceneTransition) gm.StartCoroutine(gm.PauseGameToggle());
    }

    private bool _switching;

    private void SelectHero() {
        if (_switching || Busy || CurrentPage != StatusPage) return;
        if (PlayableHero.Current is not { CanSwitch: true } actor) {
            _readiness.text = Label("hornetMissing");
            _nextRefresh = Time.unscaledTime + 5;
            return;
        }
        var gm = global::GameManager.instance;
        var reason = actor.SwitchCheck(true);
        if (reason is not (MoveBlock.None or MoveBlock.Action)) {
            _readiness.text = KnightCombat.Instance.Explain(reason, true, false);
            _nextRefresh = Time.unscaledTime + 5;
            return;
        }
        gm.StartCoroutine(SwitchAfterPause(gm, actor, KnightCombat.Instance.CurrentVisit));
    }

    private IEnumerator SwitchAfterPause(global::GameManager gm, PlayableHero actor, uint visit) {
        var before = actor.IsHornet;
        _switching = true;
        try {
            yield return gm.PauseGameToggle();
            // PressSwitchBind rechecks the live actor after the pause fade.
            if (PlayableHero.Current == actor && actor.IsHornet == before && KnightCombat.Instance.CurrentVisit == visit)
                actor.Switch();
        } finally { _switching = false; }
    }

    private void ShowStatus() {
        if (Busy || Status?.Supported != true) return;
        Status.Query();
        ShowPage(StatusPage);
    }

    private void ToggleReady() {
        if (Busy || Status?.View is not { } view) return;
        Status.Query(view.Ready[view.Self] ? (byte) 2 : (byte) 1);
    }

    private void RefreshStatus() {
        _statusButton.gameObject.SetActive(Status?.Supported == true);
        if (Status?.Supported != true) return;
        if (CurrentPage == DiagnosticsPage) {
            _progress.text = _checking ? Status.Summary() : string.Empty;
            var timing = Steam?.Client == null ? null : Steam.Timing;
            _link.text = timing?.Link is { } link
                ? Label("linkStats", Label(link.Route == "relay" ? "netRelay" : link.Route == "direct" ? "netDirect" : "netLocal"),
                    link.Ping, link.QueueMs)
                : Label(Steam?.Client == null ? "directNet" : "noRouteSample");
            _latency.text = timing?.LastWindow is { } sample
                ? Label("frameStats", sample.Ack, sample.Slow) : string.Empty;
        }
        var view = Status.View;
        if (CurrentPage == StatusPage)
            SetButtonText(_heroButton, Label(PlayableHero.Current?.IsHornet == true ? "chooseKnight" : "chooseHornet"));
        _readyButton.gameObject.SetActive(view != null);
        _memberStatus.text = string.Empty;
        _readiness.text = Label("roomPending");
        if (view == null) return;
        _readiness.text = Label("roster", view.Ready.Values.Count(ready => ready), view.Ready.Count);
        _memberStatus.text = string.Join("\n", _actions.Members.OrderBy(m => m.Id).Take(5)
            .Select(m => Label("roomLine", m.Username, view.Ready.TryGetValue(m.Id, out var ready)
                ? Label(ready ? "isReady" : "notReady") : Label("roomPending"))));
        SetButtonText(_readyButton, Label(view.Ready[view.Self] ? "readyCancel" : "readyNow"));
    }

    private void RefreshPartners() {
        if (_actions == null) return;
        RefreshStatus();
        RefreshCombat();
        var pd = PlayerData.instance;
        _wallet.text = pd != null ? Label("wallet", pd.geo) : string.Empty;
        var members = _actions.Login == 0 ? Array.Empty<ClientPlayerData>() :
            _actions.Members.OrderBy(member => member.Id).ToArray();
        if (CurrentPage == GearPage) _gear.text = members.Contains(_inspected) ?
            Tools.Summary(_inspected, true) : Label("peerLeft");
        var row = 0;
        foreach (var member in members.Take(MaxPartnerRows)) {
            _partners[row] = member;
            _partnerRows[row].SetActive(true);
            _names[row].text = member.Username;
            _summaries[row].text = Tools.Summary(member, false);
            _names[row].color = Color.Lerp(ObservationClient.Instance.Cloaks.Identity(member.Id), Color.white, .4f);
            _removeButtons[row].gameObject.SetActive(Host != null);
            _watchButtons[row].gameObject.SetActive(CanWatch());
            _travelButtons[row].gameObject.SetActive(KnightCombat.Instance.TravelEnabled == true);
            SetButtonText(_watchButtons[row], Label(Spectator?.Watching == member ? "watchExit" : "watch"));
            row++;
        }
        for (var i = row; i < MaxPartnerRows; i++) {
            _partners[i] = null;
            _partnerRows[i].SetActive(false);
        }
        var hosting = Host != null;
        _ownGeo.text = Label("partyLine", Label(hosting ? "partyHost" : "partyGuest"),
            Label(Steam?.Client != null ? "steam" : "directNet"), Status?.Population ?? members.Length + 1, _wallet.text);
        _codeButton.gameObject.SetActive(hosting && Host.GameCode != null);
        _invite.gameObject.SetActive(hosting && Steam?.Hosting == true);
        var match = _actions.Match;
        _matchButton.gameObject.SetActive(match is { Allowed: true } && (match.SupportsPeers || !match.Host));
        if (match != null) {
            SetButtonText(_matchButton, Label(match.SupportsPeers ? "matchPreview" : "matchHostOnly"));
            _matchButton.interactable = !match.Committing;
            if (CurrentPage is SourcesPage or SelectionPage or GainsPage) RefreshPeerMatch(match);
        }
        if (CurrentPage == MatchPage && match != null) {
            _matchMaps.gameObject.SetActive(match.SupportsExtras);
            _matchTram.gameObject.SetActive(match.SupportsExtras);
            if (match.SupportsExtras) {
                string State(MatchExtras flag) => Label((match.Extras & flag) != 0 ? "settingOn" : "settingOff");
                SetButtonText(_matchMaps, Label("matchMaps", State(MatchExtras.Maps)));
                SetButtonText(_matchTram, Label("matchTram", State(MatchExtras.Tram)));
            }
            _matchStatus.text = match.Status;
            _matchConfirm.gameObject.SetActive(match.WaitingConfirm);
        }
        _partnersMessage.text = _actions.Login == 0 ? string.Empty : row == 0 ? Label("noneOnline") : _actions.Message;
        if (Time.unscaledTime < _inviteWarning) _partnersMessage.text = Label("steamOverlay");
        if (!Busy && CurrentPage == PartnersPage && gameObject.activeInHierarchy &&
            EventSystem.current.currentSelectedGameObject?.activeInHierarchy != true) SelectFirst();
    }

    // SessionMenu.MatchLevel / RefreshPartners (HKMultiplayerMOD 999e9563, MIT).
    // Adapted from HKMultiplayerMOD 999e9563 MultiplayerMenu / SessionMenu (MIT).
    private void ShowCode() {
        if (Busy || Host == null) return;
        if (Host.GameCode == null) return;
        ClearHostPage();
        _adapters = DirectInvitation.Adapters();
        _adapter = -1;
        _advertisedHost = null;
        if (_adapters.Count == 1) NextAdapter();
        else DrawAddress();
        ShowPage(CodePage);
    }

    private void DrawAddress() {
        var source = _adapter >= 0 ? $"{_adapter + 1}/{_adapters.Count}  {_adapters[_adapter].Name}" :
            _advertisedHost == null ? Label("ipNext") : Label("ipExternal");
        var endpoint = _advertisedHost == null ? "—" : $"{_advertisedHost}:{_advertisedPort}";
        _copyInvitation.interactable = _advertisedHost != null;
        _endpoint.text = Label("ipListen") + $"  {Host.ListeningPort}    ·    {source}\n{endpoint}";
        _copyStatus.text = "";
    }

    private void NextAdapter() {
        if (Busy || Host?.GameCode == null) return;
        if (_adapters.Count == 0) {
            _copyStatus.text = Label("ipNeedsAddress");
            return;
        }
        _adapter = (_adapter + 1) % _adapters.Count;
        _advertisedHost = _adapters[_adapter].Address;
        _advertisedPort = Host.ListeningPort;
        DrawAddress();
    }

    private void PasteMapping() {
        if (Busy || Host?.GameCode == null) return;
        string text;
        try { text = GUIUtility.systemCopyBuffer; }
        catch (UnityException) { text = null; }
        _adapter = -1;
        if (!DirectInvitation.Mapping(text, out _advertisedHost, out _advertisedPort)) {
            DrawAddress();
            _copyStatus.text = Label("ipNeedsAddress");
            return;
        }
        DrawAddress();
    }

    private void CopyInvitation() {
        if (Busy || Host?.GameCode is not { } code) return;
        if (_advertisedHost == null) {
            _copyStatus.text = Label("ipNeedsAddress");
            return;
        }
        CopyPrivate(DirectInvitation.Format(_advertisedHost, _advertisedPort, code), "ipCopied");
    }

    private void CopyPrivate(string text, string success) {
        try {
            GUIUtility.systemCopyBuffer = text;
            if (GUIUtility.systemCopyBuffer == text) {
                _copyStatus.text = Label(success);
                return;
            }
        } catch (UnityException) { }
        _copyStatus.text = Label("ipClipboard");
    }

    private void ToggleCode() {
        if (Busy || Host?.GameCode is not { } code) return;
        var show = _code.text.Length == 0;
        _code.text = show ? code : string.Empty;
        SetButtonText(_toggleCode, Label(show ? "hideCode" : "showCode"));
    }

    private void CopyCode() {
        if (Busy || Host?.GameCode is not { } code) return;
        CopyPrivate(code, "copiedCode");
    }

    private void ClearHostPage() {
        _removal = null;
        _advertisedHost = null;
        _adapters = null;
        _endpoint.text = _code.text = _copyStatus.text = string.Empty;
        SetButtonText(_toggleCode, Label("showCode"));
    }

    private void ReviewRemoval(int row) {
        if (Busy || Host == null || _partners[row] == null || _actions == null) return;
        _selected = _partners[row];
        _removal = Host.RemovalTarget(_selected.Id, _selected.Username);
        if (_removal == null || !_actions.Members.Contains(_selected)) {
            _partnersMessage.text = Label("offline");
            return;
        }
        _removeQuestion.text = Label("confirmRemove", _selected.Username);
        ShowPage(RemovePage);
    }

    private void ConfirmRemoval() {
        if (Busy || _removal == null || Host == null || _actions == null) return;
        if (_actions.Members.Contains(_selected)) Host.RemoveGuest(_removal);
        ClearHostPage();
        ShowPage(PartnersPage);
    }

    private void MatchLevel() {
        if (Busy || _actions?.Match is not { } match) return;
        if (!match.Allowed || match.Committing) return;
        if (match.SupportsPeers) {
            ChooseSource();
            return;
        }
        if (match.Host) return;
        match.Request();
        ShowPage(MatchPage);
    }

    private void SelectExtra(MatchExtras extra) {
        if (Busy || _actions?.Match is not { SupportsExtras: true } match) return;
        match.Request(match.Extras ^ extra);
        RefreshPartners();
    }

    private void ConfirmMatch() {
        if (!Busy) _actions?.Match?.Confirm();
        RefreshPartners();
        SelectFirst();
    }

    private void CancelMatch() {
        _actions?.Match?.Cancel();
        ShowPage(PartnersPage);
    }

    private bool CanWatch() {
        var combat = KnightCombat.Instance;
        return Spectator != null && !combat.Playing && !combat.Eliminated && combat.Countdown <= 0;
    }

    private void Travel(int row) {
        if (Busy || _actions == null || _partners[row] == null) return;
        var reason = KnightCombat.Instance.RequestTravel(_partners[row]);
        if (reason != MoveBlock.None) {
            _partnersMessage.text = KnightCombat.Instance.Explain(reason, false, false);
            _nextRefresh = Time.unscaledTime + 3;
        }
    }

    private void Watch(int row) {
        if (Busy || _actions == null || !CanWatch() || _partners[row] == null) return;
        if (!Spectator.Watch(_partners[row])) {
            _partnersMessage.text = Label("watchUnavailable");
            _nextRefresh = Time.unscaledTime + 2;
        }
    }

    private void SelectPartner(int row) {
        if (Busy || _actions == null || _partners[row] == null) return;
        _selected = _partners[row];
        if (_actions.Login == 0) return;
        _recipient.text = Label("giveTo", _selected.Username);
        _error.text = string.Empty;
        ShowPage(AmountPage);
    }

    private void Review() {
        if (Busy || _actions == null) return;
        _amount = GeoAmounts[_geoIndex];
        if (_amount == 0) _amount = PlayerData.instance.geo;
        var error = _actions.Validate(_selected, _amount);
        if (error != null) { _error.text = error; return; }
        _question.text = Label("question", _amount, _selected.Username);
        ShowPage(ConfirmPage);
    }

    private void Confirm() {
        if (Busy || _actions == null) return;
        var error = _actions.TryGiftGeo(_selected, _amount);
        _error.text = error ?? string.Empty;
        ShowPage(error == null ? PartnersPage : AmountPage);
    }

    private void OpenFromPause() {
        _actions?.Match?.Cancel();
        if (Busy || _actions == null) return;
        var combat = KnightCombat.Instance;
        _replyMatch = combat.MatchId;
        ShowPage(combat.CanReply ? CombatReplyPage : PartnersPage, instant: true);
        // The screen is still hidden. After forced unpause the native list would
        // otherwise restore Back before the partner rows become active in hierarchy.
        Screen.defaultHighlight = combat.CanReply ? _declineButton : _partnerRows[0].activeSelf ? _partnerButtons[0] :
            _invite.gameObject.activeSelf ? _invite : BackButton;
        UIManager.instance.StartCoroutine(OpenRoutine());
    }

    private IEnumerator OpenRoutine() {
        Busy = true;
        var ui = UIManager.instance;
        yield return ui.StartCoroutine(ui.HideMenu(ui.pauseMenuScreen));
        ui.currentDynamicMenu = Screen;
        SetMenuState?.Invoke(ui, new object[] { MainMenuState.DYNAMIC_MENU });
        yield return ui.StartCoroutine(ui.ShowMenu(Screen));
        Busy = false;
        if (_invite.gameObject.activeInHierarchy && !_partnerRows[0].activeSelf) _invite.Select();
        else SelectFirst();
    }

    protected override void OnBack() {
        if (Busy) return;
        if (_decisionId != 0) Decide(false);
        else if (_directReply) ResumePlay();
        else if (CurrentPage == CombatReplyPage) ShowPage(PartnersPage);
        else if (CurrentPage == HelpPage) ShowPage(DiagnosticsPage);
        else if (CurrentPage == CopyPage) CloseCopy();
        else if (CurrentPage == DiagnosticsPage) ShowPage(StatusPage);
        else if (CurrentPage is GearPage or CodePage or RemovePage or StatusPage) {
            ClearHostPage();
            ShowPage(PartnersPage);
        } else if (CurrentPage is MatchPage or SourcesPage) CancelMatch();
        else if (CurrentPage == SelectionPage) ChooseSource();
        else if (CurrentPage == GainsPage) EditSelection();
        else if (CurrentPage != PartnersPage) ShowPage(CurrentPage - 1);
        else UIManager.instance.StartCoroutine(BackToPauseRoutine());
    }

    private IEnumerator BackToPauseRoutine() {
        Busy = true;
        var ui = UIManager.instance;
        yield return ui.StartCoroutine(ui.HideMenu(Screen));
        ui.UIGoToPauseMenu();
        Busy = false;
    }

    private void DrawHelp() {
        if (_help == null) return;
        _helpPending = _help.Pending;
        _helpDetails.text = string.Join("\n", _help.Details());
        SetButtonText(_helpButton, _help.Saved ? Label("reportPreview") : _helpPending ? Label("reportBusy") : _help.Action);
    }

    protected override void OnPageShowing(int page) {
        if (page == HelpPage) DrawHelp();
        else _help = null;
        _checking = false;
        RefreshTitle();
        if (_decisionId != 0) RefreshDecision();
        else RefreshPartners();
    }

    private void RefreshTitle() {
        Screen.title.GetComponent<Text>().text = Label(CurrentPage switch {
            CombatReplyPage => _decisionId != 0 ? "choiceTitle" : "combatInvitation",
            StatusPage => "roomPage",
            CopyPage => "branchTitle",
            DiagnosticsPage => "netAdvanced",
            HelpPage => "helpFeedback",
            AmountPage or ConfirmPage => "giveGeo",
            RemovePage => "removeGuest",
            CodePage => "ipInvite",
            GearPage => "gear",
            MatchPage => "matchHostOnly",
            SourcesPage => "matchPick",
            SelectionPage => "matchPreview",
            GainsPage => _submitted ? "matchPreview" : "matchReview",
            _ => "partners"
        });
    }

    private void Update() {
        if (CurrentPage == GainsPage) ArmConfirmation();
        if (_directReply) {
            var ui = UIManager.instance;
            var gm = global::GameManager.instance;
            if (!ui || !gm || !gm.isPaused || ui.currentDynamicMenu != Screen ||
                ui.IsAnimatingMenus || ui.IsFadingMenu || !gm.inputHandler.pauseAllowed) return;
            var combat = KnightCombat.Instance;
            if (_actions == null || (_decisionId != 0 ? Decisions?.Pending?.Id != _decisionId :
                !combat.CanReply || _replyMatch != combat.MatchId)) {
                ResumePlay();
                return;
            }
            if (Busy) {
                // Gameplay and UI share keys/buttons. Require a neutral frame
                // after the native fade, then restore the safe default.
                var input = gm.inputHandler.inputActions;
                if (!input.menuSubmit.IsPressed && !input.menuCancel.IsPressed && !input.jump.IsPressed &&
                    !input.attack.IsPressed && !input.left.IsPressed && !input.right.IsPressed &&
                    !input.up.IsPressed && !input.down.IsPressed && !Input.GetMouseButton(0)) {
                    // The page was hidden at creation. Rebuild its native
                    // navigation from the final, laid out button positions.
                    ShowPage(CombatReplyPage, instant: true);
                    Busy = false;
                    return;
                }
            }
        }
        if (CurrentPage == HelpPage && _helpPending && _help?.Pending == false) DrawHelp();
        if (Time.unscaledTime >= _nextRefresh) {
            _nextRefresh = Time.unscaledTime + 0.25f;
            if (CurrentPage == CopyPage) CheckCopy();
            if (_decisionId != 0) {
                RefreshDecision();
                return;
            }
            if (!Busy && CurrentPage == CombatReplyPage &&
                (!KnightCombat.Instance.CanReply || _replyMatch != KnightCombat.Instance.MatchId)) {
                ShowPage(PartnersPage);
                return;
            }
            RefreshPartners();
        }
    }
}
