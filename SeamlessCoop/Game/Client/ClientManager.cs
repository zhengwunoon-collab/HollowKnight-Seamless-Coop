using System;
using System.Collections.Generic;
using System.Linq;
using GlobalEnums;
using Hkmp.Animation;
using Hkmp.Api.Client;
using Hkmp.Eventing;
using Hkmp.Fsm;
using Hkmp.Game.Client.Entity;
using Hkmp.Game.Client.Save;
using Hkmp.Game.Command.Client;
using Hkmp.Game.Server;
using Hkmp.Game.Settings;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using Hkmp.Networking.Packet.Update;
using Hkmp.Ui;
using Hkmp.Util;
using Modding;
using UnityEngine;
using UnityEngine.SceneManagement;
using Logger = Hkmp.Logging.Logger;
using Object = UnityEngine.Object;
using Vector2 = Hkmp.Math.Vector2;

namespace Hkmp.Game.Client;

/// <summary>
/// Class that manages the client state (similar to ServerManager).
/// </summary>
internal partial class ClientManager : IClientManager {
    #region Internal client manager variables and properties

    /// <summary>
    /// The net client instance.
    /// </summary>
    private readonly NetClient _netClient;

    /// <summary>
    /// The packet manager instance for registering packet handler when we connect to a server.
    /// </summary>
    private readonly PacketManager _packetManager;

    /// <summary>
    /// The UI manager instance.
    /// </summary>
    private readonly UiManager _uiManager;

    /// <summary>
    /// The current server settings.
    /// </summary>
    private readonly ServerSettings _serverSettings;
    internal IEnumerable<byte> LegacySkinIds => _playerManager.LegacySkinIds;
    internal bool SkinsAllowed => _serverSettings.AllowSkins;

    internal void ShowBossBars(bool enabled) {
        _modSettings.ShowBossHealthBars = enabled;
        _entityManager.Boss.Bars.Enabled = enabled;
    }

    /// <summary>
    /// The loaded mod settings.
    /// </summary>
    private readonly ModSettings _modSettings;

    /// <summary>
    /// The player manager instance.
    /// </summary>
    private readonly PlayerManager _playerManager;

    /// <summary>
    /// The animation manager instance.
    /// </summary>
    private readonly AnimationManager _animationManager;

    /// <summary>
    /// The map manager instance.
    /// </summary>
    private readonly MapManager _mapManager;

    /// <summary>
    /// The entity manager instance.
    /// </summary>
    private readonly EntityManager _entityManager;

    /// <summary>
    /// The pause manager instance.
    /// </summary>
    private readonly PauseManager _pauseManager;

    /// <summary>
    /// The save manager instance.
    /// </summary>
    private readonly SaveManager _saveManager;

    /// <summary>
    /// The game patcher instance.
    /// </summary>
    private readonly GamePatcher _gamePatcher;

    /// <summary>
    /// The FSM patcher instance.
    /// </summary>
    private readonly FsmPatcher _fsmPatcher;

    /// <summary>
    /// The client addon manager instance.
    /// </summary>
    private readonly ClientAddonManager _addonManager;

    /// <summary>
    /// The client command manager instance.
    /// </summary>
    private readonly ClientCommandManager _commandManager;

    /// <summary>
    /// Dictionary containing a mapping from user IDs to the client player data.
    /// </summary>
    private readonly Dictionary<ushort, ClientPlayerData> _playerData;

    /// <summary>
    /// Whether we are automatically connected to an in-game hosted server.
    /// This is used to determine whether to apply save data from the server to the client and warp them to a bench.
    /// </summary>
    private bool _autoConnect;
    private ServerManager _localServer;

    /// <summary>
    /// The username that was last used to connect with.
    /// </summary>
    private string _username;

    /// <summary>
    /// Keeps track of the last updated location of the local player object.
    /// </summary>
    private Vector3 _lastPosition;
    private bool _lastRidingLift;

    /// <summary>
    /// Keeps track of the last updated scale of the local player object.
    /// </summary>
    private Vector3 _lastScale;
    private float _nextPoseRefresh;
    
    /// <summary>
    /// The last scene that the player was in, to check whether we should be sending that we left a certain scene.
    /// </summary>
    private string _lastScene;

    /// <summary>
    /// Whether full synchronisation is enabled for the server we are connected to.
    /// </summary>
    private bool _fullSynchronisation;

    /// <summary>
    /// Whether we have already determined whether we are scene host or not for the entity system.
    /// </summary>
    private bool _sceneHostDetermined;
    private HeroController _pendingRoomInput;
    private uint _roomVisit;
    private readonly RoomPresence _presence = new();
    private readonly List<IRoomData> _beforeBootstrap = new();
    private uint _confirmedRemoteNails;
    private uint _appliedRemoteNails;
    private static readonly bool TraceNailSoul = Environment.GetEnvironmentVariable("HKMP_PHASE1_TRACE") == "1";

    /// <summary>
    /// Event for when the server settings change after being received from the server.
    /// The parameter for the action is a copy of the last received server settings.
    /// </summary>
    public event Action<ServerSettings> ServerSettingsChangedEvent;

    /// <summary>
    /// Event for when the player's team changes after being received from the server.
    /// </summary>
    public event Action<Team> TeamChangedEvent;
    
    /// <summary>
    /// Event for when the player's skin changes after being received from the server.
    /// </summary>
    public event Action<byte> SkinChangedEvent;
    
    #endregion

    #region IClientManager properties

    /// <inheritdoc />
    public IMapManager MapManager => _mapManager;

    /// <inheritdoc />
    public IPauseManager PauseManager => _pauseManager;

    /// <inheritdoc />
    public string Username {
        get {
            if (!_netClient.IsConnected) {
                throw new Exception("Client is not connected, username is undefined");
            }

            return _username;
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<IClientPlayer> Players => _playerData.Values;

    /// <inheritdoc />
    public event Action ConnectEvent;

    /// <inheritdoc />
    public event Action DisconnectEvent;

    /// <inheritdoc />
    public event Action<IClientPlayer> PlayerConnectEvent;

    /// <inheritdoc />
    public event Action<IClientPlayer> PlayerDisconnectEvent;

    /// <inheritdoc />
    public event Action<IClientPlayer> PlayerEnterSceneEvent;

    /// <inheritdoc />
    public event Action<IClientPlayer> PlayerLeaveSceneEvent;

    /// <inheritdoc />
    public Team Team => _playerManager.LocalPlayerTeam;

    #endregion

    public ClientManager(
        NetClient netClient,
        PacketManager packetManager,
        UiManager uiManager,
        ServerSettings serverSettings,
        ModSettings modSettings
    ) {
        _netClient = netClient;
        _packetManager = packetManager;
        _uiManager = uiManager;
        _serverSettings = serverSettings;
        _modSettings = modSettings;

        _playerData = new Dictionary<ushort, ClientPlayerData>();

        _playerManager = new PlayerManager(serverSettings, _playerData);
        _animationManager = new AnimationManager(netClient, _playerManager);
        _mapManager = new MapManager(netClient, serverSettings);

        _entityManager = new EntityManager(netClient, _playerManager, _modSettings.Keybinds);
        _entityManager.Boss.Bars.Enabled = _modSettings.ShowBossHealthBars;
        
        _saveManager = new SaveManager(netClient, _entityManager);
        _netClient.UpdateManager.Snapshot = SessionSnapshot;

        _pauseManager = new PauseManager(netClient);
        _gamePatcher = new GamePatcher(netClient, _playerManager);
        _fsmPatcher = new FsmPatcher();

        _commandManager = new ClientCommandManager();
        var eventAggregator = new EventAggregator();

        var clientApi = new ClientApi(this, _commandManager, uiManager, netClient, eventAggregator);
        _addonManager = new ClientAddonManager(clientApi, _modSettings);
    }

    // Main-thread diagnostics only. Inspect existing avatar references at a
    // report or link transition. Never enumerate scenes or log player names.
    private string SessionSnapshot() {
        int local = 0, active = 0, mesh = 0, watch = 0;
        foreach (var peer in _playerData.Values) {
            if (_entityManager.Boss.CanWatch(peer)) watch++;
            if (!peer.IsInLocalScene) continue;
            local++;
            if (!peer.PlayerObject || !peer.PlayerObject.activeInHierarchy) continue;
            active++;
            if (peer.PlayerObject.TryGetComponent(out MeshRenderer renderer) && renderer.enabled) mesh++;
        }
        var udp = _netClient.UpdateManager;
        var applied = _packetManager.LastClientDispatch is int last
            ? System.Math.Max(0, unchecked(Environment.TickCount - last)) : -1;
        var seat = _sceneHostDetermined ? (int)_entityManager.LocalPeer : -1;
        var owner = !_sceneHostDetermined ? -1 : _entityManager.IsSceneHost ? 1 : 0;
        return FormattableString.Invariant(
            $" conn={_packetManager.ClientGeneration} inboundMs={_netClient.InboundAge} dispatchMs={applied} queued={ThreadUtil.PendingActions} tracked={udp.TrackedPackets} partial={udp.Segments?.Incomplete ?? 0}") +
            FormattableString.Invariant(
                $" host={(_saveManager.IsHostingServer ? 1 : 0)} self={seat} owner={owner} pending={_beforeBootstrap.Count} roster={_playerData.Count} local={local} active={active} mesh={mesh} watch={watch}");
    }

    #region Internal client-manager methods

    /// <summary>
    /// Initialize the client manager by initializing other classes and setting, hooking, or otherwise handling things
    /// that only need to be done once.
    /// </summary>
    public void Initialize(ServerManager serverManager) {
        _playerManager.Initialize();
        _mapManager.Initialize();
        
        _entityManager.Initialize();
        
        _saveManager.Initialize();
        
        CustomHooks.Initialize();
        
        RegisterCommands();
        
        ModHooks.FinishedLoadingModsHook += _addonManager.LoadAddons;
        
        serverManager.AuthorizeKey(_modSettings.AuthKey);
        _localServer = serverManager;

        // Register handlers for events from UI
        _uiManager.RequestClientConnectEvent += (address, port, username, autoConnect) => {
            CancelReconnect();
            _autoConnect = autoConnect;
            Connect(address, port, username);
        };
        _uiManager.RequestClientDisconnectEvent += Disconnect;
        _uiManager.RequestServerStartHostEvent += _ => {
            _saveManager.IsHostingServer = true;
            if (_uiManager.SelectedCampaign is {} campaign) {
                var progress = campaign.ReadProgress();
                var world = new Dictionary<ushort, byte[]>(progress.GlobalSaveData);
                // The local owner has no guest CurrentSave. Include shared access
                // from participant-only trial and troupe receipts on this path too.
                foreach (var name in progress.CampaignAccess())
                    if (!PlayerData.instance.unlockedBossScenes.Contains(name))
                        PlayerData.instance.unlockedBossScenes.Add(name);
                if (progress.PlayerSaveData.TryGetValue(_modSettings.AuthKey, out var local)) {
                    progress.ProjectDoors(world, local);
                    SaveManager.RestoreHostStatues(local);
                    _saveManager.RestoreOwnerMatch(campaign.PendingOwnerMatch, local);
                }
                Server.Save.ServerSaveData.RestoreWorld(world, name =>
                    campaign.Members.PlayerSaveData.Values.Any(member =>
                        member.PlayerDataEntries.Exists(entry => entry.Name == name && entry.Value is true)));
                Server.Save.ServerSaveData.ProjectBattleRetries(world, PlayerData.instance.GetBoolInternal,
                    SaveDataMapping.BattleCleared);
                SaveDataMapping.Instance.RemoveLegacyPersonalFields(world);
                // The local host loads a native save plus this overlay, never the guest's CurrentSave.
                if (local != null) Server.Save.ServerSaveData.ProjectGrubRewards(world, world, local);
                _saveManager.SetSaveWithData(new CurrentSave { SaveData = world });
                if (campaign.Members.PlayerSaveData.TryGetValue(_modSettings.AuthKey, out var character)) {
                    // Host bootstrap ignores player echoes. A legacy native
                    // image may contain a different Knight's event flags.
                    if (SaveDataMapping.PersonalEvents.Any(name => world.ContainsKey(SaveDataMapping.Instance.PlayerDataIndices[name]))) {
                        var personal = EncodeUtil.ConvertToServerSaveData(character);
                        Server.Save.ServerSaveData.RestorePersonalEvents(world, personal);
                        foreach (var name in SaveDataMapping.PersonalEvents) {
                            var index = SaveDataMapping.Instance.PlayerDataIndices[name];
                            if (world.ContainsKey(index))
                                PlayerData.instance.SetBoolInternal(name, Server.Save.ServerSaveData.IsSet(personal, index));
                        }
                    }
                    _saveManager.RestoreLocalNpcGrants(character);
                    // A local native image can run ahead of an uncommitted pickup. Restore its
                    // wallet from the same member record as the fixed-loot receipts.
                    if (campaign.Members.FixedLoot && character.PlayerDataEntries.Find(entry =>
                            entry.Name == nameof(PlayerData.geo))?.Value is int wallet) PlayerData.instance.geo = wallet;
                    if (campaign.Members.FixedLoot) {
                        // Native Poo 1 precedes the authoritative debit. A saved
                        // local image must not turn it into a paid claim on resume.
                        foreach (var job in NailEconomy.Divine) {
                            if (character.PlayerDataEntries.Find(entry => entry.Name == job.Held)?.Value is true)
                                PlayerData.instance.SetBoolInternal(job.Paid,
                                    character.PlayerDataEntries.Find(entry => entry.Name == job.Paid)?.Value is true);
                        }
                        foreach (var entry in character.PlayerDataEntries) {
                            if (!NailEconomy.IsField(entry.Name) && entry.Name != NpcGrant.Oro.Ability) continue;
                            if (entry.Value is int number) PlayerData.instance.SetIntInternal(entry.Name, number);
                            else if (entry.Value is bool flag) PlayerData.instance.SetBoolInternal(entry.Name, flag);
                        }
                    }
                }
            }
        };
        _uiManager.RequestServerStopHostEvent += () => {
            _saveManager.IsHostingServer = false;
        };

        UiManager.InternalChatBox.ChatInputEvent += OnChatInput;

        _netClient.ConnectFailedEvent += OnConnectFailed;

        // Register client connect and timeout handler
        _netClient.ConnectEvent += OnClientConnect;
        _netClient.TimeoutEvent += OnTimeout;
    }

    /// <summary>
    /// Register the hooks of the client manager and the internal instances.
    /// </summary>
    private void RegisterHooks() {
        // Have internal components register their hooks
        _playerManager.RegisterHooks();
        _animationManager.RegisterHooks();
        _mapManager.RegisterHooks();
        _pauseManager.RegisterHooks();
        _gamePatcher.RegisterHooks();
        _fsmPatcher.RegisterHooks(_fullSynchronisation);

        if (_fullSynchronisation) {
            _entityManager.RegisterHooks();
            _saveManager.RegisterHooks();
            PlayableHero.Register(_entityManager);
            MonoBehaviourUtil.Instance.OnUpdateEvent += CheckProgress;
        }
        
        // Register handlers for various things
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChange;
        CustomHooks.HeroControllerStartAction += OnHeroControllerStart;
        On.HeroController.Update += OnPlayerUpdate;
        
        CustomHooks.AfterEnterSceneHeroTransformed += OnEnterScene;
        if (_fullSynchronisation) {
            On.HeroController.AcceptInput += AcceptRoomInput;
            On.HeroController.IgnoreInput += IgnoreRoomInput;
            On.HeroController.IgnoreInputWithoutReset += IgnoreRoomInputWithoutReset;
        }
        
        // Register application quit handler
        ModHooks.ApplicationQuitHook += OnApplicationQuit;
    }

    /// <summary>
    /// Deregister the hooks of the client manager and the internal instances.
    /// </summary>
    private void DeregisterHooks() {
        // Have internal components deregister their hooks
        _playerManager.DeregisterHooks();
        _animationManager.DeregisterHooks();
        _mapManager.DeregisterHooks();
        _pauseManager.DeregisterHooks();
        _gamePatcher.DeregisterHooks();
        _fsmPatcher.DeregisterHooks(_fullSynchronisation);

        if (_fullSynchronisation) {
            _entityManager.DeregisterHooks();
            _saveManager.DeregisterHooks();
            PlayableHero.Clear();
            MonoBehaviourUtil.Instance.OnUpdateEvent -= CheckProgress;
        }
        
        // Deregister handlers for various things
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChange;
        CustomHooks.HeroControllerStartAction -= OnHeroControllerStart;
        On.HeroController.Update -= OnPlayerUpdate;
        
        CustomHooks.AfterEnterSceneHeroTransformed -= OnEnterScene;
        if (_fullSynchronisation) {
            On.HeroController.AcceptInput -= AcceptRoomInput;
            On.HeroController.IgnoreInput -= IgnoreRoomInput;
            On.HeroController.IgnoreInputWithoutReset -= IgnoreRoomInputWithoutReset;
        }
        
        // Deregister application quit handler
        ModHooks.ApplicationQuitHook -= OnApplicationQuit;
    }

    /// <summary>
    /// Register the default client commands.
    /// </summary>
    private void RegisterCommands() {
        _commandManager.RegisterCommand(new AddonCommand(_addonManager, _netClient));
    }

    /// <summary>
    /// Register the packet handlers.
    /// </summary>
    private void RegisterPacketHandlers() {
        _packetManager.RegisterClientUpdatePacketHandler<ServerClientDisconnect>(
            ClientUpdatePacketId.ServerClientDisconnect,
            OnDisconnect
        );
        _packetManager.RegisterClientUpdatePacketHandler<PlayerConnect>(
            ClientUpdatePacketId.PlayerConnect,
            OnPlayerConnect
        );
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerDisconnect>(
            ClientUpdatePacketId.PlayerDisconnect,
            OnPlayerDisconnect
        );
        _packetManager.RegisterClientUpdatePacketHandler<RoomPlayerEnter>(ClientUpdatePacketId.RoomPlayerEnter, OnPlayerEnterScene);
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerEnterScene>(
            ClientUpdatePacketId.PlayerEnterScene,
            OnPlayerEnterScene
        );
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerAlreadyInScene>(
            ClientUpdatePacketId.PlayerAlreadyInScene,
            OnPlayerAlreadyInScene
        );
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerLeaveScene>(
            ClientUpdatePacketId.PlayerLeaveScene,
            OnPlayerLeaveScene
        );
        _packetManager.RegisterClientUpdatePacketHandler<PlayerUpdate>(
            ClientUpdatePacketId.PlayerUpdate,
            OnPlayerUpdate
        );
        _packetManager.RegisterClientUpdatePacketHandler<PlayerMapUpdate>(
            ClientUpdatePacketId.PlayerMapUpdate,
            OnPlayerMapUpdate
        );
        _packetManager.RegisterClientUpdatePacketHandler<ServerSettingsUpdate>(
            ClientUpdatePacketId.ServerSettingsUpdated,
            OnServerSettingsUpdated
        );
        _packetManager.RegisterClientUpdatePacketHandler<ChatMessage>(
            ClientUpdatePacketId.ChatMessage,
            OnChatMessage
        );
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerSettingUpdate>(
            ClientUpdatePacketId.PlayerSetting,
            OnPlayerSettingUpdate
        );
        _packetManager.RegisterClientUpdatePacketHandler<GenericClientData>(
            ClientUpdatePacketId.PlayerDeath,
            OnPlayerDeath
        );

        // Register packet handlers related to full synchronisation
        if (_fullSynchronisation) {
            _packetManager.RegisterClientUpdatePacketHandler<EntitySpawn>(
                ClientUpdatePacketId.EntitySpawn,
                OnRoomData
            );
            _packetManager.RegisterClientUpdatePacketHandler<NailSoulTotal>(
                ClientUpdatePacketId.NailSoulTotal,
                total => _confirmedRemoteNails = System.Math.Max(_confirmedRemoteNails, total.Count)
            );
            _packetManager.RegisterClientUpdatePacketHandler<EntityUpdate>(
                ClientUpdatePacketId.EntityUpdate,
                OnRoomData
            );
            _packetManager.RegisterClientUpdatePacketHandler<ReliableEntityUpdate>(
                ClientUpdatePacketId.ReliableEntityUpdate,
                OnRoomData
            );
            _packetManager.RegisterClientUpdatePacketHandler<ShadeRoster>(ClientUpdatePacketId.ShadeRoster, OnRoomData);
            _packetManager.RegisterClientUpdatePacketHandler<OwnedArea>(ClientUpdatePacketId.OwnedArea, OnRoomData);
            _packetManager.RegisterClientUpdatePacketHandler<SpawnBaseline>(ClientUpdatePacketId.SpawnBaseline, OnRoomData);
            _packetManager.RegisterClientUpdatePacketHandler<SessionPopulation>(ClientUpdatePacketId.SessionPopulation, population => {
                var updates = _netClient.UpdateManager;
                if (updates.Population is not { } previous || population.Count <= 0 ||
                    population.Revision <= previous.Revision) return;
                updates.Population = population;
                if (previous.BossBonus != population.BossBonus && !_localServer.Hosting)
                    ServerSettingsChangedEvent?.Invoke(_serverSettings);
            });
            _packetManager.RegisterClientUpdatePacketHandler<VictoryRoster>(ClientUpdatePacketId.VictoryRoster, OnRoomData);
            _packetManager.RegisterClientUpdatePacketHandler<BossRoster>(ClientUpdatePacketId.BossRoster, OnRoomData);
            _packetManager.RegisterClientUpdatePacketHandler<EncounterProgress>(ClientUpdatePacketId.EncounterProgress, OnRoomData);
            _packetManager.RegisterClientUpdatePacketHandler<RoomBootstrap>(
                ClientUpdatePacketId.RoomBootstrap,
                OnPlayerAlreadyInScene
            );
            _packetManager.RegisterClientUpdatePacketHandler<SaveUpdate>(
                ClientUpdatePacketId.SaveUpdate,
                OnSaveUpdate
            );
        }
    }

    /// <summary>
    /// De-register packet handlers.
    /// </summary>
    private void DeregisterPacketHandlers() {
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.ServerClientDisconnect);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerConnect);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerDisconnect);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.RoomPlayerEnter);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerEnterScene);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerAlreadyInScene);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerLeaveScene);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerUpdate);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerMapUpdate);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.ServerSettingsUpdated);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.ChatMessage);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerSetting);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerDeath);

        if (_fullSynchronisation) {
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.EntitySpawn);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.NailSoulTotal);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.EntityUpdate);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.ReliableEntityUpdate);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.RoomBootstrap);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.ShadeRoster);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.OwnedArea);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.SessionPopulation);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.VictoryRoster);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.BossRoster);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.EncounterProgress);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.SpawnBaseline);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.SaveUpdate);
        }
    }

    /// <summary>
    /// Connect the client to the server with the given address, port and username.
    /// </summary>
    /// <param name="address">The address of the server.</param>
    /// <param name="port">The port of the server.</param>
    /// <param name="username">The username of the client.</param>
    private void Connect(string address, int port, string username) {
        ConnectWithCode(address, port, username,
            _uiManager.Steam?.Client != null ? null : _autoConnect ? _localServer.GameCode : _uiManager.TakeGameCode());
    }

    private void ConnectWithCode(string address, int port, string username, string code) {
        Logger.Info("Connecting client to server");

        // Stop existing client
        if (_netClient.IsConnected) {
            Logger.Info("Client was already connected, disconnecting first");
            Disconnect();
        }

        // Store username, so we know what to send the server if we are connected
        _username = username;
        _retryJoin = _autoConnect || string.IsNullOrEmpty(code) ? null :
            () => ConnectWithCode(address, port, username, code);

        // Connect the network client
        _netClient.Connect(
            address,
            port,
            username,
            _modSettings.AuthKey,
            _addonManager.GetNetworkedAddonData(),
            code,
            _uiManager.Steam?.Client,
            _retrying
        );
    }

    /// <inheritdoc />
    public void Disconnect() {
        if (_netClient.ConnectionStatus == ClientConnectionStatus.Connecting) {
            _netClient.UpdateManager.TraceSession("login-cancelled");
            _netClient.Disconnect();
            _autoConnect = false;
            _retryJoin = null;
            _uiManager.OnClientDisconnect();
        } else if (_netClient.IsConnected) {
            // Send the server that we are disconnecting
            Logger.Info("Sending PlayerDisconnect packet");
            _netClient.UpdateManager.TraceSession("leave-sent");
            _netClient.UpdateManager.SetPlayerDisconnect();

            InternalDisconnect();
        }
    }

    /// <summary>
    /// Internal logic for disconnecting from the server.
    /// </summary>
    private void InternalDisconnect() {
        _retryJoin = null;
        Logger.Info("Disconnecting from server");

        _autoConnect = false;
        SessionMenu.Host = null;
        CampaignCopy.Disconnect();
        SessionMenu.Steam = null;
        SessionMenu.Status = null;
        SessionMenu.Spectator = null;
        SessionMenu.UpdateInstalled(null);
        
        _netClient.Disconnect();
        ReleaseRoomInput();

        // Let the player manager know we disconnected
        _playerManager.OnDisconnect();

        // Clear the player data dictionary
        _playerData.Clear();
        _presence.Reset();

        _uiManager.OnClientDisconnect();

        _addonManager.ClearNetworkedAddonIds();

        // Check whether the game is in the pause menu and reset timescale to 0 in that case
        if (UIManager.instance.uiState.Equals(UIState.PAUSED)) {
            _pauseManager.SetTimeScale(0);
        }
        
        // Deregister the hooks and handlers
        DeregisterHooks();
        DeregisterPacketHandlers();

        try {
            DisconnectEvent?.Invoke();
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking Disconnect event:\n{e}");
        }
    }

    /// <summary>
    /// Callback method for when the connection to the server fails with a given result.
    /// </summary>
    /// <param name="result">The result of the failed connection.</param>
    private void OnConnectFailed(ConnectionFailedResult result) {
        if (_retrying) _netClient.UpdateManager.TraceSession(result.Reason switch {
            ConnectionFailedReason.TimedOut => "retry-timeout",
            ConnectionFailedReason.IOException or ConnectionFailedReason.SocketException => "retry-io",
            _ => "retry-rejected"
        });
        if (_retrying && _attempt < MaxReconnectAttempts &&
            result.Reason is ConnectionFailedReason.TimedOut or ConnectionFailedReason.IOException or
                ConnectionFailedReason.SocketException) {
            _retryAt = Time.realtimeSinceStartup + ReconnectDelay;
            return;
        }
        if (_retrying && _attempt == MaxReconnectAttempts) _uiManager.NotifyEnd("retryEnded");
        EndReconnect();
        _retryJoin = null;
        if (result is ConnectionFailedMessageResult rejection && rejection.Message == AdmissionProfile.Removed)
            _uiManager.NotifyRemoval();
        if (_autoConnect) {
            Logger.Info("[Support] host-login-failed");
            _autoConnect = false;
        }
        _uiManager.OnFailedConnect(result);

        if (result.Reason == ConnectionFailedReason.InvalidAddons) {
            // Inform the user of the correct addons that the server needs
            UiManager.InternalChatBox.AddMessage(UiManager.Label("requiredAddons"));

            // Keep track of addons that the client has that the server does not, by removing all addons
            // that the server reports to have
            var clientAddonData = _addonManager.GetNetworkedAddonData();
            var serverAddonData = ((ConnectionInvalidAddonsResult) result).AddonData;

            // First check for each of the addons that the server has, whether the client has them or not
            foreach (var addonData in serverAddonData) {
                var addonName = addonData.Identifier;
                var addonVersion = addonData.Version;
                var message = UiManager.Label("addonVersion", addonName, addonVersion);

                if (_addonManager.TryGetNetworkedAddon(addonName, addonVersion, out var addon)) {
                    if (addon is TogglableClientAddon { Disabled: true }) {
                        message += UiManager.Label("addonDisabled");
                    } else {
                        message += UiManager.Label("addonInstalled");
                    }
                } else {
                    message += UiManager.Label("addonMissing");
                }

                UiManager.InternalChatBox.AddMessage(message);

                clientAddonData.Remove(addonData);
            }

            // If the client has additional addons that the server does not, we list these as well
            if (clientAddonData.Count > 0) {
                UiManager.InternalChatBox.AddMessage(UiManager.Label("wrongAddons"));

                foreach (var addonData in clientAddonData) {
                    UiManager.InternalChatBox.AddMessage(UiManager.Label("addonVersion", addonData.Identifier, addonData.Version));
                }
            }
        }
    }

    private void CheckProgress() {
        CheckProgress(false);
        if (PlayableHero.Current is not { } playable || !_netClient.IsConnected ||
            _roomVisit == 0 || _netClient.UpdateManager.Room.Visit != _roomVisit ||
            !global::GameManager.instance.HasFinishedEnteringScene || global::GameManager.instance.IsInSceneTransition ||
            SceneUtil.IsNonGameplayScene(SceneUtil.GetCurrentSceneName())) return;
        // The playable character can deactivate the Knight and its Update hook.
        playable.Publish(_netClient.UpdateManager, _roomVisit, _entityManager.Shades);
        var body = PlayableHero.Body;
        if (!body) return;
        PublishPose(body.transform, true);
        _mapManager.PublishLocation();
    }

    private void CheckProgress(bool details) {
        var room = _netClient.UpdateManager.Room;
        _saveManager.Progress.Sample(room.Visit == _roomVisit && room.Lease != 0, details);
        if (_saveManager.Progress.Supported && _entityManager.Shades.Gifts.Login == 0) {
            var hero = room.Lease != 0 ? HeroController.instance : null;
            SessionMenu.UpdateInstalled(hero && !hero.cState.dead
                ? _entityManager.Shades.Gifts : null);
        }
    }

    /// <summary>
    /// Callback method for when chat is input by the local user.
    /// </summary>
    /// <param name="message">The message that was submitted by the user.</param>
    private void OnChatInput(string message) {
        if (_fullSynchronisation && message.Equals("/desync", StringComparison.OrdinalIgnoreCase)) {
            CheckProgress(true);
            return;
        }
        if (_commandManager.ProcessCommand(message)) {
            Logger.Debug("Chat input was processed as command");
            return;
        }

        if (!_netClient.IsConnected) {
            return;
        }

        _netClient.UpdateManager.SetChatMessage(message);
    }

    /// <summary>
    /// Callback method for when the net client establishes a connection with a server.
    /// </summary>
    /// <param name="serverInfo">The server info received from the server.</param>
    private void OnClientConnect(ServerInfo serverInfo) {
        if (!_autoConnect && serverInfo.FullSynchronisation && !Hkmp.Game.Server.Save.CampaignFiles.EnterGuest()) {
            // Never reset PlayerData in an occupied campaign slot.
            _netClient.UpdateManager.TraceSession("profile-busy");
            _netClient.UpdateManager.SetPlayerDisconnect();
            _netClient.Disconnect();
            OnConnectFailed(new ConnectionFailedMessageResult {
                Reason = ConnectionFailedReason.Other, Message = UiManager.Label("retryEnded")
            });
            return;
        }
        _uiManager.OnSuccessfulConnect();
        _netClient.UpdateManager.TraceSession(_retrying ? "rejoined" : _saveManager.IsHostingServer ? "open-host" : "open-guest");
        var legacyHost = _modSettings.AutoCheckUpdates && PeerRelease.LegacyHost(serverInfo, _autoConnect, _retrying);
        EndReconnect();
        Logger.Info("Received server info from server");

        // Update the locally stored server settings
        _serverSettings.SetAllProperties(serverInfo.ServerSettingsUpdate.ServerSettings);
        // Note whether full synchronisation is enabled
        _fullSynchronisation = serverInfo.FullSynchronisation;
        byte[] character = null;
        if (_fullSynchronisation) serverInfo.CurrentSave.SaveData.Remove(Server.Save.CharacterRecord.Index, out character);
        _entityManager.Shades.CharacterEnabled = character != null;
        if (_fullSynchronisation && serverInfo.CurrentSave.SaveData.Remove(Server.Save.CampaignFiles.CharacterSlot, out var slot)
            && slot?.Length == 16 && !_autoConnect)
            Server.Save.CampaignFiles.SetGuestCharacterCampaign(new Guid(slot), character);
        if (_fullSynchronisation && serverInfo.CurrentSave.SaveData.Remove(PeerRelease.Index, out var peerBuild))
            UpdateClient.ObservePeer(peerBuild);
        _netClient.UpdateManager.BeginConnection();
        _netClient.UpdateManager.VictoryRevival = _fullSynchronisation && serverInfo.VictoryRevival;
        _netClient.UpdateManager.HornetAdmission = _fullSynchronisation && serverInfo.HornetAdmission;
        _netClient.UpdateManager.DetachedFlight = _fullSynchronisation && serverInfo.DetachedFlight;
        _netClient.UpdateManager.Population = serverInfo.Population;
        ServerSettingsChangedEvent?.Invoke(_serverSettings);
        _netClient.UpdateManager.BossRetry = _fullSynchronisation && serverInfo.BossRetry;
        _netClient.UpdateManager.BossTargeting = _fullSynchronisation && serverInfo.BossTargeting;
        _netClient.UpdateManager.BossParticipants = _fullSynchronisation && serverInfo.BossParticipants;
        _confirmedRemoteNails = 0;
        _appliedRemoteNails = 0;
        _areaReceipts.Clear();
        OwnedSpellEmissions.ClearRoom();
        _beforeBootstrap.Clear();
        _sceneHostDetermined = false;
        _netClient.UpdateManager.Room = default;
        _netClient.UpdateManager.SpawnLives = new();
        Logger.Info($"[Seamless Phase0] negotiatedFullSync={_fullSynchronisation}");

        _saveManager.ResetLastPlayerData(_fullSynchronisation ? serverInfo.CurrentSave.SaveData : null);
        _saveManager.AwaitingAdmission = _fullSynchronisation && serverInfo.FixedLoot &&
            !_autoConnect && serverInfo.CurrentSave.NewForPlayer;
        _saveManager.Doors.Load(_fullSynchronisation && serverInfo.FixedLoot, serverInfo.CurrentSave.SaveData, _username);
        _entityManager.Shades.Loot.Load(_fullSynchronisation && serverInfo.FixedLoot && _netClient.ShadeRecovery,
            serverInfo.CurrentSave.SaveData);
        _entityManager.Shades.Purchase.Load(_fullSynchronisation && _netClient.ShadeRecovery, serverInfo.CurrentSave.SaveData);

        _entityManager.Shades.Gifts.Load(_saveManager.Doors.Enabled, serverInfo.CurrentSave.SaveData);
        _entityManager.Boss.LoadReturn(serverInfo.CurrentSave, _entityManager.Shades.Gifts.Login);
        SessionMenu.Steam = _uiManager.Steam;
        if (_autoConnect) {
            SessionMenu.Host = _localServer;
            if (_entityManager.Shades.Gifts.Login == 0) SessionMenu.UpdateInstalled(_entityManager.Shades.Gifts);
        }
        _saveManager.Essence = AbsentEssence.Load(_netClient, _entityManager.Shades.Gifts.Login, serverInfo.CurrentSave.SaveData);
        if (serverInfo.CurrentSave.SaveData.Remove(GodhomeDoor.Index, out var door))
            _saveManager.Challenges.Connect(_entityManager.Shades.Gifts.Login, door);
        if (serverInfo.CurrentSave.SaveData.Remove(RoomFrame.Index, out var view) && view is [1])
            _saveManager.Progress.Bind(_netClient, _entityManager, _serverSettings);
        if (serverInfo.CurrentSave.SaveData.Remove(StoryBallot.Index, out var vote) && vote is [1])
            _entityManager.Decisions.Connect(_entityManager.Shades.Gifts.Login, _username);
        SessionMenu.Status = _saveManager.Progress;
        SessionMenu.Spectator = _fullSynchronisation ? _entityManager.Boss : null;
        _saveManager.PersonalJournal = serverInfo.CurrentSave.SaveData.Remove(SaveUpdate.PersonalJournal);
        if (serverInfo.CurrentSave.SaveData.Remove(Finale.Offer))
            _saveManager.Cutscenes.Connect(_entityManager.Shades.Gifts.Login);

        // Register hooks and packet handlers before we load into the game
        RegisterHooks();
        RegisterPacketHandlers();

        // Relay the addon order from the server info to the addon manager
        _addonManager.UpdateNetworkedAddonOrder(serverInfo.AddonOrder);

        // rc.30 accepts only ordinary room chat from a guest. Keep the sender
        // attribution, explicitly mark the automatic line and never send a URL.
        if (legacyHost)
            _netClient.UpdateManager.SetChatMessage(UiManager.Label("legacyPeerBuild", PeerRelease.Local));

        if (_autoConnect) {
            _uiManager.EnterHostedCampaign();
        } else {
            if (_fullSynchronisation) {
                // This was not an auto-connect and full synchronisation is enabled, so we set save data.
                // Otherwise, with hosting we already have the save data, or with no full synchronisation, we don't
                // need it.
                _saveManager.SetSaveWithData(serverInfo.CurrentSave);
                _netClient.TraceLifecycle("guest-loaded");
                _uiManager.EnterGameFromMultiplayerMenu(serverInfo.CurrentSave.NewForPlayer);
            } else {
                // This was not an auto-connect and full synchronisation is disabled, so we need to prompt the user
                // with a local save file that they want to use
                _uiManager.OpenSaveSlotSelection(saveSelected => {
                    // If this callback executes, but we have not selected a save (by pressing the back button on the
                    // save selection screen, we need to disconnect from the server again, because we are not entering
                    // the world
                    if (saveSelected) {
                        return;
                    }

                    Disconnect();
                });
            }
        }

        // Fill the player data dictionary with the info from the packet
        foreach (var (id, username) in serverInfo.PlayerInfo) {
            _playerData[id] = new ClientPlayerData(id, username);
        }
        
        // Add the username to the player if we are in-game already
        if (HeroController.instance && HeroController.instance.gameObject) {
            _playerManager.AddNameToPlayer(
                HeroController.instance.gameObject,
                _username,
                _playerManager.LocalPlayerTeam
            );
        }

        try {
            ConnectEvent?.Invoke();
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking Connect event:\n{e}");
        }
    }
    
    /// <summary>
    /// Callback method for when the HeroController is started so we can add the username to the player object.
    /// </summary>
    private void OnHeroControllerStart() {
        Logger.Debug($"OnHeroControllerStart called, netclient connected: {_netClient.IsConnected}");
        
        if (_netClient.IsConnected) {
            _playerManager.AddNameToPlayer(
                HeroController.instance.gameObject, 
                _username,
                _playerManager.LocalPlayerTeam
            );
        }
    }

    /// <summary>
    /// Callback method for when we receive a server disconnect.
    /// </summary>
    private void OnDisconnect(ServerClientDisconnect disconnect) {
        _netClient.UpdateManager.TraceSession("server-close");
        Logger.Info($"Received ServerClientDisconnect, reason: {disconnect.Reason}");

        if (disconnect.Reason == DisconnectReason.Banned) {
            _uiManager.NotifyEnd("banned");
        } else if (disconnect.Reason == DisconnectReason.Kicked) {
            if (_uiManager.Steam?.Client != null) Hkmp.Networking.Transport.SteamSession.Trace("kicked");
            _uiManager.NotifyRemoval();
        } else if (disconnect.Reason == DisconnectReason.Shutdown) {
            _uiManager.NotifyEnd("hostClosed");
        }
        
        // The server initiated this close. Do not echo another departure.
        InternalDisconnect();
        _uiManager.ReturnToMainMenuFromGame();
    }

    /// <summary>
    /// Callback method for when a player connects to the server.
    /// </summary>
    /// <param name="playerConnect">The PlayerConnect packet data.</param>
    private void OnPlayerConnect(PlayerConnect playerConnect) {
        Logger.Info($"Received PlayerConnect data for ID: {playerConnect.Id}");

        // Initial roster delivery may have already created the visible Knight.
        if (!_playerData.TryGetValue(playerConnect.Id, out var playerData)) {
            playerData = new ClientPlayerData(playerConnect.Id, playerConnect.Username);
            _playerData[playerConnect.Id] = playerData;
        }

        UiManager.InternalChatBox.AddMessage(UiManager.Label("joined", playerConnect.Username));

        try {
            PlayerConnectEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking PlayerConnect event:\n{e}");
        }
    }

    /// <summary>
    /// Callback method for when a player disconnects from the server.
    /// </summary>
    /// <param name="playerDisconnect">The ClientPlayerDisconnect packet data.</param>
    private void OnPlayerDisconnect(ClientPlayerDisconnect playerDisconnect) {
        var id = playerDisconnect.Id;
        if (_fullSynchronisation) _presence.Leave(id, playerDisconnect.SourceFrame);
        _netClient.UpdateManager.TraceSession(playerDisconnect.TimedOut ? "lost-notice" : "left-notice", id);
        var username = playerDisconnect.Username;

        Logger.Info($"Received PlayerDisconnect data for ID: {id}, timed out: {playerDisconnect.TimedOut}");

        // Instruct the player manager to recycle the player object
        _playerManager.RecyclePlayer(id);

        // Destroy map icon
        _mapManager.RemoveEntryForPlayer(id);
        ObservationClient.Instance?.Partners.Forget(id);

        // Store a reference of the player data before removing it to pass to the API event
        _playerData.TryGetValue(id, out var playerData);

        // Clear the player from the player data mapping
        _playerData.Remove(id);
        _entityManager.ForgetParticipant(id);
        OwnedSpellEmissions.ForgetCaster(id);

        if (playerDisconnect.TimedOut) {
            UiManager.InternalChatBox.AddMessage(UiManager.Label("lostPeer", username));
        } else {
            UiManager.InternalChatBox.AddMessage(UiManager.Label("left", username));
        }

        try {
            PlayerDisconnectEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking PlayerDisconnect event:\n{e}");
        }
    }

    /// <summary>
    /// Callback method for when we receive that a player is already in the scene we are entering.
    /// </summary>
    /// <param name="alreadyInScene">The ClientPlayerAlreadyInScene packet data.</param>
    private void OnPlayerAlreadyInScene(ClientPlayerAlreadyInScene alreadyInScene) {
        var bootstrap = alreadyInScene as RoomBootstrap;
        if (_fullSynchronisation && (bootstrap == null || bootstrap.Room.Visit != _roomVisit ||
            bootstrap.Room.Lease <= _netClient.UpdateManager.Room.Lease)) {
            return;
        }
        var initial = !_sceneHostDetermined;
        if (bootstrap != null) {
            _entityManager.LocalPeer = bootstrap.Recipient;
            _arenaRetryLease = bootstrap.Encounter?.RetryLease ?? 0;
            var retry = !initial && bootstrap.Encounter != null &&
                bootstrap.Encounter.RetryLease > _netClient.UpdateManager.Room.Lease;
            if (retry) _netClient.UpdateManager.ResetArenaParticipation();
            _netClient.UpdateManager.AcceptBootstrap(bootstrap.Room);
            _saveManager.AwaitingAdmission = false;
            _netClient.UpdateManager.Room = bootstrap.Room;
            if (initial) _saveManager.Challenges.InspectWhenReady();
            _entityManager.DiscardPendingUpdates();
            if (retry) _entityManager.RetryArena(bootstrap.Encounter, bootstrap.SceneHost);
            _entityManager.ApplySpawns(bootstrap.Spawns, initial);
            Logger.Info($"[Seamless Phase1] bootstrap visit={bootstrap.Room.Visit}; generation={bootstrap.Room.Generation}; " +
                        $"lease={bootstrap.Room.Lease}; host={bootstrap.SceneHost}; transfer={bootstrap.Transfer}; pending={_beforeBootstrap.Count}");
        }
        Logger.Info("Received AlreadyInScene packet");

        if (initial && bootstrap != null) _presence.Begin(bootstrap);
        if (bootstrap != null && _lastScene == "Abyss_10")
            _netClient.UpdateManager.TraceSession("dish-baseline", bootstrap.Recipient, bootstrap.Room,
                alreadyInScene.PlayerEnterSceneList.Count);
        foreach (var playerEnterScene in alreadyInScene.PlayerEnterSceneList) {
            Logger.Info($"Updating already in scene player with ID: {playerEnterScene.Id}");
            if (initial || bootstrap?.Transfer == true && playerEnterScene is RoomPlayerEnter) {
                OnPlayerEnterScene(playerEnterScene);
            }
        }

        if (_fullSynchronisation) {
            if (alreadyInScene.SceneHost && !bootstrap.Transfer) {
                // Notify the entity manager that we are scene host
                _entityManager.InitializeSceneHost();
            } else if (initial || bootstrap.Transfer && !bootstrap.SceneHost && _entityManager.IsSceneHost) {
                // Notify the entity manager that we are scene client (non-host)
                _entityManager.InitializeSceneClient();
            }

            foreach (var entitySpawn in alreadyInScene.EntitySpawnList) {
                Logger.Info(
                    $"Updating already in scene spawned entity with ID: {entitySpawn.Id}, types: {entitySpawn.SpawningType}, {entitySpawn.SpawnedType}");
                _entityManager.SpawnEntity(entitySpawn.Id, entitySpawn.SpawningType, entitySpawn.SpawnedType, entitySpawn.ArenaMember);
            }

            foreach (var entityUpdate in alreadyInScene.EntityUpdateList) {
                Logger.Info($"Updating already in scene entity with ID: {entityUpdate.Id}");
                _entityManager.HandleEntityUpdate(entityUpdate, true);
            }

            foreach (var entityUpdate in alreadyInScene.ReliableEntityUpdateList) {
                Logger.Info($"Updating already in scene reliable entity data with ID: {entityUpdate.Id}");
                _entityManager.HandleReliableEntityUpdate(entityUpdate, true);
            }

            // Whether there were players in the scene or not, we have now determined whether
            // we are the scene host
            _entityManager.Boss.Confirm(bootstrap.Encounter, !initial && bootstrap.Transfer);
            if (_netClient.UpdateManager.BossRetry && BossRoster.SupportsAdmission(_lastScene)) _entityManager.Boss.Observe(bootstrap.Encounter, initial && !bootstrap.SceneHost);
            _entityManager.Arena?.Bootstrap(bootstrap.Encounter, initial, bootstrap.SceneHost);
            if (bootstrap.Transfer && bootstrap.SceneHost && !_entityManager.IsSceneHost) {
                _entityManager.BecomeSceneHost();
            }
            _sceneHostDetermined = true;
            foreach (var pending in _beforeBootstrap) {
                if (AppliesToRoom(pending, bootstrap.Room)) {
                    ApplyRoomData(pending, initial && _netClient.UpdateManager.BossParticipants && BossRoster.Supports(_lastScene));
                }
            }
            _beforeBootstrap.RemoveAll(data => data.Room.Lease <= bootstrap.Room.Lease);
            _entityManager.Arena?.FinishBootstrap();
            if (initial) _entityManager.Boss.Resume(_lastScene, bootstrap.Encounter);
            ReleaseRoomInput();
            if (initial) _saveManager.Challenges.FinishVisit();
            if (initial && _lastScene == "Abyss_10") _netClient.UpdateManager.TracePlay("dish-ready");
        }
    }

    /// <summary>
    /// Callback method for when another player enters our scene.
    /// </summary>
    /// <param name="enterSceneData">The ClientPlayerEnterScene packet data.</param>
    private void OnPlayerEnterScene(ClientPlayerEnterScene enterSceneData) {
        if (enterSceneData is RoomPlayerEnter arrival && !_presence.Enter(arrival)) return;
        // Read ID from player data
        var id = enterSceneData.Id;

        Logger.Info($"Player {id} entered scene");

        if (!_playerData.TryGetValue(id, out var playerData)) {
            playerData = new ClientPlayerData(id, enterSceneData.Username);
            _playerData[id] = playerData;
        } else if (enterSceneData is RoomPlayerEnter member && playerData.IsInLocalScene &&
                   playerData.RoomVisit >= member.Visit) {
            // Live entry and a transfer baseline can describe the same avatar.
            return;
        }

        playerData.RoomVisit = (enterSceneData as RoomPlayerEnter)?.Visit ?? 0;
        playerData.IsInLocalScene = true;
        playerData.IsDead = false;

        _playerManager.SpawnPlayer(
            playerData,
            enterSceneData.Username,
            enterSceneData.Position,
            enterSceneData.Scale,
            enterSceneData.Team,
            enterSceneData.SkinId
        );
        _animationManager.UpdatePlayerAnimation(id, enterSceneData.AnimationClipId, 0);
        if (_lastScene == "Abyss_10")
            _netClient.UpdateManager.TraceSession("dish-avatar", id, _netClient.UpdateManager.Room);

        try {
            PlayerEnterSceneEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking PlayerEnterScene event:\n{e}");
        }
    }

    /// <summary>
    /// Callback method for when a player leaves our scene.
    /// </summary>
    /// <param name="data">The client player leave scene packet data.</param>
    private void OnPlayerLeaveScene(ClientPlayerLeaveScene data) {
        var id = data.Id;

        Logger.Info($"Player {id} left scene");

        if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != data.SceneName) {
            Logger.Info($"Player is leaving other scene than we are currently in ({data.SceneName}), ignoring");
            return;
        }

        if (_fullSynchronisation && !_presence.Leave(id, data.SourceFrame)) return;
        if (_lastScene == "Abyss_10")
            _netClient.UpdateManager.TraceSession("dish-leave", id, _netClient.UpdateManager.Room);
        if (!_playerData.TryGetValue(id, out var playerData) || !playerData.IsInLocalScene) return;

        // Recycle corresponding player
        _playerManager.RecyclePlayer(id);

        playerData.IsInLocalScene = false;
        _entityManager.ForgetParticipant(id);
        OwnedSpellEmissions.ForgetCaster(id);
        foreach (Transform child in playerData.PlayerObject.transform) {
            foreach (Transform grandChild in child) {
                Object.Destroy(grandChild.gameObject);
            }
        }

        try {
            PlayerLeaveSceneEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking PlayerLeaveScene event:\n{e}");
        }
    }

    /// <summary>
    /// Callback method for when a player update is received.
    /// </summary>
    /// <param name="playerUpdate">The PlayerUpdate packet data.</param>
    private void OnPlayerUpdate(PlayerUpdate playerUpdate) {
        // Update the values of the player objects in the packet
        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.Position)) {
            if (_playerManager.UpdatePosition(playerUpdate.Id, playerUpdate.Position, playerUpdate.RidingLift,
                    _netClient.UpdateManager.Timing?.Delivery.Uneven == true))
                _netClient.UpdateManager.MotionApplied(playerUpdate);
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.Scale)) {
            _playerManager.UpdateScale(playerUpdate.Id, playerUpdate.Scale);
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.MapPosition)) {
            _mapManager.UpdatePlayerIcon(playerUpdate.Id, playerUpdate.MapPosition);
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.Animation)) {
            _playerData.TryGetValue(playerUpdate.Id, out var player);
            foreach (var animationInfo in playerUpdate.AnimationInfos) {
                _animationManager.OnPlayerAnimationUpdate(
                    playerUpdate.Id,
                    animationInfo.ClipId,
                    animationInfo.Frame,
                    animationInfo.EffectInfo,
                    player
                );
            }
        }
    }

    /// <summary>
    /// Callback method for when a player's map icon updates.
    /// </summary>
    /// <param name="playerMapUpdate">The PlayerMapUpdate packet data.</param>
    private void OnPlayerMapUpdate(PlayerMapUpdate playerMapUpdate) {
        _mapManager.UpdatePlayerHasIcon(playerMapUpdate.Id, playerMapUpdate.HasIcon);
    }
    
    private readonly HashSet<uint> _areaReceipts = new();
    private uint _arenaRetryLease;

    private static bool AppliesToRoom(IRoomData data, RoomStamp current) =>
        data.Room == current || (data is OwnedArea && data.Room.Visit == current.Visit &&
            data.Room.Generation == current.Generation && data.Room.Lease <= current.Lease);

    private void OnRoomData(IRoomData data) {
        if (data.Room.Visit != _roomVisit || data.Room.Lease == 0) {
            return;
        }
        var current = _netClient.UpdateManager.Room;
        if (AppliesToRoom(data, current) && _sceneHostDetermined) {
            ApplyRoomData(data);
        } else if (data.Room.Lease > current.Lease) {
            // The reliable bootstrap can be overtaken by its own live stream.
            _beforeBootstrap.Add(data);
        }
    }

    private void ApplyRoomData(IRoomData data, bool loadingHistory = false) {
        switch (data) {
            case ShadeRoster shades:
                _entityManager.ApplyShades(shades);
                break;
            case OwnedArea area:
                if (area.Room.Lease < _arenaRetryLease) break;
                if (!_areaReceipts.Add(area.Receipt)) break;
                if (area.Kind == AreaKind.CombatAnimation) {
                    _animationManager.PlayEffect(area.Owner, area.Clip, new[] { area.Modified }, area);
                } else if (area.Kind == AreaKind.Thorns) {
                    _animationManager.PlayOwnedThorns(area.Owner);
                } else if (area.Kind is AreaKind.CycloneStart or AreaKind.CycloneEnd) {
                    if (_playerData.TryGetValue(area.Owner, out var knight) && area.Activation > knight.LastCycloneActivation) {
                        knight.LastCycloneActivation = area.Activation;
                        if (knight.IsInLocalScene && knight.PlayerObject)
                            _animationManager.ApplyCyclone(knight.PlayerObject, area);
                    }
                } else if (area.Kind is AreaKind.GreatStart or AreaKind.GreatEnd) {
                    if (_playerData.TryGetValue(area.Owner, out var knight) && area.Activation > knight.LastGreatSlashActivation) {
                        knight.LastGreatSlashActivation = area.Activation;
                        if (knight.IsInLocalScene && knight.PlayerObject)
                            _animationManager.ApplyGreatSlash(knight, area);
                    }
                } else if (area.Kind is AreaKind.DungTrail or AreaKind.DungTrailEnd) {
                    _playerData.TryGetValue(area.Owner, out var caster);
                    Animation.Effects.DungTrail.Apply(area, caster);
                } else OwnedContacts.Apply(area);
                break;
            case SpawnBaseline spawns:
                _entityManager.ApplySpawns(spawns, false);
                break;
            case BossRoster roster:
                if (_entityManager.Boss.Apply(roster) && roster is VictoryRoster victory) {
                    foreach (var (id, visit) in victory.Fallen)
                        if (_playerData.TryGetValue(id, out var knight) && knight.RoomVisit == visit && !knight.IsDead)
                            OnPlayerDeath(new GenericClientData { Id = id });
                    foreach (var (id, visit) in victory.Revived)
                        if (_playerData.TryGetValue(id, out var knight) && knight.RoomVisit == visit &&
                            knight.PlayerObject && knight.VictoryVisit != visit) {
                            knight.VictoryVisit = visit;
                            knight.IsDead = false;
                            knight.PlayerObject.SetActive(true);
                        }
                }
                break;
            case EncounterProgress { State: SaveDataMapping.Miner } mine:
                if (!loadingHistory && _lastScene == SaveDataMapping.MineEntrance)
                    _playerManager.MinerVisitors = mine.Members;
                break;
            case EncounterProgress { State: SaveDataMapping.PrayerSlug } prayer:
                if (!loadingHistory && _lastScene == SaveDataMapping.PrayerRoom)
                    _entityManager.WitnessMaggots(prayer.Retired);
                break;
            case EncounterProgress { State: SaveDataMapping.GladeAlarm }:
                if (!loadingHistory && _lastScene == SaveDataMapping.Glade)
                    _entityManager.PresentGlade(true);
                break;
            case EncounterProgress encounter:
                _entityManager.Boss.Confirm(encounter, !loadingHistory);
                if (_netClient.UpdateManager.BossRetry && BossRoster.SupportsAdmission(_lastScene)) _entityManager.Boss.Observe(encounter);
                _entityManager.Arena?.Receive(encounter);
                break;
            case EntitySpawn spawn:
                _entityManager.SpawnEntity(spawn.Id, spawn.SpawningType, spawn.SpawnedType, spawn.ArenaMember);
                break;
            case EntityUpdate motion:
                _entityManager.HandleEntityUpdate(motion);
                break;
            case ReliableEntityUpdate state:
                _entityManager.HandleReliableEntityUpdate(state, loadingHistory: loadingHistory);
                break;
        }
        _netClient.UpdateManager.RoomApplied();
    }

    /// <summary>
    /// Callback method for when the server settings are updated by the server.
    /// </summary>
    /// <param name="update">The <see cref="ServerSettingsUpdate"/> packet data.</param>
    private void OnServerSettingsUpdated(ServerSettingsUpdate update) {
        var displayNamesChanged = false;
        var teamsChanged = false;
        var allowSkinsChanged = false;

        var newServerSettings = update.ServerSettings;

        var mapChanged = _serverSettings.MapVisibility != newServerSettings.MapVisibility;
        if (mapChanged) {
            var message = UiManager.Label("serverOption", UiManager.Label("mapPlayers"),
                UiManager.MapVisibilityLabel(newServerSettings.MapVisibility));
            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Check whether the display names setting changed
        if (_serverSettings.DisplayNames != newServerSettings.DisplayNames) {
            displayNamesChanged = true;

            var message = UiManager.Label("serverOption", UiManager.Label("settings.DisplayNames"),
                UiManager.Switch(newServerSettings.DisplayNames));

            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Check whether the teams enabled setting changed
        if (_serverSettings.TeamsEnabled != newServerSettings.TeamsEnabled) {
            teamsChanged = true;

            var message = UiManager.Label("serverOption", UiManager.Label("settings.TeamsEnabled"),
                UiManager.Switch(newServerSettings.TeamsEnabled));

            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Check whether allow skins setting changed
        if (_serverSettings.AllowSkins != newServerSettings.AllowSkins) {
            allowSkinsChanged = true;

            var message = UiManager.Label("serverOption", UiManager.Label("settings.AllowSkins"),
                UiManager.Switch(newServerSettings.AllowSkins));

            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Update the settings so callbacks can read updated values
        _serverSettings.SetAllProperties(newServerSettings);
        // Call the event that the settings were updated
        ServerSettingsChangedEvent?.Invoke(newServerSettings);

        if (displayNamesChanged) _playerManager.OnDisplayNamesChanged();

        if (mapChanged && _serverSettings.MapVisibility == 0) _mapManager.RemoveAllIcons();

        // If the teams setting changed, we invoke the registered event handler if they exist
        if (teamsChanged) {
            // If the team setting was disabled, we reset all teams and call the event
            if (!_serverSettings.TeamsEnabled) {
                _playerManager.ResetAllTeams();
                
                TeamChangedEvent?.Invoke(Team.None);
            }

        }

        // If the allow skins setting changed, and it is no longer allowed, we reset all existing skins and call the
        // event
        if (allowSkinsChanged && !_serverSettings.AllowSkins) {
            _playerManager.ResetAllPlayerSkins();
            
            SkinChangedEvent?.Invoke(0);
        }
    }

    /// <summary>
    /// Callback method for when the Unity scene changes.
    /// </summary>
    /// <param name="oldScene">The old scene instance.</param>
    /// <param name="newScene">The new scene instance.</param>
    private void OnSceneChange(Scene oldScene, Scene newScene) {
        Logger.Info($"Scene changed from {oldScene.name} to {newScene.name}");
        Logger.Debug($"  Current scene: {UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}");

        _pendingRoomInput = null;

        // Always recycle existing players, because we changed scenes
        _presence.Reset();
        _playerManager.RecycleAllPlayers();

        // For each known player set that they are not in our scene anymore
        foreach (var playerData in _playerData.Values) {
            playerData.IsInLocalScene = false;
        }

        // If we are not connected, there is nothing to send to
        if (!_netClient.IsConnected) {
            return;
        }

        // Reset the status of whether we determined the scene host or not
        if (newScene.name == "Abyss_10") _netClient.UpdateManager.TraceSession("dish-loaded");
        if (oldScene.name == "Abyss_10") _netClient.UpdateManager.TraceSession("dish-exit");
        _netClient.UpdateManager.ClearSample();
        _areaReceipts.Clear();
        OwnedSpellEmissions.ClearRoom();
        _sceneHostDetermined = false;
        _beforeBootstrap.Clear();
        _netClient.UpdateManager.Room = default;
        _netClient.UpdateManager.SpawnLives = new();

        // If the old scene is a gameplay scene, we need to notify the server that we left
        if (!SceneUtil.IsNonGameplayScene(oldScene.name) && oldScene.name == _lastScene) {
            Logger.Debug("Left scene, sending to server");
            if (_fullSynchronisation) {
                _netClient.UpdateManager.SetEnterSceneData("", Vector2.Zero, false, 0, checked(++_roomVisit));
            } else {
                _netClient.UpdateManager.SetLeftScene(oldScene.name);
            }
        }
    }

    /// <summary>
    /// Callback method on the HeroController#Update method.
    /// </summary>
    /// <param name="orig">The original method.</param>
    /// <param name="self">The HeroController instance.</param>
    private void OnPlayerUpdate(On.HeroController.orig_Update orig, HeroController self) {
        // Make sure the original method executes
        orig(self);

        // Ignore player position updates on non-gameplay scenes
        var currentSceneName = SceneUtil.GetCurrentSceneName();
        if (SceneUtil.IsNonGameplayScene(currentSceneName)) {
            return;
        }

        // If we are not connected, there is nothing to send to
        if (!_netClient.IsConnected) {
            return;
        }

        if (_appliedRemoteNails < _confirmedRemoteNails && global::GameManager.instance.HasFinishedEnteringScene) {
            ApplyConfirmedNailSoul(self);
        }

        if (!PlayableHero.Body) PublishPose(self.transform, self.cState.onGround);
    }

    private void PublishPose(Transform heroTransform, bool mayRide) {
        var newPosition = heroTransform.position;
        // Adapted from HKMultiplayerMOD PlayerSync.SendLocalState (MIT, 904ccf0).
        // Native HeroPlatformStick can detach at a stop without a position change.
        var parent = heroTransform.parent;
        var ridingLift = mayRide && parent && parent.TryGetComponent<RuinsLift>(out _);
        // A lost final position leaves a stopped Knight at the wrong location.
        // Reuse the facing refresh, including lift detachment. Turns in between
        // must not postpone the next correction.
        var now = Time.unscaledTime;
        var refresh = _playerData.Count != 0 && now >= _nextPoseRefresh;
        if (refresh) {
            _nextPoseRefresh = now + .5f;
        }

        if (refresh || newPosition != _lastPosition || ridingLift != _lastRidingLift) {
            _lastPosition = newPosition;
            _lastRidingLift = ridingLift;
            _netClient.UpdateManager.UpdatePlayerPosition(new Vector2(newPosition.x, newPosition.y), ridingLift);
        }

        var newScale = heroTransform.localScale;
        // Adapted from HKMultiplayerMOD PlayerSync.SendLocalState (MIT, f982e76b).
        // A missed turn otherwise survives every subsequent position-only update.
        if (refresh || newScale != _lastScale) {
            _netClient.UpdateManager.UpdatePlayerScale(newScale.x > 0);
            _lastScale = newScale;
        }
    }

    // A late or repeated total never replays a previous gain. Use this Knight's current native
    // charm and reserve calculation once per confirmed contact, including when the orb is full.
    private void ApplyConfirmedNailSoul(HeroController hero) {
        var data = PlayerData.instance;
        if (data == null) return;
        var before = data.MPCharge + data.MPReserve;
        _appliedRemoteNails++;
        hero.SoulGain();
        if (TraceNailSoul) Logger.Info($"[Seamless Phase1] nailCredit applied={_appliedRemoteNails}; " +
            $"confirmed={_confirmedRemoteNails}; before={before}; after={data.MPCharge + data.MPReserve}");
    }

    /// <summary>
    /// Callback method for the local player enters a scene. Used to network to the server that a scene is entered.
    /// </summary>
    private void OnEnterScene() {
        var sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;

        Logger.Debug($"OnEnterScene, scene: {sceneName}");

        _lastScene = sceneName;

        // Set some default values for the packet variables in case we don't have a HeroController instance
        // This might happen when we are in a non-gameplay scene without the knight
        var position = Vector2.Zero;
        var scale = Vector3.zero;
        ushort animationClipId = 0;

        // If we do have a HeroController instance, use its values
        if (HeroController.instance) {
            var body = PlayableHero.Body;
            var transform = body ? body.transform : HeroController.instance.transform;
            var transformPos = transform.position;

            position = new Vector2(transformPos.x, transformPos.y);
            scale = transform.localScale;
            animationClipId = (ushort) AnimationManager.GetCurrentAnimationClip();
        }

        Logger.Debug($"Sending EnterScene packet");

        _netClient.UpdateManager.SetEnterSceneData(
            SceneUtil.GetCurrentSceneName(),
            position,
            scale.x > 0,
            animationClipId,
            _fullSynchronisation ? checked(++_roomVisit) : 0
        );
        if (sceneName == "Abyss_10")
            _netClient.UpdateManager.TraceSession("dish-request", -1, new RoomStamp(_roomVisit, 0, 0));
    }

    // Allow the native entry motion and camera to finish. Only its request for input
    // waits for the room baseline; a later native input lock revokes that request.
    private void AcceptRoomInput(On.HeroController.orig_AcceptInput orig, HeroController hero) {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        if (_netClient.IsConnected && !_sceneHostDetermined && _lastScene == scene &&
            _netClient.UpdateManager.BossParticipants &&
            (BossRoster.Supports(scene) || _entityManager.Boss.WaitingForReturn(scene))) {
            // The walk-in leaves horizontal velocity for the first input-driven movement
            // update to consume. During a delayed baseline there is no such update yet.
            var body = hero.GetComponent<Rigidbody2D>();
            body.velocity = new UnityEngine.Vector2(0f, body.velocity.y);
            _pendingRoomInput = hero;
            return;
        }
        orig(hero);
    }

    private void IgnoreRoomInput(On.HeroController.orig_IgnoreInput orig, HeroController hero) {
        _pendingRoomInput = null;
        orig(hero);
    }

    private void IgnoreRoomInputWithoutReset(On.HeroController.orig_IgnoreInputWithoutReset orig, HeroController hero) {
        _pendingRoomInput = null;
        orig(hero);
    }

    private void ReleaseRoomInput() {
        var hero = _pendingRoomInput;
        _pendingRoomInput = null;
        if (hero) hero.AcceptInput();
    }

    /// <summary>
    /// Callback method for when a chat message is received.
    /// </summary>
    /// <param name="chatMessage">The ChatMessage packet data.</param>
    private void OnChatMessage(ChatMessage chatMessage) {
        UiManager.InternalChatBox.AddMessage(SystemText.Display(chatMessage.Message, UiManager.Locale));
    }

    /// <summary>
    /// Callback method for when a player setting update is received.
    /// </summary>
    /// <param name="settingUpdate">The <see cref="ClientPlayerSettingUpdate"/> packet data.</param>
    private void OnPlayerSettingUpdate(ClientPlayerSettingUpdate settingUpdate) {
        if (settingUpdate.UpdateTypes.Contains(PlayerSettingUpdateType.Team)) {
            if (settingUpdate.Self) {
                _playerManager.OnPlayerTeamUpdate(true, settingUpdate.Team);
                
                TeamChangedEvent?.Invoke(settingUpdate.Team);
            } else {
                _playerManager.OnPlayerTeamUpdate(false, settingUpdate.Team, settingUpdate.Id);
            }
        }

        if (settingUpdate.UpdateTypes.Contains(PlayerSettingUpdateType.Skin)) {
            if (settingUpdate.Self) {
                _playerManager.OnPlayerSkinUpdate(true, settingUpdate.SkinId);
                
                SkinChangedEvent?.Invoke(settingUpdate.SkinId);
            } else {
                _playerManager.OnPlayerSkinUpdate(false, settingUpdate.SkinId, settingUpdate.Id);
            }
        }
    }
    
    /// <summary>
    /// Callback method for when a player death packet is received.
    /// </summary>
    /// <param name="deathData">The GenericClientData packet data.</param>
    private void OnPlayerDeath(GenericClientData deathData) {
        if (_playerData.TryGetValue(deathData.Id, out var player)) {
            player.IsDead = true;
            _playerManager.ForgetSurroundings(deathData.Id);
            _entityManager.ForgetParticipant(deathData.Id);
        }
        _animationManager.OnPlayerDeath(deathData, player);
    }

    /// <summary>
    /// Callback method for when a save update is received.
    /// </summary>
    /// <param name="saveUpdate">The SaveUpdate packet data.</param>
    private void OnSaveUpdate(SaveUpdate saveUpdate) {
        if (!_fullSynchronisation) {
            return;
        }

        if (saveUpdate.SaveDataIndex == CampaignCopy.Index) {
            CampaignCopy.Receive(saveUpdate.Value, _netClient, _modSettings.AuthKey);
            return;
        }
        if (saveUpdate.SaveDataIndex == PeerRelease.Index) {
            UpdateClient.ObservePeer(saveUpdate.Value);
            return;
        }
        if (saveUpdate.SaveDataIndex == RoomFrame.Index) {
            _saveManager.Progress.Receive(saveUpdate.Value);
            return;
        }
        _saveManager.UpdateSaveWithData(saveUpdate);
    }

    /// <summary>
    /// Callback method for when the net client is timed out.
    /// </summary>
    private void OnTimeout() {
        if (!_netClient.IsConnected) {
            return;
        }

        Logger.Info("Connection to server timed out, moving to main menu");
        _netClient.UpdateManager.TracePlay("timeout-exit");
        
        var retry = _fullSynchronisation ? _retryJoin : null;
        _netClient.UpdateManager.TraceSession(retry != null ? "retry-planned" : "retry-unavailable");
        Disconnect();
        _uiManager.ReturnToMainMenuFromGame();
        if (retry != null) BeginReconnect(retry);
        else _uiManager.NotifyEnd("linkLost");
    }

    /// <summary>
    /// Callback method for when the local user quits the application.
    /// </summary>
    private void OnApplicationQuit() {
        if (!_netClient.IsConnected) {
            return;
        }

        // Send a disconnect packet before exiting the application
        _netClient.UpdateManager.TraceSession("app-quit");
        Logger.Debug("Sending PlayerDisconnect packet");
        _netClient.UpdateManager.SetPlayerDisconnect();
        _netClient.Disconnect();
    }

    #endregion

    #region IClientManager methods

    /// <inheritdoc />
    public IClientPlayer GetPlayer(ushort id) {
        return TryGetPlayer(id, out var player) ? player : null;
    }

    /// <inheritdoc />
    public bool TryGetPlayer(ushort id, out IClientPlayer player) {
        var found = _playerData.TryGetValue(id, out var playerData);
        player = playerData;

        return found;
    }

    /// <inheritdoc />
    public void ChangeTeam(Team team) {
    }

    /// <inheritdoc />
    public void ChangeSkin(byte skinId) {
    }

    #endregion
}
