using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Hkmp.Game.Server.Save;
using Hkmp.Util;
using Modding.Menu;
using Modding.Menu.Config;
using UnityEngine;

namespace Hkmp.Ui;

internal partial class UiManager {
#if HK_UNITY6
    // Same invalidation as UIManager.UIExplicitSwitchUser. The four native
    // cards otherwise keep the previous directory's thumbnail and slot state.
    private static void ClearSlotCache(UIManager menu) {
        foreach (var slot in menu.saveProfileScreen.GetComponentsInChildren<UnityEngine.UI.SaveSlotButton>(true))
            slot.ClearCache();
    }
#endif
    internal void ShowReconnect(Action cancel, Func<bool> current) {
        // HideCurrentMenu handles dynamic screens but not the title artwork or buttons.
        System.Collections.IEnumerator Open() {
            yield return LeaveTitle();
            if (current() && UM.menuState == GlobalEnums.MainMenuState.MAIN_MENU)
                ShowCampaignChoices(Label("retrying"), new() { (Label("cancel"), cancel) }, cancel, addBack: false);
        }

        UM.StartCoroutine(Open());
    }

    internal void ReconnectAttempt(int attempt, int max) {
        if (_campaignMenu && UM.currentDynamicMenu == _campaignMenu)
            _campaignMenu.title.GetComponent<UnityEngine.UI.Text>().text = Label("retryAttempt", attempt, max);
    }

    internal void CloseReconnect() {
        if (_campaignMenu && UM.currentDynamicMenu == _campaignMenu &&
            UM.menuState == GlobalEnums.MainMenuState.DYNAMIC_MENU)
            ReturnToTitle();
    }

    internal CampaignSave SelectedCampaign { get; private set; }
    private MenuScreen _campaignMenu;
    internal static readonly Dictionary<string, string[]> CampaignText =
        FileUtil.LoadObjectFromEmbeddedJson<Dictionary<string, string[]>>("Hkmp.Resource.campaign-menu.json");

    // English first, then Simplified Chinese. Untranslated native locales
    // fall back per key, so adding a locale never changes a wire identifier.
    private static readonly string[] Languages = { "EN", "ZH", "ES", "DE", "FR", "IT", "JA", "KO", "PT", "RU", "ZH_TW" };

    internal static int Locale {
        get {
#if HK_UNITY6
            var code = TeamCherry.Localization.Language.CurrentLanguage();
#else
            var code = Language.Language.CurrentLanguage();
#endif
            return System.Math.Max(0, Array.IndexOf(Languages, code.ToString()));
        }
    }

    internal static string Label(string key, params object[] args) {
        var template = SystemText.Pick(CampaignText[key], Locale);
        // Retain the resource reference for identical labels with different meanings.
        return args.Length == 0 ? template : string.Format(template, args);
    }

    private void ShowCampaignChoices(string title, List<(string label, Action select)> choices, Action back,
        List<string> details = null, Action shown = null, bool cards = false, bool addBack = true) {
        var old = _campaignMenu;
        // SessionMenu's busy guard, scoped to this one-use screen. The native
        // transition keeps its old buttons alive until the next screen is shown.
        var leaving = false;
        void Leave(Action action) {
            if (leaving) return;
            leaving = true;
            action();
        }

        if (addBack) choices.Add((Label("back"), back));
        _campaignMenu = MenuUtils.CreateMenuBuilder(title).AddContent(
            RegularGridLayout.CreateVerticalLayout(cards ? 229f : details == null ? 105f : 79f), area => {
                if (details != null) {
                    foreach (var line in details) {
                        area.AddTextPanel("Detail", new RelVector2(new Vector2(1500, 70)), new TextPanelConfig {
                            Text = line, Size = 33, Font = TextPanelConfig.TextFont.NotoSerifCJKSCRegular,
                            Anchor = TextAnchor.MiddleCenter
                        });
                    }
                }
                var slot = 0;
                foreach (var choice in choices) {
                    area.AddMenuButton(choice.label, new MenuButtonConfig {
                        Label = choice.label, SubmitAction = _ => Leave(choice.select),
                        CancelAction = _ => Leave(back), Proceed = true
                    }, out var button);
                    if (cards) {
                        var rect = (RectTransform) button.transform;
                        rect.anchoredPosition += Vector2.down * 113;
                        if (++slot <= CampaignFiles.Slots)
                            DrawSaveCard(button, slot, CampaignFiles.Card(slot, _modSettings.AuthKey));
                    }
                }
            }).Build();
        // GoToDynamicMenu assigns currentDynamicMenu only after ShowMenu finishes.
        // A synchronous lobby result must not retire a screen still being animated.
        System.Collections.IEnumerator AfterShow(MenuScreen screen) {
            yield return new WaitUntil(() => !screen || leaving || _campaignMenu != screen || UM.currentDynamicMenu == screen);
            if (screen && !leaving && _campaignMenu == screen) shown();
        }
        UM.UIGoToDynamicMenu(_campaignMenu);
        if (shown != null) UM.StartCoroutine(AfterShow(_campaignMenu));
        if (old) GM.StartCoroutine(DiscardCampaignMenu(old));
    }

    private static System.Collections.IEnumerator DiscardCampaignMenu(MenuScreen old) {
        yield return new WaitUntil(() => !old || !old.gameObject.activeInHierarchy || UM.currentDynamicMenu != old);
        if (old) UnityEngine.Object.Destroy(old.gameObject);
    }

    internal static string MapVisibilityLabel(int mode) =>
        mode == 2 ? Label("mapAlways") : mode == 1 ? Label("mapCompass") : Switch(false);

    internal static string Switch(bool enabled) => Label(enabled ? "settingOn" : "settingOff");

    private static string Rules(Game.Settings.ServerSettings settings) => Label("rules",
        Switch(settings.DisplayNames), Switch(settings.AllowSkins));

    private List<string> RoomSummary(string username, int port) {
        var access = Steam?.Hosting == true
            ? Label(Steam.Friends ? "steamFriends" : "steamPrivate") : Label("directPrivate");
        return new List<string> {
            Label("roomLine", username, access),
            port == 0 ? Label("sessionSteam") : Label("sessionPort", port),
            Rules(_modSettings.ServerSettings)
        };
    }

    private void OpenRecent() {
        _connectGroup.SetActive(false);
        var choices = new List<(string, Action)>();
        foreach (var entry in (_modSettings.RecentGames ?? new()).Take(3)) {
            if (entry == null || string.IsNullOrEmpty(entry.Address) || entry.Port is < 1 or > 65535) continue;
            var title = Label("recentEntry", choices.Count + 1,
                entry.LastPlayed.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            choices.Add((title, () => Review(false)));
            void Review(bool visible, bool copied = false) {
                var endpoint = $"{entry.Address}:{entry.Port}";
                ShowCampaignChoices(title, new() {
                    (Label("useRecent"), () => {
                        _connectInterface.SelectRecent(entry);
                        SwitchConnection(ConnectPage.Manual);
                    }),
                    (Label(visible ? "hideEndpoint" : "showEndpoint"), () => Review(!visible)),
                    (Label("copyEndpoint"), () => {
                        UnityEngine.GUIUtility.systemCopyBuffer = endpoint;
                        Review(visible, true);
                    }),
                    (Label("forgetRoom"), () => {
                        _modSettings.RecentGames.Remove(entry);
                        if (_modSettings.ConnectAddress == entry.Address && _modSettings.ConnectPort == entry.Port) {
                            _modSettings.ConnectAddress = "";
                            _modSettings.ConnectPort = -1;
                            _connectInterface.SelectRecent(new Game.Settings.ModSettings.RecentGame { Address = "" });
                        }
                        OpenRecent();
                    })
                }, OpenRecent, new() { visible ? endpoint : Label("hidden"), copied ? Label("roomCopied") : Label("privateHistory") });
            }
        }
        ShowCampaignChoices(Label("recentGames"), choices, () => ReturnFromSteam(),
            new() { Label(choices.Count == 0 ? "recentEmpty" : "privateHistory") });
    }

    private void OpenCampaignMenu(string username, int port) {
        _connectGroup.SetActive(false);
        var slots = new List<(string, Action)>();
        for (int i = 1; i <= CampaignFiles.Slots; i++) {
            var slot = i;
            slots.Add((Label("slot", slot), () => ShowSlot(slot)));
        }
        ShowCampaignChoices(Label("title"), slots, () => {
            if (Steam?.Hosting == true) Steam.Close();
            UM.UIGoToDynamicMenu(_connectMenu);
            _connectGroup.SetActive(true);
        }, cards: true);

        void ShowSlot(int slot) {
            var exists = CampaignFiles.Exists(slot);
            if (exists && CampaignFiles.Card(slot, _modSettings.AuthKey).player == null) {
                OpenBackups(slot, () => OpenCampaignMenu(username, port));
                return;
            }
            var choices = new List<(string, Action)> {
                (Label(exists ? "load" : "create"), () => {
                    try { StartCampaign(slot, username, port); }
                    catch (NotSupportedException) {
                        ShowCampaignChoices(Label("normalOnly"), new(), () => ShowSlot(slot));
                    }
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) {
                        Logging.Logger.Error(e.Message);
                        ShowCampaignChoices(Label(e is UnauthorizedAccessException ? "wrongMember" : "unreadable"), new(), () => ShowSlot(slot));
                    }
                })
            };
            if (!exists) choices.Add((Label("importVanilla"), () => PreviewVanilla(slot, () => ShowSlot(slot))));
            if (exists) choices.Add((Label("backups"), () => OpenBackups(slot, () => ShowSlot(slot))));
            if (exists && CampaignFiles.CanDelete(slot, _modSettings.AuthKey)) {
                choices.Add((Label("delete"), () =>
                    ShowCampaignChoices(Label("confirm", slot), new() {
                        (Label("cancel"), () => ShowSlot(slot)),
                        (Label("yes"), () => {
                            if (CampaignFiles.CanDelete(slot, _modSettings.AuthKey)) CampaignFiles.Delete(slot);
                            OpenCampaignMenu(username, port);
                        })
                    }, () => ShowSlot(slot), addBack: false)));
            }
            ShowCampaignChoices(Label("slot", slot), choices, () => OpenCampaignMenu(username, port),
                RoomSummary(username, port));
        }
    }

    // HKMultiplayerMOD MultiplayerMenu.Backups (MIT, Yesid Robayo), adapted
    // to CampaignMenu's title navigation and single-record commit boundary.
    private void OpenBackups(int slot, Action back, int offset = 0) {
        const int pageSize = 3;
        try {
            var points = CampaignFiles.Points(slot);
            var choices = new List<(string, Action)>();
            foreach (var file in points.Skip(offset).Take(pageSize)) {
                var kind = file.EndsWith(".bak", StringComparison.Ordinal) ? "previous"
                    : file.Contains(CampaignHistory.BeforeRestore) ? "undo"
                    : file.Contains(CampaignHistory.Rescue) ? "rescue"
                    : file.Contains(".history") ? "session" : "current";
                var label = Label("point", Label(kind), File.GetLastWriteTime(file).ToString("yyyy-MM-dd HH:mm:ss"));
                choices.Add((label, () => {
                    try {
                        var preview = CampaignFiles.Inspect(slot, file, _modSettings.AuthKey);
                        ShowDetail(preview, label, 0);
                    } catch (Exception e) when (FileError(e)) {
                        ShowCampaignChoices(Label("unreadable"), new(), Refresh);
                    }
                }));
            }
            if (offset + pageSize < points.Length)
                choices.Add((Label("older"), () => OpenBackups(slot, back, offset + pageSize)));
            if (offset > 0) choices.Add((Label("newer"), () => OpenBackups(slot, back, offset - pageSize)));
            ShowCampaignChoices(Label("backupsFor", slot), choices, back);
        } catch (Exception e) when (FileError(e)) {
            ShowCampaignChoices(Label("unreadable"), new(), back);
        }

        void Refresh() => OpenBackups(slot, back, offset);

        void ShowDetail(CampaignHistory.Preview preview, string point, int index) {
            var rows = new List<string> {
                point, Label("revision", preview.Revision, preview.Minutes, preview.Characters.Count)
            };
            var actions = new List<(string, Action)>();
            if (preview.Characters.Count > 0) {
                var member = preview.Characters[index];
                var stats = member.data;
                rows.Add(Label("identity", Label(member.host ? "host" : "guest"), member.tag, stats.Geo,
                    stats.Essence, member.comparison == "" ? "" : Label(member.comparison)));
                rows.Add(Label("progress", stats.Masks > 0 ? stats.Masks.ToString() : Label("missingStat"),
                    stats.Vessels, stats.NailUpgrades, stats.Abilities, stats.Charms));
                if (preview.Characters.Count > 1)
                    actions.Add((Label("nextMember", index + 1, preview.Characters.Count),
                        () => ShowDetail(preview, point, (index + 1) % preview.Characters.Count)));
            }
            if (preview.DifferentHost) rows.Add(Label("wrongMember"));
            if (preview.CanRestore) {
                actions.Add((Label("restore"), () => {
                    void Cancel() => ShowDetail(preview, point, index);
                    var warning = new List<string> { point, Label("whole"), Label(preview.HasCurrent ? "keepCurrent" : "noCurrent") };
                    if (preview.Missing > 0) warning.Add(Label("missingMembers", preview.Missing));
                    ShowCampaignChoices(Label("restoreSlot", slot), new() {
                        (Label("cancel"), Cancel),
                        (Label("confirmRestore"), () => {
                            try {
                                CampaignFiles.Restore(preview);
                                ShowCampaignChoices(Label("restored"), new(), back);
                            } catch (Exception e) when (FileError(e)) {
                                ShowCampaignChoices(Label("restoreFailed"), new(), back);
                            }
                        })
                    }, Cancel, warning, addBack: false);
                }));
            }
            ShowCampaignChoices(Label("backupsFor", slot), actions, Refresh, rows);
        }
    }

    private static bool FileError(Exception e) =>
        e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException;

    // MultiplayerMenu.AddSaveButton (HKMultiplayerMOD 999e9563, MIT, Yesid Robayo).
    private void PreviewVanilla(int slot, Action back) {
        var choices = new List<(string, Action)>();
        for (var i = 1; i <= 4; i++) {
            var number = i;
            choices.Add((Label("originalSlot", number), () => {
                var screen = _campaignMenu;
                CampaignFiles.ReadSlot(number, data => {
                    if (!screen || screen != _campaignMenu) return;
                    var pd = data?.playerData;
                    if (pd == null || pd.permadeathMode == 2) {
                        ShowCampaignChoices(Label("noOriginal"), new(), () => PreviewVanilla(slot, back));
                        return;
                    }

                    var mode = Label(pd.bossRushMode ? "godseeker" : pd.permadeathMode == 1 ? "steel" : "normal");
                    var supported = ServerSaveData.SupportsCampaignMode(pd.permadeathMode, pd.bossRushMode);
                    var options = new List<(string, Action)> { (Label("cancel"), back) };
                    if (supported) {
                        options.Add((Label("copyCampaign", slot), () => {
                            try {
                                CampaignFiles.CreateFromSave(slot, _modSettings.AuthKey, data);
                                back();
                            } catch (Exception e) when (e is not OutOfMemoryException) {
                                Logging.Logger.Warn($"Co-op import failed ({e.GetType().Name})");
                                ShowCampaignChoices(Label("unreadable"), new(), back);
                            }
                        }));
                    }
                    ShowCampaignChoices(Label("originalSlot", number), options, back, new() {
                        Label("importDetails", mode, (int) pd.playTime / 60, pd.maxHealthBase, pd.nailSmithUpgrades),
                        Label(supported ? "copyOnly" : "normalOnly")
                    }, addBack: false);
                });
            }));
        }
        ShowCampaignChoices(Label("importVanilla"), choices, back);
    }

    private bool? _pendingHost;

    internal void StartCampaign(int slot, string username, int port) {
        var record = CampaignFiles.Read(slot, _modSettings.AuthKey);
        SelectedCampaign = record;
        _pendingHost = record == null;
        try {
            CampaignFiles.Enter(slot, record);
            RequestServerStartHostEvent?.Invoke(port);
            RequestClientConnectEvent?.Invoke(LocalhostAddress, port, username, true);
        } catch (System.Net.Sockets.SocketException error) {
            // A failed bind can leave both the selected profile and a partial server.
            OnFailedConnect(new Networking.Client.ConnectionFailedResult {
                PortInUse = error.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse,
                Reason = Networking.Client.ConnectionFailedReason.SocketException
            });
        } catch {
            AbortHostLogin();
            throw;
        } finally { SelectedCampaign = null; }
    }

    // The local Knight must also pass the handshake. Until then the game
    // must not start a native save or accept gameplay input.
    internal void EnterHostedCampaign() {
        if (_pendingHost is not bool newGame) return;
        _pendingHost = null;
        EnterGameFromMultiplayerMenu(newGame);
    }

    private bool AbortHostLogin() {
        if (_pendingHost == null) return false;
        _pendingHost = null;
        RequestServerStopHostEvent?.Invoke();
        CampaignFiles.Detach();
        return true;
    }
}
