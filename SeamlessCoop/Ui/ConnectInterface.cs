using System;
using System.Collections;
using System.Collections.Generic;
using Hkmp.Game.Server;
using Hkmp.Game.Settings;
using Hkmp.Networking;
using Hkmp.Networking.Client;
using Hkmp.Ui.Component;
using Hkmp.Ui.Resources;
using Hkmp.Util;
using UnityEngine;
using UnityEngine.UI;

namespace Hkmp.Ui;

/// <summary>
/// Class for creating and managing the connect interface.
/// </summary>
internal class ConnectInterface {
    private const float FeedbackTextHideTime = 10f;
    private static readonly Color ErrorColor = new Color32(255, 237, 195, 255);

    /// <summary>
    /// The mod settings.
    /// </summary>
    private readonly ModSettings _modSettings;

    /// <summary>
    /// The component group of the connect UI.
    /// </summary>
    private readonly ComponentGroup _connectGroup;

    /// <summary>
    /// The username input component.
    /// </summary>
    private InputComponent _usernameInput;

    /// <summary>
    /// The address input component.
    /// </summary>
    private IpInputComponent _addressInput;

    /// <summary>
    /// The port input component.
    /// </summary>
    private PortInputComponent _portInput;
    private InputComponent _codeInput;

    // Chat disappears during the return to title. Keep the reason for the next menu visit.
    private string _pendingAddress, _notice;
    private int _pendingPort;
    internal event Action RecentPressed;

    internal void SelectRecent(ModSettings.RecentGame entry) {
        _addressInput.SetInput(entry.Address);
        _portInput.SetInput(entry.Port > 0 ? entry.Port.ToString() : "");
        _codeInput.SetInput(string.Empty);
    }

    internal void Notice(string key) => _notice = key;
    internal bool Removed { private get; set; }

    internal void ShowPendingRemoval() {
        if (_notice != null) {
            SetFeedbackText(ErrorColor, UiManager.Label(_notice));
            _notice = null;
        }
        if (!Removed) return;
        Removed = false;
        SetFeedbackText(ErrorColor, UiManager.Label("removed"));
    }

    /// <summary>
    /// The feedback text component.
    /// </summary>
    private ITextComponent _feedbackText;

    /// <summary>
    /// The coroutine that hides the feedback text after a delay.
    /// </summary>
    private Coroutine _feedbackHideCoroutine;

    /// <summary>
    /// Event that is executed when the connect button is pressed.
    /// </summary>
    public event Action<string, int, string> ConnectButtonPressed;

    /// <summary>
    /// Event that is executed when the start hosting button is pressed.
    /// </summary>
    public event Action<string, int> StartHostButtonPressed;
    internal event Action<string, int, bool> SteamButtonPressed;
    private ComponentGroup _direct;
    internal Action Back;
    internal bool Connecting { get; private set; }
    private TextComponent _douyin, _xiaohongshu;

    internal void RefreshLanguage() {
        _addressInput.RefreshMask();
        _douyin.SetText(UiManager.Label("creatorDouyin", "zwnoon"));
        _xiaohongshu.SetText(UiManager.Label("creatorXiaohongshu", "4162386406"));
    }

    // One nickname is shared by the Steam and IP screens. Wire it only to
    // the active screen so an invisible field never captures navigation.
    internal void ShowDirect(bool direct) {
        _direct.SetActive(direct);
        _feedbackText.SetActive(false);
        var controls = direct ? _ipControls : _steamControls;
        for (var i = 0; i < controls.Count; i++) {
            controls[i].navigation = new Navigation {
                mode = Navigation.Mode.Explicit,
                selectOnUp = controls[(i + controls.Count - 1) % controls.Count],
                selectOnDown = controls[(i + 1) % controls.Count]
            };
        }
    }

    private readonly List<Selectable> _ipControls = new(), _steamControls = new();
    internal List<Selectable> Controls(bool direct) {
        var list = direct ? _ipControls : _steamControls;
        list.Clear();
        list.Add(_usernameInput.Field);
        if (direct) {
            list.Add(_addressInput.Field);
            list.Add(_portInput.Field);
            list.Add(_codeInput.Field);
        }
        return list;
    }

    internal void Recent() => RecentPressed?.Invoke();

    internal void SuggestName(string name) {
        if (string.IsNullOrWhiteSpace(name) || !string.IsNullOrEmpty(_usernameInput.GetInput())) return;
        var nickname = new System.Text.StringBuilder();
        foreach (var ch in name) {
            if (char.IsLetterOrDigit(ch)) nickname.Append(ch);
            if (nickname.Length == ServerManager.UsernameMaxLength) break;
        }
        _usernameInput.SetInput(nickname.ToString());
    }

    internal void SteamAction(bool join, bool invited) {
        if (join && !invited) {
            SetFeedbackText(Color.white, UiManager.Label("steamJoinHelp"));
            return;
        }
        if (!ValidateUsername(out var nickname)) return;
        _codeInput.SetInput(string.Empty);
        _modSettings.Username = nickname;
        SteamButtonPressed?.Invoke(nickname, 0, join);
    }

    internal void SteamError(string key) {
        if (key == "steamUnavailable") Logging.Logger.Info("[Support] steam-unavailable");
        if (key is "steamFailed" or "steamHostFailed") Logging.Logger.Info("[Support] steam-failed");
        SetFeedbackText(ErrorColor, key == "steamFullSync"
            ? UiManager.Label(key, UiManager.Label("fullSync"), UiManager.Label("productTitle"), UiManager.Label("serverTitle"))
            : UiManager.Label(key));
    }

    public ConnectInterface(
        ModSettings modSettings,
        ComponentGroup connectGroup
    ) {
        _modSettings = modSettings;

        _connectGroup = connectGroup;

        CreateConnectUi();
    }

    /// <summary>
    /// Callback method for when the client disconnects.
    /// </summary>
    public void OnClientDisconnect() {
        _pendingAddress = null;
        Connecting = false;
    }

    /// <summary>
    /// Callback method for when the client successfully connects.
    /// </summary>
    public void OnSuccessfulConnect() {
        if (_pendingAddress != null) _modSettings.RememberRecentGame(_pendingAddress, _pendingPort);
        _pendingAddress = null;
        // Let the user know that the connection was successful
        SetFeedbackText(Color.green, UiManager.Label("connected"));

        // Reset the connection button with the disconnect text
        Connecting = false;
    }

    /// <summary>
    /// Callback method for when the client fails to connect.
    /// </summary>
    /// <param name="result">The result of the failed connection.</param>
    public void OnFailedConnect(ConnectionFailedResult result) {
        // Let the user know that the connection failed based on the result
        _pendingAddress = null;
        switch (result.Reason) {
            case ConnectionFailedReason.InvalidAddons:
                Logging.Logger.Info("[Support] incompatible");
                SetFeedbackText(ErrorColor, UiManager.Label("invalidAddons"));
                break;
            case ConnectionFailedReason.SocketException:
            case ConnectionFailedReason.IOException:
                SetFeedbackText(ErrorColor, UiManager.Label("networkError"));
                break;
            case ConnectionFailedReason.TimedOut:
                Logging.Logger.Info("[Support] timed-out");
                SetFeedbackText(ErrorColor, UiManager.Label("loginTimeout"));
                break;
            case ConnectionFailedReason.Other:
                var message = ((ConnectionFailedMessageResult) result).Message;
                var label = Hkmp.Networking.Packet.Data.AdmissionProfile.CompatibilityLabel(message, UpdateClient.Enabled);
                Logging.Logger.Info(label != null ? "[Support] incompatible" : "[Support] rejected");
                var reason = label == null ? SystemText.Display(message, UiManager.Locale) : UiManager.Label(label);
                SetFeedbackText(ErrorColor, UiManager.Label("loginError", reason));
                break;
            default:
                SetFeedbackText(ErrorColor, UiManager.Label("unknownError"));
                break;
        }

        // Enable the connect button again
        Connecting = false;
    }

    /// <summary>
    /// Create the connection UI.
    /// </summary>
    private void CreateConnectUi() {
        // Label and field proportions adapted from HKMultiplayerMOD
        // GameStyledMenu.AddInput (a0dfef8, MIT, Yesid Robayo).
        _direct = new ComponentGroup(false, _connectGroup);
        Vector2 Row(ComponentGroup group, string key, int index) {
            var y = 742f - 72f * index;
            new TextComponent(group, new Vector2(606f, y), new Vector2(436f, 58f),
                UiManager.Label(key), 30, alignment: TextAnchor.MiddleRight);
            return new Vector2(1132f, y);
        }
        _usernameInput = new InputComponent(_connectGroup, Row(_connectGroup, "username", 0),
            _modSettings.Username, "", characterLimit: ServerManager.UsernameMaxLength,
            onValidateInput: (_, _, ch) => char.IsLetterOrDigit(ch) ? ch : '\0');
        _addressInput = new IpInputComponent(_direct, Row(_direct, "ipInput", 1),
            _modSettings.ConnectAddress, "");
        _portInput = new PortInputComponent(_direct, Row(_direct, "portInput", 2),
            _modSettings.ConnectPort == -1 ? "" : _modSettings.ConnectPort.ToString(), "");
        _codeInput = new InputComponent(_direct, Row(_direct, "gameCode", 3), "", "", 24);
        _codeInput.MaskInput();

        // The native menu handles the action buttons and their sound/cursors.
        // Keep the text fields on the same explicit navigation chain.
        foreach (var field in new InputComponent[] { _usernameInput, _addressInput, _portInput, _codeInput }) {
            field.StyleMenuField();
            field.Cancel = () => Back?.Invoke();
        }

        _feedbackText = new TextComponent(_connectGroup, new Vector2(960f, 222f),
            new Vector2(1460f, 82f), "", 32, alignment: TextAnchor.MiddleCenter);
        _feedbackText.SetActive(false);

        TextComponent Contact(Sprite icon, float y) {
            if (icon != null)
                _ = new ImageComponent(_connectGroup, new Vector2(52f, y), new Vector2(32f, 32f),
                    icon, raycastTarget: false);
            var line = new TextComponent(_connectGroup, new Vector2(78f, y), new Vector2(650f, 36f),
                new Vector2(0f, .5f), "", 22, alignment: TextAnchor.MiddleLeft);
            line.IgnorePointer();
            line.SetColor(new Color(.91f, .94f, 1f, .94f));
            return line;
        }

        _douyin = Contact(TextureManager.Douyin, 140f);
        _xiaohongshu = Contact(TextureManager.Xiaohongshu, 100f);
        var credit = new TextComponent(_connectGroup, new Vector2(36f, 26f), new Vector2(690f, 54f),
            Vector2.zero, "Instagram @zhengwunoon\ngithub.com/zhengwunoon-collab/HollowKnight-Seamless-Coop",
            20, alignment: TextAnchor.LowerLeft);
        credit.IgnorePointer();
        credit.SetColor(new Color(.82f, .86f, .91f, .86f));
        RefreshLanguage();
    }

    private bool ValidatePort(out int port) {
        if (int.TryParse(_portInput.GetInput(), out port) && port is >= 1 and <= 65535) return true;
        _portInput.Field.Select();
        SetFeedbackText(ErrorColor, UiManager.Label("noPort"));
        return false;
    }

    internal void MixedHost() {
        if (!ValidateUsername(out var username) || !ValidatePort(out var port)) return;
        _codeInput.SetInput(string.Empty);
        SteamButtonPressed?.Invoke(username, port, false);
    }

    /// <summary>
    /// Callback method for when the connect button is pressed.
    /// </summary>
    internal void OnConnectButtonPressed() {
        var address = _addressInput.GetInput();

        if (address.Length == 0) {
            // Let the user know that the address is empty
            _addressInput.Field.Select();
            SetFeedbackText(ErrorColor, UiManager.Label("noAddress"));

            return;
        }

        if (!ValidatePort(out var port) || !ValidateUsername(out var username)) {
            return;
        }

        if (!RoomCode.IsValid(RoomCode.Normalize(_codeInput.GetInput()))) {
            _codeInput.Field.Select();
            SetFeedbackText(ErrorColor, UiManager.Label("enterCode"));
            return;
        }

        // Input values were valid, so we can store them in the settings
        _pendingAddress = address;
        _pendingPort = port;
        _modSettings.Username = username;

        BeginConnect();
        ConnectButtonPressed?.Invoke(address, port, username);
    }

    internal void BeginConnect() {
        Connecting = true;
        SetFeedbackText(Color.white, UiManager.Label("connecting"));
    }

    internal string TakeGameCode() {
        var value = _codeInput.GetInput();
        _codeInput.SetInput(string.Empty);
        return value;
    }

    /// <summary>
    /// Callback method for when the start hosting button is pressed.
    /// </summary>
    internal void OnStartButtonPressed() {
        _codeInput.SetInput(string.Empty);
        if (!ValidatePort(out var port) || !ValidateUsername(out var username)) {
            return;
        }

        _modSettings.Username = username;
        StartHostButtonPressed?.Invoke(username, port);
    }

    /// <summary>
    /// Set the feedback text with the given color and content.
    /// </summary>
    /// <param name="color">The color of the text.</param>
    /// <param name="text">The content of the text.</param>
    private void SetFeedbackText(Color color, string text) {
        _feedbackText.SetColor(color);
        _feedbackText.SetText(text);
        _feedbackText.SetActive(true);

        if (_feedbackHideCoroutine != null) {
            MonoBehaviourUtil.Instance.StopCoroutine(_feedbackHideCoroutine);
        }

        _feedbackHideCoroutine = MonoBehaviourUtil.Instance.StartCoroutine(WaitHideFeedbackText());
    }

    /// <summary>
    /// Coroutine for hiding the feedback text after a delay.
    /// </summary>
    /// <returns>An enumerator for the coroutine.</returns>
    private IEnumerator WaitHideFeedbackText() {
        yield return new WaitForSecondsRealtime(FeedbackTextHideTime);
        if (Connecting) yield break;

        _feedbackText.SetActive(false);
    }

    private bool ValidateUsername(out string username) {
        username = _usernameInput.GetInput();

        if (username.Length == 0) {
            _usernameInput.Field.Select();
            SetFeedbackText(ErrorColor, UiManager.Label("noName"));
            return false;
        }

        if (username.Length > ServerManager.UsernameMaxLength) {
            SetFeedbackText(ErrorColor, UiManager.Label("longName"));
            return false;
        }

        return true;
    }
}
