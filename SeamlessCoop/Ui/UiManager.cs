using System;
using System.Collections;
using System.Collections.Generic;
using GlobalEnums;
using Hkmp.Api.Client;
using Hkmp.Game.Settings;
using Hkmp.Game.Server.Save;
using Hkmp.Networking.Client;
using Hkmp.Ui.Chat;
using Hkmp.Util;
using Modding;
using Modding.Menu;
using Modding.Menu.Config;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Logger = Hkmp.Logging.Logger;
using Object = UnityEngine.Object;

namespace Hkmp.Ui;

/// <inheritdoc />
internal partial class UiManager : IUiManager {
    #region Internal UI manager variables and properties

    /// <summary>
    /// The font size of header text.
    /// </summary>
    public const int HeaderFontSize = 34;

    /// <summary>
    /// The font size of normal text.
    /// </summary>
    public const int NormalFontSize = 24;

    /// <summary>
    /// The font size of the chat text.
    /// </summary>
    public const int ChatFontSize = 22;

    /// <summary>
    /// The font size of sub text.
    /// </summary>
    public const int SubTextFontSize = 22;
    
    /// <summary>
    /// The address to connect to the local device.
    /// </summary>
    private const string LocalhostAddress = "127.0.0.1";

    /// <summary>
    /// Expression for the GameManager instance.
    /// </summary>
    // ReSharper disable once InconsistentNaming
    private static GameManager GM => GameManager.instance;
    
    /// <summary>
    /// Expression for the UIManager instance.
    /// </summary>
    // ReSharper disable once InconsistentNaming
    private static UIManager UM => UIManager.instance;
    
    /// <summary>
    /// Expression for the InputHandler instance.
    /// </summary>
    // ReSharper disable once InconsistentNaming
    private static InputHandler IH => InputHandler.Instance;

    /// <summary>
    /// The global GameObject in which all UI is created.
    /// </summary>
    internal static GameObject UiGameObject;

    /// <summary>
    /// The chat box instance.
    /// </summary>
    internal static ChatBox InternalChatBox;
    
    /// <summary>
    /// Event that is fired when a server is requested to be hosted from the UI.
    /// </summary>
    public event Action<int> RequestServerStartHostEvent;

    /// <summary>
    /// Event that is fired when a server is requested to be stopped.
    /// </summary>
    public event Action RequestServerStopHostEvent;

    /// <summary>
    /// Event that is fired when a connection is requested with the given username, IP, port and whether it was a
    /// connection from hosting.
    /// </summary>
    public event Action<string, int, string, bool> RequestClientConnectEvent;

    /// <summary>
    /// Event that is fired when a disconnect is requested.
    /// </summary>
    public event Action RequestClientDisconnectEvent;

    /// <summary>
    /// The mod settings for HKMP.
    /// </summary>
    private readonly ModSettings _modSettings;

    /// <summary>
    /// The net client to check if we are connected to a server or not.
    /// </summary>
    private readonly NetClient _netClient;

    /// <summary>
    /// The connect interface.
    /// </summary>
    private ConnectInterface _connectInterface;
    internal string TakeGameCode() => _connectInterface.TakeGameCode();

    internal void NotifyEnd(string key) {
        InternalChatBox.AddMessage(Label(key));
        _connectInterface.Notice(key);
    }

    internal void NotifyRemoval() {
        InternalChatBox.AddMessage(Label("removed"));
        _connectInterface.Removed = true;
    }

    /// <summary>
    /// The menu screen for the connection UI.
    /// </summary>
    private MenuScreen _connectMenu;
    private readonly Dictionary<ConnectPage, MenuScreen> _connectionScreens = new();
    private ConnectPage _page;
    private MenuButton _joinInvite;

    private void ShowInvitation(bool waiting) {
        if (_joinInvite) _joinInvite.GetComponentInChildren<Text>(true).text = Label(waiting ? "steamReview" : "joinSteam");
    }

    private void SwitchConnection(ConnectPage page) {
        if (_netClient.ConnectionStatus != ClientConnectionStatus.NotConnected) return;
        _connectInterface.ShowDirect(_page = page);
        _connectMenu = _connectionScreens[page];
        UM.UIGoToDynamicMenu(_connectMenu);
        _connectGroup.SetActive(true);
        if (page == ConnectPage.Steam) ShowInvitation(Steam?.Invited == true);
    }

    
    /// <summary>
    /// The group that controls the connection UI.
    /// </summary>
    private ComponentGroup _connectGroup;

    /// <summary>
    /// List of event trigger entries for the original back triggers for the save selection screen. These triggers are
    /// stored when they are override to get back to our connection menu.
    /// </summary>
    private List<EventTrigger.Entry> _originalBackTriggers;

    /// <summary>
    /// Callback action to execute when save slot selection is finished. The boolean parameter indicates whether a
    /// save slot was selected (true) or the menu was exited through the back button (false). 
    /// </summary>
    private Action<bool> _saveSlotSelectedAction;

    #endregion

    #region IUiManager properties

    /// <inheritdoc />
    public IChatBox ChatBox => InternalChatBox;

    #endregion

    public UiManager(ModSettings modSettings, NetClient netClient) {
        _modSettings = modSettings;
        if (UpdateClient.Enabled) modSettings.InitializeUpdateChannel(UpdateClient.Version);
        _netClient = netClient;
    }
    
    /// <summary>
    /// Initialize the UI manager by creating UI and register various hooks.
    /// </summary>
    public void Initialize() {
        // First we create a gameObject that will hold all other objects of the UI
        UiGameObject = new GameObject();

        // Create event system object
        var eventSystemObj = new GameObject("EventSystem");

        var eventSystem = eventSystemObj.AddComponent<EventSystem>();
        eventSystem.sendNavigationEvents = true;
        eventSystem.pixelDragThreshold = 10;

        eventSystemObj.AddComponent<StandaloneInputModule>();

        Object.DontDestroyOnLoad(eventSystemObj);

        // Make sure that our UI is an overlay on the screen
        UiGameObject.AddComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;

        // Also scale the UI with the screen size
        var canvasScaler = UiGameObject.AddComponent<CanvasScaler>();
        canvasScaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        canvasScaler.referenceResolution = new Vector2(1920f, 1080f);
        canvasScaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;

        UiGameObject.AddComponent<GraphicRaycaster>();

        Object.DontDestroyOnLoad(UiGameObject);

        var uiGroup = new ComponentGroup();

        _connectGroup = new ComponentGroup(false);

        _connectInterface = new ConnectInterface(
            _modSettings,
            _connectGroup
        );

        MenuLanguage.Bind(UiGameObject, _connectInterface.RefreshLanguage);

        var inGameGroup = new ComponentGroup(parent: uiGroup);

        var infoBoxGroup = new ComponentGroup(parent: inGameGroup);

        InternalChatBox = new ChatBox(infoBoxGroup, _modSettings);

        var pingGroup = new ComponentGroup(parent: inGameGroup);

        new PingInterface(
            pingGroup,
            _modSettings,
            _netClient
        );

        // Register callbacks to make sure the UI is hidden and shown at correct times
        On.UIManager.SetState += (orig, self, state) => {
            orig(self, state);

            if (state == UIState.PAUSED) {
                inGameGroup.SetActive(false);
            } else {
                // Only show chat box UI in gameplay scenes
                if (!SceneUtil.IsNonGameplayScene(SceneUtil.GetCurrentSceneName())) {
                    inGameGroup.SetActive(true);
                }
            }
        };
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += (_, newScene) => {
            if (newScene.name == "Menu_Title") _netClient.TraceLifecycle("title");
            var isNonGamePlayScene = SceneUtil.IsNonGameplayScene(newScene.name);
            
            eventSystem.enabled = !isNonGamePlayScene;
            inGameGroup.SetActive(!isNonGamePlayScene);
        };

        ModHooks.LanguageGetHook += (key, sheet, orig) => {
            if (key == "StartMultiplayerBtn" && sheet == "MainMenu") {
                var entry = Label("coopEntry");
                return UpdateClient.Available ? entry + "  ·  " + UpdateHighlight() : entry;
            }
            
            if (key == "MODAL_PROGRESS" && sheet == "MainMenu" && _netClient.IsConnected) {
                return Label("willLeave");
            }

            return orig;
        };
        
#if HK_UNITY6
        On.UIManager.UIGoToProfileMenu += (orig, self) => {
            if (self.menuState != MainMenuState.MAIN_MENU || !CampaignFiles.SeparateProfiles) {
                orig(self);
                return;
            }
            void Open(bool native) {
                CampaignFiles.SelectSinglePlayer(native);
                ClearSlotCache(self);
                orig(self);
            }
            if (!CampaignFiles.HasLegacySlots) {
                Open(true);
                return;
            }
            IEnumerator ChooseProfile() {
                yield return LeaveTitle();
                ShowCampaignChoices(Label("soloSaves"), new() {
                    (Label("nativeSaves"), () => Open(true)),
                    (Label("legacySaves"), () => Open(false))
                }, ReturnToTitle);
            }
            self.StartCoroutine(ChooseProfile());
        };
#endif
        On.UIManager.UIGoToMainMenu += (orig, self) => {
            CampaignFiles.IsolateSlots();
            orig(self);

            TryAddMultiplayerScreen();
        };
        
        TryAddMultiplayerScreen();

        _connectInterface.SteamButtonPressed += (username, port, review) => {
            _reviewInvite = review;
            OpenSteam(username, port);
        };
        _connectInterface.RecentPressed += OpenRecent;
        MonoBehaviourUtil.Instance.OnUpdateEvent += UpdateSteam;
        if (UpdateClient.Enabled) MonoBehaviourUtil.Instance.OnUpdateEvent += PollUpdates;

        _connectInterface.StartHostButtonPressed += (username, port) => {
            if (_modSettings.FullSynchronisation) {
                OpenCampaignMenu(username, port);
                return;
            }
            OpenSaveSlotSelection(saveSelected => {
                if (!saveSelected) {
                    return;
                }

                RequestServerStartHostEvent?.Invoke(port);
                RequestClientConnectEvent?.Invoke(LocalhostAddress, port, username, true);
            });
        };

        _connectInterface.ConnectButtonPressed += (address, port, username) => {
            RequestClientConnectEvent?.Invoke(address, port, username, false);
        };

        On.UIManager.ReturnToMainMenu += (orig, self) => {
            if (_netClient.IsConnected) _netClient.TraceLifecycle("quit");
            if (CampaignFiles.Hosting) GM.SaveGame();
            RequestClientDisconnectEvent?.Invoke();
            RequestServerStopHostEvent?.Invoke();
            
            return orig(self);
        };

        // Hook to make sure that after game completion cutscenes we do not head to the main menu, but stay hosting/
        // connected to the server. Otherwise, if the host would go to the main menu, every other player would be
        // disconnected
        On.CutsceneHelper.DoSceneLoad += (orig, self) => {
            if (!_netClient.IsConnected) {
                orig(self);
                return;
            }

            var sceneName = self.gameObject.scene.name;
            
            Logger.Debug($"DoSceneLoad of CutsceneHelper for next scene type: {self.nextSceneType}, scene name: {sceneName}");

            var toMainMenu = self.nextSceneType.Equals(CutsceneHelper.NextScene.MainMenu) 
                             || self.nextSceneType.Equals(CutsceneHelper.NextScene.MainMenuNoSave);
            if (self.nextSceneType.Equals(CutsceneHelper.NextScene.PermaDeathUnlock)) {
                toMainMenu |= GM.GetStatusRecordInt("RecPermadeathMode") != 0;
            }

            if (toMainMenu) {
                if (PlayerData.instance.GetInt("permadeathMode") != 0) {
                    // We are running Steel Soul mode, so we disconnect and go to main menu instead of reloading to
                    // the last save point
                    Logger.Debug("  NextSceneType is main menu, disconnecting because of Steel Soul");
                    
                    RequestClientDisconnectEvent?.Invoke();
                    RequestServerStopHostEvent?.Invoke();
                    
                    orig(self);
                    return;
                }
                
                Logger.Debug("  NextSceneType is main menu, transitioning to last save point instead");
                
                GameManager.instance.ContinueGame();
                return;
            }

            orig(self);
        };
    }
    
    /// <summary>
    /// Enter the game with the current PlayerData from the multiplayer menu. This assumes that the PlayerData
    /// instance is populated with values already.
    /// </summary>
    public void EnterGameFromMultiplayerMenu(bool newGame) {
        IH.StopUIInput();

        _connectGroup.SetActive(false);

        UM.uiAudioPlayer.PlayStartGame();
        if (MenuStyles.Instance) {
            MenuStyles.Instance.StopAudio();
        }

        if (newGame) {
            Logger.Debug("Entering game from MP menu for new game");
            GM.StartCoroutine(GM.RunStartNewGame());
        } else {
            Logger.Debug("Entering game from MP menu for a continued game");
#if HK_UNITY6
            // Server saves omit this presentation flag. ContinueGame never runs
            // the opening. Restore the native credits result before *any* entry
            // into King's Pass so that even the fall from the cliffs uses the
            // native delayed EnableControl, not a wait for a missing intro.
            PlayerData.instance.openingCreditsPlayed = true;
#endif
            CampaignFiles.PrepareContinue();
            GM.ContinueGame();
        }
    }

    /// <summary>
    /// Return to the main menu from in-game. Used whenever the player disconnects from the current server.
    /// </summary>
    public void ReturnToMainMenuFromGame() {
        _netClient.TraceLifecycle("return");
        // GameManager's forced DontSave path bypasses the UIManager quit hook.
        RequestServerStopHostEvent?.Invoke();
        IH.StopUIInput();
        
        UM.StartCoroutine(GM.ReturnToMainMenu(
            GameManager.ReturnToMainMenuSaveModes.DontSave,
            _ => {
                IH.StartUIInput();
                UM.returnMainMenuPrompt.HighlightDefault();
            }
        ));
    }

    /// <summary>
    /// Open the save slot selection screen (from the multiplayer connect menu) and execute the given callback when
    /// a save is selected.
    /// </summary>
    /// <param name="callback">The action to execute when save slot selection is finished. The boolean parameter
    /// indicates whether a save slot is selected (true) or the back button was pressed (false). Can be null, in which
    /// case no callback is executed.</param>
    public void OpenSaveSlotSelection(Action<bool> callback = null) {
        CampaignFiles.IsolateSlots();
#if HK_UNITY6
        if (CampaignFiles.SeparateProfiles) ClearSlotCache(UM);
#endif
        _saveSlotSelectedAction = SaveSlotSelectedCallback;

        On.GameManager.StartNewGame += OnStartNewGame;
        On.GameManager.ContinueGame += OnContinueGame;

        UM.StartCoroutine(GoToSaveMenu());
        return;

        void SaveSlotSelectedCallback(bool saveSelected) {
            callback?.Invoke(saveSelected);

            On.GameManager.StartNewGame -= OnStartNewGame;
            On.GameManager.ContinueGame -= OnContinueGame;
        }
    }
    
    /// <summary>
    /// Callback method for when a new game is started. This is used to check when to start a hosted server from
    /// the save menu.
    /// </summary>
    private void OnStartNewGame(On.GameManager.orig_StartNewGame orig, GameManager self, bool permaDeathMode, bool bossRushMode) {
        orig(self, permaDeathMode, bossRushMode);
        _saveSlotSelectedAction.Invoke(true);
    }

    /// <summary>
    /// Callback method for when a save file is continued. This is used to check when to start a hosted server from
    /// the save menu.
    /// </summary>
    private void OnContinueGame(On.GameManager.orig_ContinueGame orig, GameManager self) {
        orig(self);
        _saveSlotSelectedAction.Invoke(true);
    }

    /// <summary>
    /// Try to add the "Start Multiplayer" button and multiplayer menu screen to the main menu. Will not add the button
    /// or screen if they already exist.
    /// </summary>
    private void TryAddMultiplayerScreen() {
        var btnParent = UM.mainMenuButtons.gameObject;
        if (!btnParent) {
            return;
        }

        var startMultiBtn = btnParent.FindGameObjectInChildren("StartMultiplayerButton");
        if (startMultiBtn) {
            _coopEntry = startMultiBtn.GetComponent<AutoLocalizeTextUI>();
            FixMultiplayerButtonNavigation(startMultiBtn);
            
            return;
        }

        var startGameBtn = UM.mainMenuButtons.startButton.gameObject;
        if (!startGameBtn) {
            return;
        }

        startMultiBtn = Object.Instantiate(startGameBtn, btnParent.transform);
        if (!startMultiBtn) {
            return;
        }

        startMultiBtn.name = "StartMultiplayerButton";
        startMultiBtn.transform.SetSiblingIndex(1);

        _coopEntry = startMultiBtn.GetComponent<AutoLocalizeTextUI>();
        _coopEntry.textKey = "StartMultiplayerBtn";
        _coopEntry.textField.supportRichText = true;
        _coopEntry.RefreshTextFromLocalization();

        var eventTrigger = startMultiBtn.GetComponent<EventTrigger>();
        eventTrigger.triggers.Clear();
        
        ChangeBtnTriggers(eventTrigger, () => UM.StartCoroutine(GoToMultiplayerMenu()));
        
        // Fix navigation now and when the IH can accept input again
        FixMultiplayerButtonNavigation(startMultiBtn);
        
        UM.StartCoroutine(WaitForInput());
        IEnumerator WaitForInput() {
            yield return new WaitUntil(() => IH.acceptingInput);
            
            FixMultiplayerButtonNavigation(startMultiBtn);   
        }
        
        foreach (ConnectPage page in Enum.GetValues(typeof(ConnectPage)))
            _connectionScreens[page] = ConnectionScreen(page);
        _connectMenu = _connectionScreens[ConnectPage.Steam];
    }

    // GoToMainMenu does not hide the Modding API's dynamic menu.
    private static void ReturnToTitle() {
        UM.StartCoroutine(UM.HideCurrentMenu());
        UM.UIGoToMainMenu();
    }

    private MenuScreen ConnectionScreen(ConnectPage page) {
        var direct = page != ConnectPage.Steam;
        var form = _connectInterface;
        var controls = form.Controls(page);
        void Back(MenuSelectable _) {
            if (_netClient.ConnectionStatus == ClientConnectionStatus.Connecting)
                RequestClientDisconnectEvent?.Invoke();
            if (_page != ConnectPage.Steam) {
                SwitchConnection(_page switch {
                    ConnectPage.Manual => ConnectPage.Join,
                    ConnectPage.Direct => ConnectPage.Steam,
                    _ => ConnectPage.Direct
                });
                return;
            }
            ReturnToTitle();
            _connectGroup.SetActive(false);
        }

        form.Back = () => Back(null);
        var title = page switch {
            ConnectPage.Direct => "ipAdvanced",
            ConnectPage.Host => "startHost",
            ConnectPage.Join or ConnectPage.Manual => "ipJoin",
            ConnectPage.Help => "ipHelp",
            _ => "productTitle"
        };
        var space = page switch {
            ConnectPage.Host => 6,
            ConnectPage.Manual => 7,
            ConnectPage.Join => 5,
            _ => 2
        };
        var screen = MenuUtils.CreateMenuBuilder(Label(title))
            .AddContent(RegularGridLayout.CreateVerticalLayout(direct ? 78f : UpdateClient.Enabled ? 88f : 101f), area => {
                MenuButton ActionButton(string key, Action submit) {
                    area.AddMenuButton(key, new MenuButtonConfig {
                        Label = Label(key), CancelAction = Back,
                        SubmitAction = _ => {
                            if (!form.Connecting && _netClient.ConnectionStatus == ClientConnectionStatus.NotConnected)
                                submit();
                        }
                    }, out var button);
                    controls.Add(button);
                    return button;
                }

                // The HKMP canvas keeps the editable fields, including the masked address.
                for (var i = 0; i < space; i++)
                    area.AddTextPanel("FieldSpace" + i, new RelVector2(Vector2.zero), new TextPanelConfig {
                        Text = string.Empty, Size = 1, Font = TextPanelConfig.TextFont.NotoSerifCJKSCRegular
                    });
                if (page == ConnectPage.Direct) {
                    ActionButton("startHost", () => SwitchConnection(ConnectPage.Host));
                    ActionButton("ipJoin", () => SwitchConnection(ConnectPage.Join));
                    ActionButton("recentGames", form.Recent);
                    ActionButton("ipHelp", () => SwitchConnection(ConnectPage.Help));
                } else if (page == ConnectPage.Host) {
                    ActionButton("startHost", form.OnStartButtonPressed);
                    ActionButton("mixedSteam", form.MixedHost);
                } else if (page == ConnectPage.Join) {
                    ActionButton("ipPaste", form.PasteInvitation);
                    ActionButton("connect", form.OnConnectButtonPressed);
                    ActionButton("ipManual", () => SwitchConnection(ConnectPage.Manual));
                } else if (page == ConnectPage.Manual) {
                    ActionButton("connect", form.OnConnectButtonPressed);
                } else if (!direct) {
                    ActionButton("hostSteam", () => form.SteamAction(false, false));
                    _joinInvite = ActionButton("joinSteam", () => form.SteamAction(true, Steam?.Invited == true));
                    ActionButton("ipAdvanced", () => SwitchConnection(ConnectPage.Direct));
                    if (UpdateClient.Enabled) _updates = ActionButton("updates", () => OpenUpdates());
                    ActionButton("helpFeedback", OpenHelp);
                }
            }).AddControls(new SingleContentLayout(new AnchoredPosition(
                    new Vector2(.5f, .5f), new Vector2(.5f, .5f), new Vector2(0f, -64f))), area => {
                area.AddMenuButton("BackButton", new MenuButtonConfig {
                    Label = Language.Language.Get("NAV_BACK", "MainMenu"),
                    CancelAction = Back, SubmitAction = Back, Proceed = true
                }, out var button);
                controls.Add(button);
            }).Build();
        MenuLanguage.Bind(screen.gameObject, direct || !UpdateClient.Enabled ? null : RefreshUpdateLabel);
        return screen;
    }
    
    /// <summary>
    /// Fix the navigation for the multiplayer button that is added to the main menu.
    /// </summary>
    /// <param name="multiBtnObject">The game object for the multiplayer button.</param>
    private void FixMultiplayerButtonNavigation(GameObject multiBtnObject) {
        // Fix navigation for buttons
        var startMultiBtnMenuBtn = multiBtnObject.GetComponent<MenuButton>();
        if (startMultiBtnMenuBtn) {
            var nav = UM.mainMenuButtons.startButton.navigation;
            nav.selectOnDown = startMultiBtnMenuBtn;
            UM.mainMenuButtons.startButton.navigation = nav;

            nav = UM.mainMenuButtons.optionsButton.navigation;
            nav.selectOnUp = startMultiBtnMenuBtn;
            UM.mainMenuButtons.optionsButton.navigation = nav;

            nav = startMultiBtnMenuBtn.navigation;
            nav.selectOnUp = UM.mainMenuButtons.startButton;
            startMultiBtnMenuBtn.navigation = nav;
        }
    }

    private IEnumerator LeaveTitle() {
        IH.StopUIInput();

        if (UM.menuState == MainMenuState.MAIN_MENU) {
            UM.StartCoroutine(ReflectionHelper.CallMethod<UIManager, IEnumerator>(UM, "FadeOutSprite", UM.gameTitle));
            UM.subtitleFSM.SendEvent("FADE OUT");
            yield return UM.StartCoroutine(UM.FadeOutCanvasGroup(UM.mainMenuScreen));
        } else if (UM.menuState == MainMenuState.SAVE_PROFILES) {
            yield return UM.StartCoroutine(UM.HideSaveProfileMenu());
        }
        
        IH.StartUIInput();
    }

    private IEnumerator GoToMultiplayerMenu() {
        CampaignFiles.IsolateSlots();
        yield return LeaveTitle();
        CheckSteam();
        _connectInterface.SuggestName(Steam?.Nickname);
        _connectMenu = _connectionScreens[ConnectPage.Steam];
        _connectInterface.ShowDirect(_page = ConnectPage.Steam);
        yield return UM.StartCoroutine(UM.ShowMenu(_connectMenu));

        UM.currentDynamicMenu = _connectMenu;
        UM.menuState = MainMenuState.DYNAMIC_MENU;

        _connectGroup.SetActive(true);
        _connectInterface.ShowPendingRemoval();
        ShowInvitation(Steam?.Invited == true);
    }

    /// <summary>
    /// Coroutine to go to the saves menu from the multiplayer menu. Used whenever the user selects to host a server.
    /// </summary>
    private IEnumerator GoToSaveMenu() {
        _connectGroup.SetActive(false);

        yield return UM.HideCurrentMenu();
        yield return UM.GoToProfileMenu();
        
        var saveProfilesBackBtn = UM.saveProfileControls.gameObject.FindGameObjectInChildren("BackButton");
        if (!saveProfilesBackBtn) {
            Logger.Info("saveProfilesBackBtn is null");
            yield break;
        }

        var eventTrigger = saveProfilesBackBtn.GetComponent<EventTrigger>();
        _originalBackTriggers = eventTrigger.triggers;

        eventTrigger.triggers = [];
        ChangeBtnTriggers(eventTrigger, () => {
            On.GameManager.StartNewGame -= OnStartNewGame;
            On.GameManager.ContinueGame -= OnContinueGame;

            _saveSlotSelectedAction.Invoke(false);
            
            UM.StartCoroutine(GoToMultiplayerMenu());
            
            eventTrigger.triggers = _originalBackTriggers;
        });
    }

    /// <summary>
    /// Change the triggers on a button with the given event trigger.
    /// </summary>
    /// <param name="eventTrigger">The event trigger of the button to change.</param>
    /// <param name="action">The action that should be executed whenever the button is triggered.</param>
    private void ChangeBtnTriggers(EventTrigger eventTrigger, Action action) {
        var entry = new EventTrigger.Entry {
            eventID = EventTriggerType.Submit
        };
        entry.callback.AddListener(_ => action.Invoke());
        eventTrigger.triggers.Add(entry);
        
        var entry2 = new EventTrigger.Entry {
            eventID = EventTriggerType.PointerClick
        };
        entry2.callback.AddListener(_ => action.Invoke());
        eventTrigger.triggers.Add(entry2);
    }
    
    #region Internal UI manager methods

    /// <summary>
    /// Callback method for when the client successfully connects.
    /// </summary>
    public void OnSuccessfulConnect() {
        _connectInterface.OnSuccessfulConnect();
    }

    /// <summary>
    /// Callback method for when the client fails to connect.
    /// </summary>
    /// <param name="result">The result of the failed connection.</param>
    public void OnFailedConnect(ConnectionFailedResult result) {
        if (AbortHostLogin()) ReturnFromSteam();
        if (Steam?.Client != null) Steam.Close();
        _connectInterface.OnFailedConnect(result);
    }

    /// <summary>
    /// Callback method for when the client disconnects.
    /// </summary>
    public void OnClientDisconnect() {
        if (AbortHostLogin()) ReturnFromSteam();
        if (Steam is { Hosting: false, Client: not null }) Steam.Close();
        InternalChatBox.HideChatInput();
        _connectInterface.OnClientDisconnect();
    }

    #endregion

    #region IUiManager methods

    /// <inheritdoc />
    public void DisableTeamSelection() {
    }

    /// <inheritdoc />
    public void EnableTeamSelection() {
    }

    /// <inheritdoc />
    public void DisableSkinSelection() {
    }

    /// <inheritdoc />
    public void EnableSkinSelection() {
    }

    #endregion
}
