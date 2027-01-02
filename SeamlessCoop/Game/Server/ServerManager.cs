using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Animation;
using Hkmp.Api.Command.Server;
using Hkmp.Api.Eventing.ServerEvents;
using Hkmp.Api.Server;
using Hkmp.Eventing;
using Hkmp.Eventing.ServerEvents;
using Hkmp.Game.Client.Entity.Component;
using Hkmp.Game.Client.Save;
using Hkmp.Game.Command.Server;
using Hkmp.Game.Server.Auth;
using Hkmp.Game.Server.Save;
using Hkmp.Game.Settings;
using Hkmp.Logging;
using Hkmp.Networking;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using Hkmp.Networking.Packet.Update;
using Hkmp.Networking.Server;
using Hkmp.Util;

namespace Hkmp.Game.Server;

/// <summary>
/// Class that manages the server state (similar to ClientManager). For example the current scene of
/// each player, to prevent sending redundant traffic.
/// </summary>
internal abstract partial class ServerManager : IServerManager {
    #region Internal server manager variables and properties

    /// <summary>
    /// The maximum length of a username, for validation purposes in multiple places.
    /// </summary>
    public const int UsernameMaxLength = 20;
    
    /// <summary>
    /// The name of the authorized file.
    /// </summary>
    private const string AuthorizedFileName = "authorized.json";

    /// <summary>
    /// The maximum length of a username, for validation purposes in multiple places.
    /// </summary>
    public const int MaxUsernameLength = UsernameMaxLength;

    /// <summary>
    /// The net server instance.
    /// </summary>
    protected readonly NetServer _netServer;

    /// <summary>
    /// The packet manager instance for register and deregistering packet handlers.
    /// </summary>
    private readonly PacketManager _packetManager;

    /// <summary>
    /// Dictionary mapping player IDs to their server player data instances.
    /// </summary>
    private readonly ConcurrentDictionary<ushort, ServerPlayerData> _playerData;

    private readonly ConcurrentDictionary<ServerEntityKey, ServerEntityData> _entityData;
    protected readonly object _roomLock = new();
    private uint _membershipRevision;

    protected virtual int BossBonus => SessionPopulation.DefaultBossBonus;
    internal bool Hosting => _netServer.IsStarted;

    // Only the local host menu can change this preference. There is no guest request packet.
    internal void RefreshBossBonus() {
        lock (_roomLock) {
            if (Hosting && FullSynchronisation && !_playerData.IsEmpty) PublishPopulation();
        }
    }

    // Called under _roomLock after registration, removal or a host scaling change.
    private SessionPopulation PublishPopulation() {
        if (!FullSynchronisation) return null;
        var population = new SessionPopulation {
            Count = _playerData.Count, Revision = checked(++_membershipRevision), BossBonus = BossBonus
        };
        foreach (var peer in _playerData.Keys)
            _netServer.GetUpdateManagerForClient(peer)?.SetPopulation(population);
        return population;
    }
    private uint _nextLease;
    private uint _nextContact;
    private readonly Dictionary<string, EncounterProgress> _encounters = new();
    private readonly Dictionary<string, ChallengeParticipants> _arenaLives = new();
    private readonly HashSet<PersistentItemKey> _leasedArenaClears = new();
    
    /// <summary>
    /// The white-list for managing player logins.
    /// </summary>
    private readonly WhiteList _whiteList;

    /// <summary>
    /// Authorized list for managing player permission.
    /// </summary>
    private readonly AuthKeyList _authorizedList;

    /// <summary>
    /// The list of banned users.
    /// </summary>
    private readonly BanList _banList;

    /// <summary>
    /// The server settings.
    /// </summary>
    public readonly ServerSettings InternalServerSettings;

    /// <summary>
    /// The server command manager instance.
    /// </summary>
    protected readonly ServerCommandManager CommandManager;

    /// <summary>
    /// The addon manager instance.
    /// </summary>
    protected readonly ServerAddonManager AddonManager;

    /// <summary>
    /// Whether full synchronisation is enabled for the server.
    /// </summary>
    protected bool FullSynchronisation;

    /// <summary>
    /// The save data for the server. The instance will be created in the constructor and is passed around to other
    /// objects. Therefore, it should not change instances.
    /// </summary>
    protected ServerSaveData ServerSaveData;

    #endregion
    
    #region Internal server manager commands

    /// <summary>
    /// The list command.
    /// </summary>
    private readonly IServerCommand _listCommand;
    /// <summary>
    /// The whitelist command.
    /// </summary>
    private readonly IServerCommand _whiteListCommand;
    /// <summary>
    /// The authorize command.
    /// </summary>
    private readonly IServerCommand _authorizeCommand;
    /// <summary>
    /// The announce command.
    /// </summary>
    private readonly IServerCommand _announceCommand;
    /// <summary>
    /// The ban command.
    /// </summary>
    private readonly IServerCommand _banCommand;
    /// <summary>
    /// The kick command.
    /// </summary>
    private readonly IServerCommand _kickCommand;
    /// <summary>
    /// The team command.
    /// </summary>
    private readonly IServerCommand _teamCommand;
    /// <summary>
    /// The skin command.
    /// </summary>
    private readonly IServerCommand _skinCommand;
    /// <summary>
    /// The copy save command.
    /// </summary>
    private readonly IServerCommand _copySaveCommand;
    
    #endregion

    #region IServerManager properties

    /// <inheritdoc />
    public IReadOnlyCollection<IServerPlayer> Players => new List<IServerPlayer>(_playerData.Values);

    /// <inheritdoc />
    public IServerSettings ServerSettings => InternalServerSettings;

    /// <inheritdoc />
    public event Action<IServerPlayer> PlayerConnectEvent;

    /// <inheritdoc />
    public event Action<IServerPlayer> PlayerDisconnectEvent;

    /// <inheritdoc />
    public event Action<IServerPlayer> PlayerEnterSceneEvent;

    /// <inheritdoc />
    public event Action<IServerPlayer> PlayerLeaveSceneEvent;

    /// <inheritdoc />
    public event Action<IPlayerChatEvent> PlayerChatEvent;

    #endregion

    /// <summary>
    /// Constructs the server manager.
    /// </summary>
    /// <param name="netServer">The net server instance.</param>
    /// <param name="packetManager">The packet manager instance.</param>
    /// <param name="serverSettings">The server settings.</param>
    protected ServerManager(
        NetServer netServer,
        PacketManager packetManager,
        ServerSettings serverSettings
    ) {
        _netServer = netServer;
        _packetManager = packetManager;
        InternalServerSettings = serverSettings;
        _playerData = new ConcurrentDictionary<ushort, ServerPlayerData>();
        _entityData = new ConcurrentDictionary<ServerEntityKey, ServerEntityData>();

        CommandManager = new ServerCommandManager();
        var eventAggregator = new EventAggregator();

        var serverApi = new ServerApi(this, CommandManager, _netServer, eventAggregator);
        AddonManager = new ServerAddonManager(serverApi);

        ServerSaveData = new ServerSaveData();

        // Load the lists
        _whiteList = WhiteList.LoadFromFile();
        _authorizedList = AuthKeyList.LoadFromFile(AuthorizedFileName);
        _banList = BanList.LoadFromFile();
        
        _listCommand = new ListCommand(this);
        _whiteListCommand = new WhiteListCommand(_whiteList, this);
        _authorizeCommand = new AuthorizeCommand(_authorizedList, this);
        _announceCommand = new AnnounceCommand(_playerData, _netServer);
        _banCommand = new BanCommand(_banList, this);
        _kickCommand = new KickCommand(this);
        _teamCommand = new TeamCommand(this);
        _skinCommand = new SkinCommand(this);
        _copySaveCommand = new CopySaveCommand(this, ServerSaveData);
    }

    #region Internal server manager methods

    /// <summary>
    /// Initializes the server manager.
    /// </summary>
    public virtual void Initialize() {
        // Register a timeout handler
        _netServer.ClientTimeoutEvent += OnClientTimeout;

        // Register server shutdown handler
        _netServer.ShutdownEvent += OnServerShutdown;

        // Register a handler for when a client wants to connect
        _netServer.ConnectionRequestEvent += OnConnectionRequest;
    }

    /// <summary>
    /// Register the default server commands.
    /// </summary>
    protected virtual void RegisterCommands() {
        CommandManager.RegisterCommand(_listCommand);
        CommandManager.RegisterCommand(_announceCommand);
        CommandManager.RegisterCommand(_kickCommand);
        CommandManager.RegisterCommand(_teamCommand);
        CommandManager.RegisterCommand(_skinCommand);

        // Campaign hosts remove guests for this session. The legacy lists span campaigns.
        if (!OwnsLocalSaveCampaign) {
            CommandManager.RegisterCommand(_whiteListCommand);
            CommandManager.RegisterCommand(_authorizeCommand);
            CommandManager.RegisterCommand(_banCommand);
            if (FullSynchronisation) CommandManager.RegisterCommand(_copySaveCommand);
        }
    }

    /// <summary>
    /// Deregister the default server commands.
    /// </summary>
    protected virtual void DeregisterCommands() {
        CommandManager.DeregisterCommand(_listCommand);
        CommandManager.DeregisterCommand(_announceCommand);
        CommandManager.DeregisterCommand(_kickCommand);
        CommandManager.DeregisterCommand(_teamCommand);
        CommandManager.DeregisterCommand(_skinCommand);

        if (!OwnsLocalSaveCampaign) {
            CommandManager.DeregisterCommand(_whiteListCommand);
            CommandManager.DeregisterCommand(_authorizeCommand);
            CommandManager.DeregisterCommand(_banCommand);
            if (FullSynchronisation) CommandManager.DeregisterCommand(_copySaveCommand);
        }
    }

    /// <summary>
    /// Register the packet handlers for handling incoming packet data.
    /// </summary>
    private void RegisterPacketHandlers() {
        Logger.Debug("Registering packet handlers");
        
        _packetManager.RegisterServerUpdatePacketHandler<ServerPlayerEnterScene>(
            ServerUpdatePacketId.PlayerEnterScene,
            (id, data) => { if (!FullSynchronisation) OnClientEnterScene(id, data); }
        );
        _packetManager.RegisterServerUpdatePacketHandler<ServerPlayerLeaveScene>(
            ServerUpdatePacketId.PlayerLeaveScene,
            (id, data) => { if (!FullSynchronisation) OnClientLeaveScene(id, data); }
        );
        _packetManager.RegisterServerUpdatePacketHandler<PlayerUpdate>(
            ServerUpdatePacketId.PlayerUpdate,
            OnPlayerUpdate
        );
        _packetManager.RegisterServerUpdatePacketHandler<PlayerMapUpdate>(
            ServerUpdatePacketId.PlayerMapUpdate,
            OnPlayerMapUpdate
        );
        _packetManager.RegisterServerUpdatePacketHandler(
            ServerUpdatePacketId.PlayerDisconnect,
            OnPlayerDisconnect
        );
        _packetManager.RegisterServerUpdatePacketHandler(
            ServerUpdatePacketId.PlayerDeath,
            OnPlayerDeath
        );
        _packetManager.RegisterServerUpdatePacketHandler<ChatMessage>(
            ServerUpdatePacketId.ChatMessage,
            OnChatMessage
        );
        _packetManager.RegisterServerUpdatePacketHandler<ServerSettingsUpdate>(
            ServerUpdatePacketId.ServerSettings,
            OnServerSettingsUpdate
        );
        _packetManager.RegisterServerUpdatePacketHandler<ServerPlayerSettingUpdate>(
            ServerUpdatePacketId.PlayerSetting,
            OnPlayerSettingUpdate
        );

        if (FullSynchronisation) {
            _packetManager.RegisterServerUpdatePacketHandler<RoomCommand>(ServerUpdatePacketId.RoomCommand, (id, command) => {
                if (command.Payload is RoomVisit visit) OnRoomVisit(id, visit);
                else lock (_roomLock) {
                    if (command.Payload is RestCommit rest) OnRest(id, rest);
                    else if (command.Payload is OwnedContact contact) OnOwnedContact(id, contact);
                    else if (command.Payload is OwnedArea area) OnOwnedArea(id, area);
                    else if (command.Payload is ShadeChange shade) OnShadeChange(id, shade);
                    else if (command.Payload is ArenaParticipation presence) OnArenaParticipation(id, presence);
                    else if (command.Payload is VictoryArrival arrival) {
                        if (_playerData.TryGetValue(id, out var peer) && arrival.Room.Visit == peer.Room.Visit &&
                            arrival.Room.Generation == peer.Room.Generation && arrival.Room.Lease <= peer.Room.Lease &&
                            _encounters.TryGetValue(peer.CurrentScene, out var end) && end.Activated && end.Remaining == 0 &&
                            end.RetryLease == arrival.RetryLease && _arenaLives.TryGetValue(peer.CurrentScene, out var roster) &&
                            roster.Restore(id, arrival.Room.Visit)) {
                            ServerSaveData.Returns.Remove(peer.AuthKey);
                            if (roster.VictoryShade(id, arrival.Room.Visit) is { } trophy &&
                                ServerSaveData.DefeatShade(peer.AuthKey, trophy.Owner, trophy.Generation)) {
                                OnWorldChanged();
                                NotifyShadeRooms(peer.AuthKey, ServerSaveData.Shades[peer.AuthKey].Appearance.Scene, null);
                            }
                            SendBossRoster(peer.CurrentScene, roster);
                        }
                    } else OnEncounter(id, (EncounterProgress)command.Payload);
                }
            });
            _packetManager.RegisterServerUpdatePacketHandler<EntitySpawn>(
                ServerUpdatePacketId.EntitySpawn,
                (id, data) => { lock (_roomLock) { OnEntitySpawn(id, data); } }
            );
            _packetManager.RegisterServerUpdatePacketHandler<EntityUpdate>(
                ServerUpdatePacketId.EntityUpdate,
                (id, data) => { lock (_roomLock) { OnEntityUpdate(id, data); } }
            );
            _packetManager.RegisterServerUpdatePacketHandler<ReliableEntityUpdate>(
                ServerUpdatePacketId.ReliableEntityUpdate,
                (id, data) => { lock (_roomLock) { OnReliableEntityUpdate(id, data); } }
            );
            _packetManager.ServerSaveLock = _roomLock;
            _packetManager.RegisterServerUpdatePacketHandler<SaveUpdate>(
                ServerUpdatePacketId.SaveUpdate,
                (id, data) => { lock (_roomLock) { OnSaveUpdate(id, data); } }
            );
        }
    }

    /// <summary>
    /// Deregister the packet handlers for handling incoming packet data.
    /// </summary>
    private void DeregisterPacketHandlers() {
        Logger.Debug("Deregistering packet handlers");
        
        _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.PlayerEnterScene);
        _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.PlayerLeaveScene);
        _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.PlayerUpdate);
        _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.PlayerMapUpdate);
        _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.PlayerDisconnect);
        _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.PlayerDeath);
        _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.ChatMessage);
        _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.ServerSettings);
        _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.PlayerSetting);

        if (FullSynchronisation) {
            _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.RoomCommand);
            _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.EntitySpawn);
            _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.EntityUpdate);
            _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.ReliableEntityUpdate);
            _packetManager.DeregisterServerUpdatePacketHandler(ServerUpdatePacketId.SaveUpdate);
        }
    }

    private string _gameCode;
    protected string LegacyGuestNotice { get; set; }
    // A UDP kick can be lost. Block only automatic return in this live session.
    private readonly HashSet<string> _removedGuests = new();
    internal int ListeningPort { get; private set; }
    internal string GameCode => _netServer.IsStarted ? _gameCode : null;
    internal bool SteamOnly => _netServer.SteamOnly;

    internal bool IsLocalHost(ushort id) =>
        _netServer.IsStarted && _playerData.TryGetValue(id, out var player) && OwnsLocalSave(player.AuthKey);

    internal ServerPlayerData RemovalTarget(ushort id, string username) =>
        _netServer.IsStarted && _playerData.TryGetValue(id, out var target) &&
        target.Username == username && !OwnsLocalSave(target.AuthKey) ? target : null;

    internal bool RemoveGuest(ServerPlayerData target) {
        lock (_roomLock) {
            if (target == null || RemovalTarget(target.Id, target.Username) != target) return false;
            InternalDisconnectPlayer(target.Id, DisconnectReason.Kicked);
            return true;
        }
    }

    /// <summary>
    /// Starts a server with the given port.
    /// </summary>
    /// <param name="port">The port the server should run on.</param>
    /// <param name="fullSynchronisation">Whether full synchronisation should be enabled.</param>
    public virtual void Start(int port, bool fullSynchronisation) {
        // Stop existing server
        if (_netServer.IsStarted) {
            Logger.Info("Server was running, shutting it down before starting");
            _netServer.Stop();
        }

        FullSynchronisation = fullSynchronisation;
        
        RegisterCommands();
        RegisterPacketHandlers();

        // Start server again with given port
        _gameCode = SteamOnly ? null : RoomCode.Generate();
        _netServer.Start(port);
        ListeningPort = port;
    }

    /// <summary>
    /// Stops the currently running server.
    /// </summary>
    public void Stop() {
        _gameCode = null;
        if (_netServer.IsStarted) {
            // Before shutting down, send TCP packets to all clients indicating
            // that the server is shutting down
            _netServer.SetDataForAllClients(updateManager => {
                updateManager.SetDisconnect(DisconnectReason.Shutdown);
            });

            _netServer.Stop();
            
            DeregisterCommands();
            DeregisterPacketHandlers();
        }
    }

    /// <summary>
    /// Authorizes a given authentication key.
    /// </summary>
    /// <param name="authKey">The authentication key to authorize.</param>
    public void AuthorizeKey(string authKey) {
        _authorizedList.Add(authKey);
    }

    /// <summary>
    /// Called when the server settings are updated, and need to be broadcast.
    /// </summary>
    public void OnUpdateServerSettings() {
        if (!_netServer.IsStarted) {
            return;
        }

        _netServer.SetDataForAllClients(updateManager => { updateManager.UpdateServerSettings(InternalServerSettings); });
    }

    /// <summary>
    /// Retain only progress from the current simulation authority in the occupied room.
    /// </summary>
    protected virtual void OnWorldChanged() { }

    // Set under the room lock. Only the managed host can commit a member to
    // disk. The console server already persists via OnWorldChanged.
    protected volatile bool MemberSaveDue;

    private void OnRest(ushort id, RestCommit rest) {
        if (!_playerData.TryGetValue(id, out var player) || player.Room.Lease == 0 ||
            rest.Room.Visit != player.Room.Visit || (rest.Room.Generation != 0 && rest.Room.Generation != player.Room.Generation) ||
            rest.Sequence <= player.LastRestSequence || !player.RestReceipts.Add(rest.Sequence)) return;
        while (player.RestReceipts.Remove(player.LastRestSequence + 1)) player.LastRestSequence++;
        player.MatchOffer = null;
        var world = ServerSaveData.OrdinaryWorld;
        lock (world) {
            var changed = world.Refresh();
            Logger.Info($"[T18] rest actor={id} sequence={rest.Sequence} world={world.Rest} rooms={changed.Count}");
            foreach (var scene in changed) {
                foreach (var spawn in scene.Value) {
                    var key = new ServerEntityKey(scene.Key, spawn);
                    if (!_entityData.TryGetValue(key, out var actor)) continue;
                    if (actor.TerminalHealth != null) _entityData.TryRemove(key, out _);
                    else actor.ResetHealth();
                }
                foreach (var peer in _playerData.Values.Where(p => p.CurrentScene == scene.Key)) {
                    _netServer.GetUpdateManagerForClient(peer.Id)?.RefreshSpawns(world.Baseline(scene.Key));
                }
            }
        }
        OnWorldChanged();
    }

    private bool HasContactVisit(ushort id, uint activation, RoomStamp sent, out ServerPlayerData player) =>
        _playerData.TryGetValue(id, out player) && activation != 0 && sent.Visit == player.Room.Visit &&
        sent.Generation == player.Room.Generation && sent.Lease != 0 && sent.Lease <= player.Room.Lease;

    private void OnOwnedArea(ushort id, OwnedArea area) {
        if (!HasContactVisit(id, area.Activation, area.Room, out var player) ||
            _encounters.TryGetValue(player.CurrentScene, out var encounter) && area.Room.Lease < encounter.RetryLease ||
            area.Kind > AreaKind.CombatAnimation || (area.Kind == AreaKind.CombatAnimation && !OwnedArea.IsCombatAnimation(area.Clip)) || !area.HasFinitePose) return;
        if (!player.ConsumedContacts.Add((area.Activation, area.Burst ? (byte)2 : (byte)1, 0))) {
            Logger.Debug($"[T11] duplicate area owner={id} activation={area.Activation}");
            return;
        }
        if (area.CarriesNail) area.OwnerNailDamage = PersonalNailDamage(player);
        area.Owner = id;
        area.Receipt = checked(++_nextContact);
        SendDataInSameScene(id, player.CurrentScene, peer => _netServer.GetUpdateManagerForClient(peer)?.AddOwnedArea(area));
        Logger.Info($"[T11] area owner={id} activation={area.Activation} receipt={area.Receipt} pos={area.X},{area.Y} kind={area.Kind}");
    }

    private int PersonalNailDamage(ServerPlayerData player) {
        var data = ServerSaveData.GetCurrentSaveData(player.AuthKey).SaveData;
        var index = SaveDataMapping.Instance.PlayerDataIndices["nailDamage"];
        // PlayerData.SetupNewPlayerData starts at 5. GetCurrentSaveData includes Godseeker overrides.
        return data.TryGetValue(index, out var encoded)
            ? (int)EncodeUtil.DecodeSaveDataValue("nailDamage", encoded) : 5;
    }

    private void OnOwnedContact(ushort id, OwnedContact contact) {
        if (!HasContactVisit(id, contact.Activation, contact.Room, out var player) ||
            contact.ConsumedOnHit != (contact.ContactIndex == 0) || !float.IsFinite(contact.Direction)) return;
        if (contact.Variant > OwnedContact.ShamanFall && (!contact.VisitorRequest || !player.CharacterRecords ||
            player.PendingAdmission ||
            !player.ActiveVisitor && !OwnsLocalSave(player.AuthKey))) return;
        if (IsRetiredShade(player.CurrentScene, contact.Target) ||
            SaveDataMapping.HostileMiner(player.CurrentScene, contact.Target) && !HasCrystalHeart(player)) return;
        var key = new ServerEntityKey(player.CurrentScene, contact.Target);
        if (!_entityData.TryGetValue(key, out var entity) || entity.Health is not { Dead: false, Returned: false } state ||
            state.Epoch != contact.Epoch || state.Release != contact.Release) return;
        if (_encounters.TryGetValue(key.Scene, out var encounter) && contact.Room.Lease < encounter.RetryLease &&
            (entity.ArenaMember || state.EncounterRelease || encounter.Members.Contains(contact.Target) ||
             encounter.Retired.Contains(contact.Target))) return;
        if (!player.ConsumedContacts.Add((contact.Activation, 0, contact.VisitorHit ? 1u : contact.ContactIndex))) {
            Logger.Info($"[T11] duplicate owner={id} activation={contact.Activation} target={contact.Target} lease={player.Room.Lease}");
            return;
        }
        if (contact.Variant == OwnedContact.Shield) {
            contact.OwnerNailDamage = PersonalNailDamage(player);
        }
        contact.Owner = id;
        contact.Receipt = checked(++_nextContact);
        entity.PendingContacts.Enqueue(contact);
        if (entity.PendingContacts.Count == 1) DispatchContact(key, entity);
    }

    private void DispatchContact(ServerEntityKey key, ServerEntityData entity) {
        var host = _playerData.Values.FirstOrDefault(p => p.CurrentScene == key.Scene && p.IsSceneHost);
        if (host == null) return;
        // Never dispatch a new profile to an older simulator, including on handover.
        while (entity.PendingContacts.Count != 0 && entity.PendingContacts.Peek().VisitorHit && !host.CharacterRecords)
            entity.PendingContacts.Dequeue();
        if (entity.PendingContacts.Count == 0) return;
        var contact = entity.PendingContacts.Peek();
        _netServer.GetUpdateManagerForClient(host.Id)?.AddEntityData(key.EntityId, new List<EntityNetworkData> { contact.Dispatch() });
        Logger.Info($"[T11] dispatch owner={contact.Owner} activation={contact.Activation} target={key.EntityId} receipt={contact.Receipt} index={contact.ContactIndex} profile={contact.Variant} host={host.Id} lease={host.Room.Lease}");
    }

    // The rematch persists its Battle Scene, not defeatedMegaBeamMiner2.
    private static ushort BossClearIndex(string scene) => SaveDataMapping.BattleKey(scene) is { } key
        ? SaveDataMapping.Instance.PersistentBoolIndices[key]
        : SaveDataMapping.Instance.PlayerDataIndices[BossRoster.ClearFlag(scene)];

    private bool CampaignBossCleared(string scene) =>
        BossRoster.SupportsAdmission(scene) && !BossRoster.Repeatable(scene) &&
        ServerSaveData.GlobalSaveData.TryGetValue(BossClearIndex(scene), out var clear) &&
        (BossRoster.Warrior(scene) ? clear.Length == sizeof(int) && BitConverter.ToInt32(clear, 0) > 0 :
            clear is [1]);

    // A retained roster may still be needed for settlement after the gates open.
    // Only a durable world clear authorizes travel in a gated campaign room.
    private bool TravelClear(string scene) => OrdinaryArenaScenes.HasLocalBattleGates(scene)
        ? SaveDataMapping.Instance.PersistentBoolIndices.TryGetValue(SaveDataMapping.WaveKey(scene), out var index) &&
          ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, index)
        : CampaignBossCleared(scene);

    private void OnArenaParticipation(ushort id, ArenaParticipation presence) {
        if (!_playerData.TryGetValue(id, out var player) || presence.Room.Visit != player.Room.Visit ||
            presence.Room.Generation != player.Room.Generation || presence.Room.Lease == 0 ||
            presence.Room.Lease > player.Room.Lease || !(OrdinaryArenaScenes.HasLocalBattleGates(player.CurrentScene) ||
                player.BossParticipants && BossRoster.SupportsAdmission(player.CurrentScene))) return;
        var scene = player.CurrentScene;
        _encounters.TryGetValue(scene, out var current);
        if (current != null && (presence.Room.Lease < current.RetryLease || current.Activated && (!presence.Dead || !_arenaLives.TryGetValue(scene, out var ongoing) || !ongoing.Survivors.Contains((id, presence.Room.Visit))))) return;
        if (current == null && CampaignBossCleared(scene)) return;
        if (!_arenaLives.TryGetValue(scene, out var lives)) _arenaLives[scene] = lives = new();
        if (!lives.Admit(player.AuthKey, id, presence.Room.Visit, presence.Dead)) return;
        if (player.CooperativeChallenges && BossRoster.Godhome(scene)) AdmitChallenge(player, presence.Dead);
        CombatEncounter(scene);
        Logger.Info($"[Arena] {(presence.Dead ? "death" : "admit")} scene={scene} peer={id} visit={presence.Room.Visit} living={lives.Living}");
        if (player.BossRetry && BossRoster.SupportsAdmission(scene) && (current == null || current.State.Length == 0)) {
            _encounters[scene] = new EncounterProgress { State = "Detect", Room = player.Room,
                Revision = current?.Revision ?? 0, RetryLease = current?.RetryLease ?? 0,
                Retired = current?.Retired ?? Array.Empty<ushort>() };
        }
        if (presence.Dead) {
            if (!BossRoster.DreamBattle(scene)) AccountPlayerDeath(id, false);
            if (FailAbandonedArena(scene)) return;
        }
        SendBossRoster(scene, lives);
    }

    private void SendBossRoster(string scene, ChallengeParticipants lives) {
        foreach (var peer in _playerData.Values.Where(p => p.CurrentScene == scene && p.BossParticipants)) {
            _netServer.GetUpdateManagerForClient(peer.Id)?.SetBossRoster(lives.Roster(peer.Id, peer.Room));
        }
    }

    private bool FailAbandonedArena(string scene) {
        if (!_encounters.TryGetValue(scene, out var current) || current.State.Length == 0 || current.Activated ||
            !_arenaLives.TryGetValue(scene, out var lives) || !lives.Failed) return false;
        var lease = checked(++_nextLease);
        var members = current.Members.Concat(_entityData.Where(p => p.Key.Scene == scene &&
            (p.Value.ArenaMember || p.Value.Health?.EncounterRelease == true)).Select(p => p.Key.EntityId)).Distinct().ToArray();
        foreach (var member in members) _entityData.TryRemove(new ServerEntityKey(scene, member), out _);
        if (BossRoster.Godhome(scene)) FinishChallenge(scene, false);
        SettleChallenge(scene, lives, false);
        _arenaLives.Remove(scene);
        if (scene == BossRoster.Nightmare) _nightmareEntries = null;
        _encounters[scene] = new EncounterProgress { State = "", Revision = checked(current.Revision + 1),
            RetryLease = lease, Retired = members };
        Logger.Info($"[Arena] failed scene={scene} previous={current.Room.Lease} retry={lease} members={string.Join(",", members)}");
        foreach (var occupant in _playerData.Values.Where(p => p.CurrentScene == scene)) {
            occupant.Room = occupant.Room with { Lease = lease };
            SendSceneBootstrap(occupant, true);
        }
        return true;
    }

    private void OnEncounter(ushort id, EncounterProgress progress) {
        if (!_playerData.TryGetValue(id, out var player) || player.Room.Lease == 0 ||
            progress.Room != player.Room || progress.Revision == 0) return;
        var scene = player.CurrentScene;
        if (scene == SaveDataMapping.PrayerRoom && progress.State == SaveDataMapping.PrayerSlug) {
            // Like the Glade alarm, an event for this visit only. A witness
            // confirms its own native death without rebroadcasting it.
            if (!ServerSaveData.IsSet(ServerSaveData.GlobalSaveData,
                    SaveDataMapping.Instance.PlayerDataIndices[ServerSaveData.FalseKnightClear]) ||
                progress.Retired is not [var index] ||
                !SaveDataMapping.Instance.PersistentBoolIndices.TryGetValue(index, out var key) ||
                !SaveDataMapping.IsMaggot(key) ||
                !ServerSaveData.PlayerSaveData.TryGetValue(player.AuthKey, out var personal) ||
                ServerSaveData.IsSet(personal, index)) return;
            personal[index] = [1];
            if (!progress.Activated) {
                var death = new EncounterProgress { State = SaveDataMapping.PrayerSlug, Revision = 1, Retired = [index] };
                SendDataInSameScene(id, scene, peer => _netServer.GetUpdateManagerForClient(peer)?.SetEncounter(death));
            }
            OnWorldChanged();
            return;
        }
        if (scene == SaveDataMapping.Glade) {
            // A live visit signal only. Never store a battle, a roster or
            // the speaker's reward in the room's history.
            if (progress.State != SaveDataMapping.GladeAlarm || progress.Activated ||
                !ServerSaveData.PlayerSaveData.TryGetValue(player.AuthKey, out var speaker) ||
                !ServerSaveData.IsSet(speaker, SaveDataMapping.Instance.PlayerDataIndices["hasDreamNail"])) return;
            var alarm = new EncounterProgress { State = SaveDataMapping.GladeAlarm, Revision = 1 };
            SendDataInSameScene(id, scene, peer => _netServer.GetUpdateManagerForClient(peer)?.SetEncounter(alarm));
            return;
        }
        var boss = player.BossRetry && BossRoster.SupportsAdmission(scene);
        if (!boss && !OrdinaryArenaScenes.HasLocalBattleGates(scene)) return;
        _encounters.TryGetValue(scene, out var previous);
        // An empty room loses its encounter snapshot, never its campaign
        // clear. The next simulator must obey the same boundary as admission.
        if (boss && previous == null && CampaignBossCleared(scene)) return;
        // A participant may take the decoy or finish the wounded Sentinel conversation. Only the current simulator supplies
        // entity membership, terminal health and the final outcome.
        var bottle = scene == "Room_Colosseum_Silver" && progress.State == "Shatter";
        var reveal = GodhomeDoor.Native(scene) == BossRoster.WingedNosk && progress.State == BossRoster.Reveal;
        if (boss && (bottle || reveal || scene == BossRoster.SoulRoom && progress.State == BossRoster.SoulBreak ||
                     scene == BossRoster.SentinelRoom && progress.State == BossRoster.SentinelDialogue)) {
            if (previous == null || progress.Activated || previous.Activated || previous.RetryLease != progress.RetryLease ||
                !_arenaLives.TryGetValue(scene, out var lives) || !lives.Survivors.Contains((id, player.Room.Visit)) ||
                previous.State == progress.State || reveal && previous.State != "Idle" ||
                !bottle && !reveal && !previous.Members.Any(member => _entityData.TryGetValue(new ServerEntityKey(scene, member),
                    out var entity) && entity.TerminalHealth != null)) return;
            var stage = previous with { State = progress.State, Revision = checked(previous.Revision + 1) };
            _encounters[scene] = stage;
            _netServer.GetUpdateManagerForClient(id)?.SetEncounter(stage);
            SendDataInSameScene(id, scene, peer => _netServer.GetUpdateManagerForClient(peer)?.SetEncounter(stage));
            Logger.Info($"[Boss] {scene} stage={stage.State} rev={stage.Revision}");
            return;
        }
        // The first native key pickup opens the exits for the room. As
        // with the decoy above, accept the interaction, never the sender's
        // roster, HP, or completion as proof that the guard was defeated.
        if (scene == OrdinaryArenaScenes.LurkerRoom && progress.Activated) {
            if (previous is not { Activated: true, State: "Start" } || progress.State != "SHINY PICKED UP" ||
                !ServerSaveData.PlayerSaveData.TryGetValue(player.AuthKey, out var claimant) ||
                !ServerSaveData.IsSet(claimant, SaveDataMapping.Instance.PlayerDataIndices["gotLurkerKey"])) return;
            progress = previous with { State = "End", Revision = checked(previous.Revision + 1) };
        } else if (!player.IsSceneHost || scene == OrdinaryArenaScenes.LurkerRoom && progress.State != "Start") return;
        // The old score remains on screen during the native wake. A
        // cleared attempt cannot start with somebody else's winning score.
        if (scene == BossRoster.Ordeal && (progress.Activated || progress.State != BossRoster.OrdealWave ||
            previous?.State != BossRoster.OrdealWave && progress.Remaining >= BossRoster.OrdealUnlock ||
            progress.Remaining < (previous?.Remaining ?? 0) ||
            !_arenaLives.TryGetValue(scene, out var entrants) || entrants.Failed || !entrants.Entered(id, player.Room.Visit)))
            return;
        if (scene == BossRoster.SoulRoom && (progress.Activated
                ? previous?.State != BossRoster.SoulBreak || progress.State != BossRoster.SoulEnd ||
                  progress.Remaining != 0 || previous.Members.Distinct().Count(member =>
                      _entityData.TryGetValue(new ServerEntityKey(scene, member), out var entity) &&
                      entity.TerminalHealth != null) != 2
                : previous?.State == BossRoster.SoulBreak)) return;
        // A survivor's conversation cue and the simulator's one-shot HORNET LEAVE can both
        // advance the same combat revision. Serialize the terminal edge after the cue, retaining
        // its validated roster. Room, attempt and terminal health checks still apply.
        if (scene == BossRoster.SentinelRoom && previous is { Activated: false, State: BossRoster.SentinelDialogue } &&
            progress is { Activated: true, State: BossRoster.HornetRetreat, Remaining: 0 } &&
            progress.Revision == previous.Revision && previous.Revision < uint.MaxValue)
            progress = progress with { Revision = previous.Revision + 1, Members = previous.Members };
        if (string.IsNullOrEmpty(progress.State) || progress.RetryLease != (previous?.RetryLease ?? 0) ||
            previous != null && (previous.Revision >= progress.Revision || previous.Activated && !progress.Activated)) return;
        if ((scene is BossRoster.GuardianRoom or BossRoster.EnragedRoom || BossRoster.SingleBoss(scene)) && progress.Activated) {
            if (previous == null || previous.Members.Length == 0 || progress.State != BossRoster.GuardianEnd ||
                progress.Remaining != 0) return;
            // A minion or prior wave is not the principal. The authored battle
            // registers its principal first, before any terminal health can win.
            var candidates = BossRoster.NativeBattle(scene) ? previous.Members.Take(1) : previous.Members;
            if (!candidates.Any(member => _entityData.TryGetValue(new ServerEntityKey(scene, member),
                    out var defeated) && defeated.TerminalHealth != null)) return;
        }
        if (BossRoster.HornetFight(scene) && progress.Activated &&
            (previous == null || progress.State != BossRoster.HornetRetreat || progress.Remaining != 0 ||
                !previous.Members.Any(member => _entityData.TryGetValue(new ServerEntityKey(scene, member), out var entity) &&
                    entity.TerminalHealth != null))) return;
        if (scene == BossRoster.WatcherRoom && progress.Activated) {
            if (previous == null || previous.Activated || progress.State != "End" || progress.Remaining != 0) return;
            var cut = ServerSaveData.GlobalSaveData.TryGetValue(
                SaveDataMapping.Instance.PlayerDataIndices[BossRoster.Chandelier], out var saved) && saved is [1];
            for (ushort actor = BossRoster.WatcherFirst; actor < BossRoster.WatcherFirst + 6; actor++) {
                if (cut && actor == BossRoster.UnderChandelier) continue;
                if (!previous.Members.Contains(actor) ||
                    !_entityData.TryGetValue(new ServerEntityKey(scene, actor), out var knight) ||
                    knight.TerminalHealth == null) return;
            }
        }
        if (scene == BossRoster.Nightmare && player.CooperativeChallenges && progress.Activated &&
            (_nightmareEntries?.Contains(id) != true || previous is not { Activated: false, Members.Length: > 0 } ||
             progress.State != BossRoster.GuardianEnd || progress.Remaining != 0)) return;
        if (scene == BossRoster.LordsRoom && progress.Activated &&
            (previous == null || progress.State != BossRoster.LordsEnd || progress.Remaining != 0 ||
                previous.Members.Distinct().Count(member => _entityData.TryGetValue(new ServerEntityKey(scene, member),
                    out var entity) && entity.TerminalHealth != null) != 3)) return;
        RecordEncounter(player, progress, previous, boss);
    }

    // A visit identifies a participant, including a dead spectator still
    // here. Late entry, a different visit or a disconnected peer cannot claim.
    private void RecordAudience(string scene, ChallengeParticipants roster, ushort index) {
        foreach (var peer in _playerData.Values) {
            if (peer.CurrentScene != scene || !roster.Entered(peer.Id, peer.Room.Visit) ||
                !ServerSaveData.PlayerSaveData.TryGetValue(peer.AuthKey, out var personal) ||
                ServerSaveData.IsSet(personal, index)) continue;
            personal[index] = [1];
            _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(index, [1]);
        }
        OnWorldChanged();
    }

    private void RecordEncounter(ServerPlayerData player, EncounterProgress progress, EncounterProgress previous, bool boss) {
        progress.Retired = previous?.Retired ?? Array.Empty<ushort>();
        var id = player.Id;
        var scene = player.CurrentScene;
        _encounters[scene] = progress;
        if (progress.Activated && progress.Remaining == 0 && previous is not { Activated: true, Remaining: 0 } &&
            _arenaLives.TryGetValue(scene, out var completed)) SettleChallenge(scene, completed, true);
        if (boss) {
            if (progress.Activated && progress.Remaining == 0 && BossRoster.Godhome(scene)) FinishChallenge(scene, true);
            if (scene == BossRoster.Ordeal && (previous?.Remaining ?? 0) < BossRoster.OrdealUnlock &&
                progress.Remaining >= BossRoster.OrdealUnlock && _arenaLives.TryGetValue(scene, out var challengers)) {
                RecordAudience(scene, challengers, SaveDataMapping.Instance.PlayerDataIndices[BossRoster.OrdealReward]);
            } else if (progress.Activated && progress.Remaining == 0 && scene == BossRoster.Nightmare &&
                       _nightmareEntries is { Count: > 0 }) {
                CommitTroupeOutcome(false);
                _nightmareEntries = null;
            } else if (progress.Activated && progress.Remaining == 0 && scene == BossRoster.BuzzerRoom) {
                // The killed boss and the rescue share T58's mutually exclusive outcome.
                CommitZoteDecision(player, BossRoster.BuzzerClear, [1]);
            } else if (scene == BossRoster.Tent && progress.Activated && progress.Remaining == 0 &&
                       progress.State == BossRoster.GuardianEnd && previous is { Activated: false, Members.Length: > 0 } &&
                       _arenaLives.TryGetValue(scene, out var audience)) {
                CommitSharedStatue("Grimm Boss Scene", notify: true);
                RecordGrimmAudience(audience);
            } else if (scene is "Room_Colosseum_Silver" or "Room_Colosseum_Gold" &&
                       progress is { Activated: true, Remaining: 0, State: "End" } &&
                       previous is { Activated: false, Members.Length: > 0 } &&
                       _arenaLives.TryGetValue(scene, out var trial) && !trial.Failed) {
                CommitSharedStatue(scene == "Room_Colosseum_Silver" ? "Oblobbles Boss Scene" :
                    "God Tamer Boss Scene", notify: true);
                OnWorldChanged();
            } else if (progress.Activated && progress.Remaining == 0 && BossRoster.Warrior(scene)) {
                CommitWarriorDefeat(BossClearIndex(scene));
            } else if (progress.Activated && progress.Remaining == 0 && !BossRoster.Repeatable(scene) &&
                CommitEncounterClear(BossClearIndex(scene), true)) {
                Logger.Info($"[Boss] cleared {scene} room={player.Room} retry={progress.RetryLease} revision={progress.Revision}");
            }
        } else CommitOrdinaryArenaProgress(scene, player, progress);
        if (progress.Activated && progress.Remaining == 0)
            _netServer.GetUpdateManagerForClient(id)?.SetEncounter(progress);
        Logger.Info($"[Seamless Phase1] encounter {scene} lease={player.Room.Lease} rev={progress.Revision} state={progress.State} remaining={progress.Remaining}");
        SendDataInSameScene(id, scene, peer => _netServer.GetUpdateManagerForClient(peer)?.SetEncounter(progress));
        FailAbandonedArena(scene);
    }

    private void CommitOrdinaryArenaProgress(string scene, ServerPlayerData player, EncounterProgress progress) {
        var key = SaveDataMapping.WaveKey(scene);
        if (SaveDataMapping.Instance.PersistentBoolIndices.TryGetValue(key, out var index)) {
            _leasedArenaClears.Add(key);
            if (progress.Activated && progress.Remaining == 0 && CommitEncounterClear(index, true)) {
                Logger.Info($"[Arena] cleared scene={scene} index={index} lease={player.Room.Lease} revision={progress.Revision}");
            }
        }
    }

    private bool TryCommitWorldFlag(ushort index) {
        if (ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, index)) return false;
        ServerSaveData.GlobalSaveData[index] = [1];
        return true;
    }

    // Use the authored death position as the decision record. Position 1 is
    // mutually exclusive with Greenpath rescue. Later quest deaths are separate.
    private void CommitZoteDecision(ServerPlayerData writer, string field, byte[] value) {
        var fields = SaveDataMapping.Instance.PlayerDataIndices;
        var saved = fields["zoteRescuedBuzzer"];
        var dead = fields["zoteDead"];
        var location = fields["zoteDeathPos"];
        var world = ServerSaveData.GlobalSaveData;
        var rescued = ServerSaveData.IsSet(world, saved);
        var wasDead = ServerSaveData.IsSet(world, dead);
        var position = world.TryGetValue(location, out var stored) && stored.Length == sizeof(int)
            ? BitConverter.ToInt32(stored, 0) : 0;

        bool changed;
        if (field == "zoteRescuedBuzzer" && value is [1]) {
            if (!Visited("Fungus1_20_v02")) return;
            changed = !wasDead && position == 0 && TryCommitWorldFlag(saved);
            if (changed) CommitSharedStatue(ServerSaveData.StatueFor(saved, value));
        } else if (field == "zoteDeathPos" && value.Length == sizeof(int)) {
            var requested = BitConverter.ToInt32(value, 0);
            if (requested == 1) {
                if (!Visited("Ruins1_05") && !Visited("Ruins1_05c") && !Visited("Deepnest_30") && !Visited("Fungus2_14")) return;
            } else if (requested != 2 || !Visited("Room_Colosseum_01")) return;
            changed = position == 0 && (requested != 1 || !rescued);
            if (changed) {
                world[dead] = [1];
                world[location] = value;
            }
        } else return;
        if (changed) {
            // Explicit defaults let a complete World restore even over the host's
            // optimistic native save if its correction had not arrived at save time.
            world.TryAdd(saved, [0]);
            world.TryAdd(dead, [0]);
            world.TryAdd(location, BitConverter.GetBytes(0));
            OnWorldChanged();
            Logger.Info($"[T58] committed {field} by peer={writer.Id}");
        }
        // Also reconcile the originator of a losing optimistic native action.
        foreach (var peer in _playerData.Values) {
            if (!changed && peer.Id != writer.Id) continue;
            var update = _netServer.GetUpdateManagerForClient(peer.Id);
            update?.SetSaveUpdate(saved, world.TryGetValue(saved, out var rescue) ? rescue : [0]);
            update?.SetSaveUpdate(dead, world.TryGetValue(dead, out var death) ? death : [0]);
            update?.SetSaveUpdate(location, world.TryGetValue(location, out var pos) ? pos : BitConverter.GetBytes(0));
        }

        bool Visited(string scene) => writer.CurrentScene == scene || writer.OccupiedRoomsVisited.ContainsKey(scene);
    }

    private string[] CampaignMemberKeys() =>
        ServerSaveData.PlayerSaveData.Keys.Union(_playerData.Values.Where(p => !p.PendingAdmission).Select(p => p.AuthKey)).ToArray();

    // Called under the room lock after the native clear and its writer are qualified.
    private bool CommitEncounterClear(ushort index, bool grantStatue = false) {
        if (!TryCommitWorldFlag(index)) return false;
        // Commit all native readers before the first world checkpoint.
        var map = SaveDataMapping.Instance;
        if (map.PersistentBoolIndices.TryGetValue(index, out var key)) {
            if (SaveDataMapping.BattleFlags.TryGetValue(key, out var field)) CommitReader(map.PlayerDataIndices[field]);
            if (SaveDataMapping.BattleBodies.TryGetValue(key, out var body)) CommitReader(map.PersistentBoolIndices[body]);
        }

        void CommitReader(ushort reader) {
            if (TryCommitWorldFlag(reader)) BroadcastWorldFlag(reader);
        }
        if (grantStatue) CommitSharedStatue(ServerSaveData.StatueFor(index, [1]));
        // OnWorldChanged persists console worlds only. Checkpoint the whole
        // hosted win before a subsequent personal-only transaction or reload.
        if (OwnsLocalSaveCampaign) MemberSaveDue = true;
        PublishWorldFlag(index);
        return true;
    }

    private void PublishWorldFlag(ushort index) {
        OnWorldChanged();
        BroadcastWorldFlag(index);
    }

    private void BroadcastWorldFlag(ushort index) {
        foreach (var peer in _playerData.Values)
            _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(index, [1]);
    }

    // SharedProgress's additive Grub counter (MIT, Yesid Robayo), admitted
    // once per T57 bottle under the campaign lock. No increments from raw totals.
    private void CommitGrub(ushort index, PersistentItemKey bottle) {
        var map = SaveDataMapping.Instance;
        var world = ServerSaveData.GlobalSaveData;
        var count = map.PlayerDataIndices["grubsCollected"];
        var pins = map.PlayerDataIndices["scenesGrubRescued"];
        var total = world.TryGetValue(count, out var n) ? BitConverter.ToInt32(n, 0) : 0;
        var scenes = world.TryGetValue(pins, out var list)
            ? (List<string>) EncodeUtil.DecodeSaveDataValue("scenesGrubRescued", list) : new List<string>();
        if (!TryCommitWorldFlag(index)) return;
        world[count] = BitConverter.GetBytes(System.Math.Min(46, total + 1));
        // Native Set Map? waits until the last bottle in the Collector's room.
        var addPin = !scenes.Contains(bottle.SceneName) && map.PersistentBoolVarProperties.Keys
            .Where(key => key.SceneName == bottle.SceneName && SaveDataMapping.IsGrub(key))
            .All(key => ServerSaveData.IsSet(world, map.PersistentBoolIndices[key]));
        if (addPin) {
            scenes.Add(bottle.SceneName);
            world[pins] = EncodeUtil.EncodeSaveDataValue(scenes);
        }
        OnWorldChanged();
        foreach (var peer in _playerData.Values) {
            var sender = _netServer.GetUpdateManagerForClient(peer.Id);
            if (peer.PersonalJournal || !map.TowerBottles.Contains(index)) sender?.SetSaveUpdate(index, [1]);
            sender?.SetSaveUpdate(count, world[count]);
            if (addPin) sender?.SetSaveUpdate(pins, world[pins]);
        }
    }

    // WorldSince049 (HKMultiplayerMOD CharacterData, MIT). Delivery consumes
    // task flowers for current members. Later grave flowers are new local pickups.
    private void CommitFlower(ServerPlayerData writer, ushort index) {
        var map = SaveDataMapping.Instance.PlayerDataIndices;
        if (!ServerSaveData.PlayerSaveData.TryGetValue(writer.AuthKey, out var carrier) ||
            !ServerSaveData.IsSet(carrier, map["hasXunFlower"]) ||
            ServerSaveData.IsSet(carrier, map["xunFlowerBroken"]) || !TryCommitWorldFlag(index)) return;
        foreach (var member in ServerSaveData.PlayerSaveData.Values) {
            member[map["hasXunFlower"]] = [0];
            member[map["xunFlowerBroken"]] = [0];
        }
        PublishWorldFlag(index);
    }

    private void CommitNpcGrant(ushort index, NpcGrant grant, ServerPlayerData writer, byte[] value) {
        var scene = grant.Key.SceneName;
        if (value.Length != 1 || value[0] != 1 ||
            writer.CurrentScene != scene && !writer.OccupiedRoomsVisited.ContainsKey(scene) ||
            !TryCommitWorldFlag(index)) return;

        var changed = CampaignMemberKeys().Where(member => ServerSaveData.GrantNpcAbility(member, grant)).ToHashSet();
        OnWorldChanged();
        var fields = SaveDataMapping.Instance.PlayerDataIndices;
        foreach (var peer in _playerData.Values) {
            if (!changed.Contains(peer.AuthKey)) continue;
            var update = _netServer.GetUpdateManagerForClient(peer.Id);
            update?.SetSaveUpdate(fields[NpcGrant.NailArt], [1]);
            update?.SetSaveUpdate(fields[grant.Ability], [1]);
            var all = fields[NpcGrant.AllNailArts];
            if (ServerSaveData.IsSet(ServerSaveData.PlayerSaveData[peer.AuthKey], all))
                update?.SetSaveUpdate(all, [1]);
        }
        Logger.Info($"[T53] NPC grant index={index} actor={writer.Id} changedMembers={changed.Count}");
    }

    private void OnRoomVisit(ushort id, RoomVisit visit) {
        lock (_roomLock) {
            if (!_playerData.TryGetValue(id, out var player) || visit.Visit <= player.Room.Visit) {
                return;
            }
            if (!string.IsNullOrEmpty(player.CurrentScene)) {
                if (visit.FinalParticipation != null) OnArenaParticipation(id, visit.FinalParticipation);
                if (player.IsSceneHost) {
                    foreach (var terminal in visit.Terminals) {
                        if (terminal.Room != player.Room || terminal.UpdateTypes.Count != 1 ||
                            !terminal.UpdateTypes.Contains(EntityUpdateType.Data) || terminal.GenericData.Count != 1 ||
                            terminal.GenericData[0].Type != EntityComponentType.HealthSnapshot ||
                            EnemyHealthSnapshot.Decode(terminal.GenericData[0]) is not { } health) continue;
                        if (!(health.Dead && IsShadeSlot(terminal.Id)) &&
                            !OrdinarySpawnCatalog.Contains(player.CurrentScene, terminal.Id) &&
                            !SaveDataMapping.Instance.PermanentActors.ContainsSecond((player.CurrentScene, terminal.Id))) continue;
                        OnReliableEntityUpdate(id, terminal);
                    }
                }
                foreach (var rest in visit.Rests) OnRest(id, rest);
                OnClientLeaveScene(id, new ServerPlayerLeaveScene { SceneName = player.CurrentScene });
            }
            if (player.Room.Visit == 0)
                _netServer.GetUpdateManagerForClient(id)?.CompleteLoginRoster(_membershipRevision, _playerData.Count, BossBonus);
            player.MatchOffer = null;
            player.Room = new RoomStamp(visit.Visit, 0, 0);
            player.FinaleSent = false;
            player.TrialDoor = 0;
            if (player.MatchOffer != null) player.MatchOffer.Expires = DateTime.MinValue;
            player.ConsumedContacts.Clear();
            if (!string.IsNullOrEmpty(visit.NewSceneName)) {
                // HKMP publishes an empty visit between gameplay scenes.
                // Consume the approved departure on the next real visit only.
                if (player.DreamDeparture is { } origin && visit.NewSceneName == Finale.Dream &&
                    origin.Origin.Dead(id, origin.Visit)) {
                    if (!_arenaLives.TryGetValue(Finale.Dream, out var climb)) _arenaLives[Finale.Dream] = climb = new();
                    origin.Origin.CarryDeath(id, origin.Visit, climb, visit.Visit);
                }
                player.DreamDeparture = null;
                OnClientEnterScene(id, visit);
            }
        }
    }

    private void OnClientEnterScene(ushort id, ServerPlayerEnterScene playerEnterScene) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received EnterScene data from {id}, but player is not in mapping");
            return;
        }

        var newSceneName = playerEnterScene.NewSceneName;
        if (playerData.CooperativeChallenges && !string.IsNullOrEmpty(newSceneName))
            newSceneName = EnterChallenge(playerData, newSceneName);

        Logger.Info($"Received EnterScene data from ({id}, {playerData.Username}), new scene: {newSceneName}");

        // Store it in their PlayerData object
        playerData.CurrentScene = newSceneName;
        if (newSceneName != BossRoster.Nightmare && !string.IsNullOrEmpty(newSceneName)) _nightmareEntries?.Remove(id);
        if (playerData.PendingAdmission && playerData.Room.Visit != 0 && !string.IsNullOrEmpty(newSceneName)) {
            playerData.PendingAdmission = false;
            var record = CampaignMember(playerData.AuthKey);
            ServerSaveData.AdmissionBoundary(record);
            _netServer.GetUpdateManagerForClient(id)?.TraceSession("member-ready", id, playerData.Room);
            // The world may have advanced after the initial snapshot.
            foreach (var item in record) {
                if (item.Key == SaveDataMapping.Instance.ClosedFlower && !playerData.MatchOffered) continue;
                if (item.Key == WarriorEssence.ReceiptIndex) SendEssenceReceipt(playerData, item.Value);
                else _netServer.GetUpdateManagerForClient(id)?.SetSaveUpdate(item.Key, item.Value);
            }
            OnWorldChanged();
        }
        if (FullSynchronisation && !string.IsNullOrEmpty(newSceneName)) {
            playerData.OccupiedRoomsVisited.TryAdd(newSceneName, 0);
            if (playerData.GhostClaims) RecordGhostVisit(playerData);
            if (CampaignCityVisit.Scenes.Contains(newSceneName)) {
                var index = SaveDataMapping.Instance.PersistentBoolIndices[CampaignCityVisit.Key];
                if (TryCommitWorldFlag(index)) {
                    PublishWorldFlag(index);
                    Logger.Info($"[T58] campaign city arrival by peer={id} scene={newSceneName}");
                }
            }
        }
        playerData.Position = playerEnterScene.Position;
        playerData.Scale = playerEnterScene.Scale;
        playerData.AnimationId = playerEnterScene.AnimationClipId;

        var resumed = FullSynchronisation && playerData.BossParticipants && RejoinChallenge(playerData);
        SendSceneBootstrap(playerData);
        // A login reply can arrive before the guest has registered its chat handler.
        if (playerData.PendingReleaseNotice is { } notice) {
            playerData.PendingReleaseNotice = null;
            SendMessage(id, notice);
        }
        if (playerData.CooperativeChallenges) ConfirmChallengeVisit(playerData);
        if (resumed) SendBossRoster(newSceneName, _arenaLives[newSceneName]);
        if (newSceneName == SaveDataMapping.MineEntrance) SendMinerVisitors();
        if (newSceneName == NailEconomy.Foyer) {
            foreach (var other in _playerData.Values) {
                if (other.Id == id || other.PendingAdmission) continue;
                var board = other.CurrentScene == newSceneName ? NailEconomy.Board(other.TrialDoor) :
                    Array.Find(NailEconomy.Trials, trial => trial.Arena == other.CurrentScene);
                if (board == null) continue;
                SendTrialDoor(playerData, board);
                break;
            }
        }
        if (newSceneName == Finale.Dream && _arenaLives.TryGetValue(newSceneName, out var climb) &&
            climb.Dead(id, playerData.Room.Visit)) SendBossRoster(newSceneName, climb);

        try {
            PlayerEnterSceneEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Error($"Exception thrown while invoking PlayerEnterScene event:\n{e}");
        }
    }

    private bool HasCrystalHeart(ServerPlayerData peer) =>
        ServerSaveData.PlayerSaveData.TryGetValue(peer.AuthKey, out var personal) &&
        ServerSaveData.IsSet(personal, SaveDataMapping.Instance.PlayerDataIndices["hasSuperDash"]);

    // This room's only authored combatant requires a personal ability.
    // Keep the current simulator while eligible, irrespective of position,
    // damage and target. Earlier visitors keep their NPC and room membership.
    private void SendMinerVisitors() {
        var visitors = _playerData.Values.Where(p => p.CurrentScene == SaveDataMapping.MineEntrance);
        var host = visitors.FirstOrDefault(p => p.IsSceneHost);
        if (host == null || !HasCrystalHeart(host)) return;
        _netServer.GetUpdateManagerForClient(host.Id)?.SetEncounter(new EncounterProgress {
            State = SaveDataMapping.Miner, Revision = 1,
            Members = visitors.Where(HasCrystalHeart).Select(p => p.Id).ToArray()
        });
    }

    private void SendTrialDoor(ServerPlayerData peer, NailEconomy.Trial trial) {
        if (!peer.MixedQuests || peer.PendingAdmission || peer.CurrentScene != NailEconomy.Foyer ||
            !ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, SaveDataMapping.Instance.PlayerDataIndices[trial.Opened])) return;
        peer.TrialDoor = trial.Code;
        _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(NailEconomy.TrialDoor,
            Finale.Signal(peer.Gifts.Login, peer.Room, trial.Code));
    }

    private void TransferRoom(string sceneName, ServerPlayerData entering = null) {
        var lease = checked(++_nextLease);
        foreach (var occupant in _playerData.Values.Where(p => p.CurrentScene == sceneName)) {
            occupant.Room = occupant.Room with { Lease = lease };
            if (occupant != entering) SendSceneBootstrap(occupant, true);
        }
    }

    /// <summary>
    /// Method that handles a player entering a scene.
    /// </summary>
    /// <param name="playerData">The ServerPlayerData corresponding to the player.</param>
    /// <param name="transfer">Resume existing room state after a change of simulation owner.</param>
    private void SendSceneBootstrap(ServerPlayerData playerData, bool transfer = false) {
        var enterSceneList = new List<ClientPlayerEnterScene>();
        var alreadyPlayersInScene = false;

        // Edge case where the scene of the player is empty (uninitialized) and we don't want to match with other
        // uninitialized players. Otherwise, it causes issues where other parts of the player data for other players
        // could be null and result in NREs further down the line
        if (string.IsNullOrEmpty(playerData.CurrentScene)) {
            _netServer.GetUpdateManagerForClient(playerData.Id)?.AddPlayerAlreadyInSceneData(
                enterSceneList
            );
            return;
        }

        foreach (var idPlayerDataPair in _playerData) {
            // Skip source player
            if (idPlayerDataPair.Key == playerData.Id) {
                continue;
            }

            var otherPlayerData = idPlayerDataPair.Value;

            // Send the packet to all clients on the new scene
            // to indicate that this client has entered their scene
            if (otherPlayerData.CurrentScene.Equals(playerData.CurrentScene)) {
                Logger.Debug($"Sending EnterScene data to {idPlayerDataPair.Key}");

                if (!transfer) {
                    _netServer.GetUpdateManagerForClient(idPlayerDataPair.Key)?.AddPlayerEnterSceneData(
                        playerData.Id,
                        playerData.Username,
                        playerData.Position,
                        playerData.Scale,
                        playerData.Team,
                        playerData.SkinId,
                        playerData.AnimationId, FullSynchronisation ? playerData.Room.Visit : 0
                    );
                }

                Logger.Debug($"Sending that {idPlayerDataPair.Key} is already in scene to {playerData.Id}");

                alreadyPlayersInScene = true;
                if (FullSynchronisation && !transfer) {
                    playerData.Room = otherPlayerData.Room with { Visit = playerData.Room.Visit };
                }

                // Also send a packet to the client that switched scenes,
                // notifying that these players are already in this new scene.
                ClientPlayerEnterScene member = FullSynchronisation
                    ? new RoomPlayerEnter { Visit = otherPlayerData.Room.Visit }
                    : new ClientPlayerEnterScene();
                member.Id = otherPlayerData.Id;
                member.Username = otherPlayerData.Username;
                member.Position = otherPlayerData.Position;
                member.Scale = otherPlayerData.Scale;
                member.Team = otherPlayerData.Team;
                member.SkinId = otherPlayerData.SkinId;
                member.AnimationClipId = otherPlayerData.AnimationId;
                enterSceneList.Add(member);
            }
        }

        if (FullSynchronisation && !transfer && alreadyPlayersInScene &&
            playerData.CurrentScene == SaveDataMapping.MineEntrance && HasCrystalHeart(playerData) &&
            !ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, SaveDataMapping.Instance.PersistentBoolIndices[SaveDataMapping.Myla]) &&
            _playerData.Values.FirstOrDefault(p => p.IsSceneHost && p.CurrentScene == playerData.CurrentScene) is { } prior &&
            !HasCrystalHeart(prior)) {
            // The first visitor with a hostile Myla starts that simulation.
            // An ineligible visitor cannot run it. Reuse room handover.
            prior.IsSceneHost = false;
            playerData.IsSceneHost = true;
            TransferRoom(playerData.CurrentScene, playerData);
            // The previous eligible visitor may have left a wound while
            // an earlier-stage visitor kept the room loaded. Promote the
            // existing replica instead of publishing a fresh full-health one.
            transfer = _entityData.TryGetValue(new ServerEntityKey(playerData.CurrentScene, SaveDataMapping.MinerSlot),
                out var miner) && miner.Health != null;
        }

        var entitySpawnList = new List<EntitySpawn>();
        var entityUpdateList = new List<EntityUpdate>();
        var reliableEntityUpdateList = new List<ReliableEntityUpdate>();

        if (FullSynchronisation) {
            foreach (var keyDataPair in _entityData) {
                var entityKey = keyDataPair.Key;

                // Check which entities are actually in the scene that the player is entering
                if (!entityKey.Scene.Equals(playerData.CurrentScene) || IsRetiredShade(entityKey.Scene, entityKey.EntityId)) {
                    continue;
                }

                var entityData = keyDataPair.Value;
                if (entityData.Spawned) {
                    Logger.Info(
                        $"Sending that entity '{entityKey.EntityId}' has spawned in the scene to '{playerData.Id}'");

                    var entitySpawn = new EntitySpawn {
                        Id = entityKey.EntityId,
                        SpawningType = entityData.SpawningType,
                        SpawnedType = entityData.SpawnedType, ArenaMember = entityData.ArenaMember
                    };

                    entitySpawnList.Add(entitySpawn);
                }

                Logger.Info($"Sending that entity '{entityKey.EntityId}' is already in scene to '{playerData.Id}'");

                // A replica can already have destroyed its native object after a live death.
                // Only the committed outcome is needed by a joining or promoted client.
                if (entityData.TerminalHealth is { } terminal) {
                    reliableEntityUpdateList.Add(new ReliableEntityUpdate {
                        Id = entityKey.EntityId, Epoch = terminal.Epoch,
                        UpdateTypes = { EntityUpdateType.Data },
                        GenericData = { terminal.Encode() }
                    });
                    continue;
                }

                var entityUpdate = new EntityUpdate {
                    Id = entityKey.EntityId, Epoch = ServerSaveData.OrdinaryWorld.Life(playerData.CurrentScene, entityKey.EntityId).Epoch
                };

                if (entityData.Position != null) {
                    entityUpdate.UpdateTypes.Add(EntityUpdateType.Position);
                    entityUpdate.Position = entityData.Position;
                }

                if (!entityData.Scale.IsEmpty) {
                    entityUpdate.UpdateTypes.Add(EntityUpdateType.Scale);
                    entityUpdate.Scale.Merge(entityData.Scale);
                }

                if (entityData.AnimationId.HasValue) {
                    entityUpdate.UpdateTypes.Add(EntityUpdateType.Animation);

                    entityUpdate.AnimationId = entityData.AnimationId.Value;
                    entityUpdate.AnimationWrapMode = entityData.AnimationWrapMode;
                }

                var reliableEntityUpdate = new ReliableEntityUpdate {
                    Id = entityKey.EntityId, Epoch = ServerSaveData.OrdinaryWorld.Life(playerData.CurrentScene, entityKey.EntityId).Epoch
                };

                if (entityData.Target.Revision != 0) {
                    reliableEntityUpdate.UpdateTypes.Add(EntityUpdateType.Target);
                    reliableEntityUpdate.Target = ValidTarget(entityData.Target, playerData.CurrentScene);
                }

                if (entityData.IsActive.HasValue) {
                    reliableEntityUpdate.UpdateTypes.Add(EntityUpdateType.Active);
                    reliableEntityUpdate.IsActive = entityData.IsActive.Value;
                }

                if (entityData.GenericData.Count > 0) {
                    reliableEntityUpdate.UpdateTypes.Add(EntityUpdateType.Data);
                    reliableEntityUpdate.GenericData.AddRange(entityData.GenericData.Select(data =>
                        data.Type == EntityComponentType.HealthSnapshot && entityData.Health?.BossDamage != null
                            ? entityData.Health.Encode()
                            : new EntityNetworkData { Type = data.Type, Packet = data.Packet }));
                }

                if (entityData.HostFsmData.Count > 0) {
                    reliableEntityUpdate.UpdateTypes.Add(EntityUpdateType.HostFsm);

                    foreach (var pair in entityData.HostFsmData) {
                        var copy = new EntityHostFsmData();
                        copy.MergeData(pair.Value);
                        reliableEntityUpdate.HostFsmData[pair.Key] = copy;
                    }
                }

                entityUpdateList.Add(entityUpdate);
                reliableEntityUpdateList.Add(reliableEntityUpdate);
            }

            if (!transfer && !alreadyPlayersInScene) {
                var lease = checked(++_nextLease);
                playerData.Room = new RoomStamp(playerData.Room.Visit, lease, lease);
                Logger.Debug($"No players already in scene, making {playerData.Id} the scene host");
                playerData.IsSceneHost = true;
            }
        }

        _encounters.TryGetValue(playerData.CurrentScene, out var encounter);
        _netServer.GetUpdateManagerForClient(playerData.Id)?.AddPlayerAlreadyInSceneData(
            enterSceneList,
            entitySpawnList,
            entityUpdateList,
            reliableEntityUpdateList,
            playerData.IsSceneHost, playerData.Room, transfer, encounter, ServerSaveData.OrdinaryWorld.Baseline(playerData.CurrentScene), playerData.Id
        );
        if (playerData.CurrentScene == "Abyss_10")
            _netServer.GetUpdateManagerForClient(playerData.Id)?.TraceSession(
                playerData.IsSceneHost ? "dish-owner" : "dish-peer", playerData.Id, playerData.Room, enterSceneList.Count);
        if (playerData.CooperativeChallenges && playerData.CurrentScene.Contains("#") &&
            RunOf(playerData.AuthKey) is { } run && run.Room == playerData.CurrentScene)
            _netServer.GetUpdateManagerForClient(playerData.Id)?.TraceSession(
                playerData.IsSceneHost ? "run-owner" : "run-peer", playerData.Id, playerData.Room,
                enterSceneList.Count, FormattableString.Invariant($" run={run.Id} tier={run.Tier} stage={run.Stage}"));
        if (ServerSaveData.TeammateShadeRecovery) SendShades(playerData);
        if (playerData.BossParticipants &&
            _arenaLives.TryGetValue(playerData.CurrentScene, out var lives)) {
            _netServer.GetUpdateManagerForClient(playerData.Id)?.SetBossRoster(lives.Roster(playerData.Id, playerData.Room));
        }
    }

    /// <summary>
    /// Callback method for when a player leaves a scene.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="playerLeaveScene">The leave scene data for the player.</param>
    private void OnClientLeaveScene(ushort id, ServerPlayerLeaveScene playerLeaveScene) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received LeaveScene data from {id}, but player is not in mapping");
            return;
        }

        var room = playerData.CurrentScene;
        if (FullSynchronisation && room != playerLeaveScene.SceneName &&
            GodhomeDoor.Native(room) != playerLeaveScene.SceneName) return;
        HandlePlayerLeaveScene(playerData, false, sceneName: FullSynchronisation ? room : playerLeaveScene.SceneName);

        try {
            PlayerLeaveSceneEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Error($"Exception thrown while invoking PlayerLeaveScene event:\n{e}");
        }
    }

    /// <summary>
    /// Callback method for when a player update is received.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="playerUpdate">The PlayerUpdate packet data.</param>
    private void OnPlayerUpdate(ushort id, PlayerUpdate playerUpdate) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received PlayerUpdate data, but player with ID {id} is not in mapping");
            return;
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.Position)) {
            playerData.Position = playerUpdate.Position;

            SendDataInSameScene(
                id,
                playerData.CurrentScene,
                otherId => {
                    _netServer.GetUpdateManagerForClient(otherId)?
                        .UpdatePlayerPosition(id, playerUpdate.Position, playerUpdate.RidingLift);
                }
            );
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.Scale)) {
            playerData.Scale = playerUpdate.Scale;

            SendDataInSameScene(
                id,
                playerData.CurrentScene,
                otherId => { _netServer.GetUpdateManagerForClient(otherId)?.UpdatePlayerScale(id, playerUpdate.Scale); }
            );
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.MapPosition)) {
            playerData.MapPosition = playerUpdate.MapPosition;

            // If the player does not have an active map icon, we do not send the map position update
            if (!playerData.HasMapIcon) {
                return;
            }

            // If the map icons need to be broadcast, we add the data to the next packet
            if (InternalServerSettings.MapVisibility != 0) {
                foreach (var idPlayerDataPair in _playerData) {
                    if (idPlayerDataPair.Key == id) {
                        continue;
                    }

                    _netServer.GetUpdateManagerForClient(idPlayerDataPair.Key)?
                        .UpdatePlayerMapPosition(id, playerUpdate.MapPosition);
                }
            }
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.Animation)) {
            var animationInfos = playerUpdate.AnimationInfos;

            // Check whether there is any animation info to be stored
            if (animationInfos.Count != 0) {
                // Find the last animation clip that is not a custom clip to set as the players animation ID
                // Since that is the last clip that the player updated
                for (var i = animationInfos.Count - 1; i >= 0; i--) {
                    var clipId = animationInfos[i].ClipId;
                    if (clipId < (ushort) AnimationClip.DashEnd) {
                        playerData.AnimationId = clipId;
                        if (playerData.MatchOffer != null && !Seated(playerData)) playerData.MatchOffer = null;
                        break;
                    }
                }

                // Set the animation data for each player in the same scene
                SendDataInSameScene(
                    id,
                    playerData.CurrentScene,
                    otherId => {
                        foreach (var animationInfo in animationInfos) {
                            _netServer.GetUpdateManagerForClient(otherId)?.UpdatePlayerAnimation(
                                id,
                                animationInfo.ClipId,
                                animationInfo.Frame,
                                animationInfo.EffectInfo
                            );
                        }
                    }
                );
            }
        }
    }

    /// <summary>
    /// Callback method for when a player map update is received from a player.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="playerMapUpdate">The PlayerMapUpdate packet data.</param>
    private void OnPlayerMapUpdate(ushort id, PlayerMapUpdate playerMapUpdate) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received PlayerMapUpdate data, but player with ID {id} is not in mapping");
            return;
        }

        playerData.HasMapIcon = playerMapUpdate.HasIcon;

        foreach (var idPlayerDataPair in _playerData) {
            if (idPlayerDataPair.Key == id) {
                continue;
            }

            _netServer.GetUpdateManagerForClient(idPlayerDataPair.Key)?
                .UpdatePlayerMapIcon(id, playerData.HasMapIcon);

            if (playerData.HasMapIcon && playerData.MapPosition != null) {
                // If the player now has a map icon, we also send the map position
                _netServer.GetUpdateManagerForClient(idPlayerDataPair.Key)?
                    .UpdatePlayerMapPosition(id, playerData.MapPosition);
            }
        }
    }
    
    /// <summary>
    /// Callback method for when an entity spawn is received from a player.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="entitySpawn">The EntitySpawn packet data.</param>
    private void OnEntitySpawn(ushort id, EntitySpawn entitySpawn) {
        if (!FullSynchronisation) {
            return;
        }

        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Info($"Received EntitySpawn data, but player with ID {id} is not in mapping");
            return;
        }

        // If the player is not the scene host, ignore this data
        if (!playerData.IsSceneHost) {
            return;
        }
        
        if (IsShadeSlot(entitySpawn.Id) || entitySpawn.Id >= OrdinarySpawnCatalog.Authored || playerData.Room.Lease == 0 || entitySpawn.Room != playerData.Room) {
            return;
        }

        // Create the key for the entity data
        var serverEntityKey = new ServerEntityKey(
            playerData.CurrentScene,
            entitySpawn.Id
        );
        
        // Check with the created key whether we have an existing entry
        if (!_entityData.TryGetValue(serverEntityKey, out var entityData)) {
            // If the entry for this entity did not yet exist, we insert a new one
            entityData = new ServerEntityData();
            _entityData[serverEntityKey] = entityData;
        }
        
        Logger.Info($"Received EntitySpawn from {id}, with entity {entitySpawn.Id}, {entitySpawn.SpawningType}, {entitySpawn.SpawnedType}");

        entityData.Spawned = true;
        entityData.ArenaMember = entitySpawn.ArenaMember;
        entityData.SpawningType = entitySpawn.SpawningType;
        entityData.SpawnedType = entitySpawn.SpawnedType;
        
        SendDataInSameScene(
            id,
            playerData.CurrentScene,
            otherId => {
                _netServer.GetUpdateManagerForClient(otherId)?.SetEntitySpawn(
                    entitySpawn.Id,
                    entitySpawn.SpawningType,
                    entitySpawn.SpawnedType, entitySpawn.ArenaMember
                );
            }
        );
    }

    /// <summary>
    /// Callback method for when an entity update is received from a player.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="entityUpdate">The EntityUpdate packet data.</param>
    private void OnEntityUpdate(ushort id, EntityUpdate entityUpdate) {
        if (!FullSynchronisation) {
            return;
        }

        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received EntityUpdate data, but player with ID {id} is not in mapping");
            return;
        }
        if (!playerData.IsSceneHost) {
            return;
        }
        
        if (playerData.Room.Lease == 0 || entityUpdate.Room != playerData.Room || IsRetiredShade(playerData.CurrentScene, entityUpdate.Id) ||
            SaveDataMapping.HostileMiner(playerData.CurrentScene, entityUpdate.Id) && !HasCrystalHeart(playerData)) {
            return;
        }

        var life = entityUpdate.Id >= OrdinarySpawnCatalog.Authored
            ? ServerSaveData.OrdinaryWorld.Life(playerData.CurrentScene, entityUpdate.Id) : default;
        if (entityUpdate.Epoch != life.Epoch) {
            Logger.Info($"[T18] obsolete scene={playerData.CurrentScene} id={entityUpdate.Id} epoch={entityUpdate.Epoch} current={life.Epoch}");
            return;
        }

        // Create the key for the entity data
        var serverEntityKey = new ServerEntityKey(
            playerData.CurrentScene,
            entityUpdate.Id
        );
        
        // Check with the created key whether we have an existing entry
        if (!_entityData.TryGetValue(serverEntityKey, out var entityData)) {
            // If the entry for this entity did not yet exist, we insert a new one
            entityData = new ServerEntityData();
            _entityData[serverEntityKey] = entityData;
        }

        if (entityData.Positions.Accept(entityUpdate)) {
            SendDataInSameScene(
                id,
                playerData.CurrentScene,
                otherId => {
                    _netServer.GetUpdateManagerForClient(otherId)?.UpdateEntityPosition(
                        entityUpdate.Id,
                        entityUpdate.Position
                    );
                }
            );

            entityData.Position = entityUpdate.Position;
        }

        if (entityUpdate.UpdateTypes.Contains(EntityUpdateType.Scale)) {
            SendDataInSameScene(
                id,
                playerData.CurrentScene,
                otherId => {
                    _netServer.GetUpdateManagerForClient(otherId)?.UpdateEntityScale(
                        entityUpdate.Id,
                        entityUpdate.Scale
                    );
                }
            );

            entityData.Scale.Merge(entityUpdate.Scale);
        }

        if (entityUpdate.UpdateTypes.Contains(EntityUpdateType.Animation)) {
            SendDataInSameScene(
                id,
                playerData.CurrentScene,
                otherId => {
                    _netServer.GetUpdateManagerForClient(otherId)?.UpdateEntityAnimation(
                        entityUpdate.Id,
                        entityUpdate.AnimationId,
                        entityUpdate.AnimationWrapMode
                    );
                }
            );

            entityData.AnimationId = entityUpdate.AnimationId;
            entityData.AnimationWrapMode = entityUpdate.AnimationWrapMode;
        }
    }

    private EntityTarget ValidTarget(EntityTarget target, string scene) =>
        target.Visit != 0 && _playerData.TryGetValue(target.Peer, out var member) &&
        member.CurrentScene == scene && member.Room.Visit == target.Visit
            ? target : new EntityTarget(target.Revision, 0, 0);

    /// <summary>
    /// Callback method for when a reliable entity update is received from a player.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="entityUpdate">The ReliableEntityUpdate packet data.</param>
    private void OnReliableEntityUpdate(ushort id, ReliableEntityUpdate entityUpdate) {
        if (!FullSynchronisation) {
            return;
        }

        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received ReliableEntityUpdate data, but player with ID {id} is not in mapping");
            return;
        }

        if (playerData.Room.Lease == 0 || entityUpdate.Room != playerData.Room || IsRetiredShade(playerData.CurrentScene, entityUpdate.Id) ||
            SaveDataMapping.HostileMiner(playerData.CurrentScene, entityUpdate.Id) && !HasCrystalHeart(playerData)) {
            return;
        }

        var life = entityUpdate.Id >= OrdinarySpawnCatalog.Authored
            ? ServerSaveData.OrdinaryWorld.Life(playerData.CurrentScene, entityUpdate.Id) : default;
        if (entityUpdate.Epoch != life.Epoch) {
            Logger.Info($"[T18] obsolete scene={playerData.CurrentScene} id={entityUpdate.Id} epoch={entityUpdate.Epoch} current={life.Epoch}");
            return;
        }

        // Create the key for the entity data
        var serverEntityKey = new ServerEntityKey(
            playerData.CurrentScene,
            entityUpdate.Id
        );

        // Check with the created key whether we have an existing entry
        if (!_entityData.TryGetValue(serverEntityKey, out var entityData)) {
            // If the entry for this entity did not yet exist, we insert a new one
            entityData = new ServerEntityData();
            _entityData[serverEntityKey] = entityData;
        }
        
        if (playerData.IsSceneHost && entityUpdate.UpdateTypes.Contains(EntityUpdateType.Target) &&
            entityUpdate.Target.Revision > entityData.Target.Revision) {
            var target = ValidTarget(entityUpdate.Target, playerData.CurrentScene);
            entityData.Target = target;
            SendDataInSameScene(id, playerData.CurrentScene, other =>
                _netServer.GetUpdateManagerForClient(other)?.UpdateEntityTarget(entityUpdate.Id, target));
        }

        if (playerData.IsSceneHost && entityUpdate.UpdateTypes.Contains(EntityUpdateType.Active)) {
            SendDataInSameScene(
                id,
                playerData.CurrentScene,
                otherId => {
                    _netServer.GetUpdateManagerForClient(otherId)?.UpdateEntityIsActive(
                        entityUpdate.Id,
                        entityUpdate.IsActive
                    );
                }
            );

            entityData.IsActive = entityUpdate.IsActive;
        }

        if (entityUpdate.UpdateTypes.Contains(EntityUpdateType.Data)) {
            if (playerData.CurrentScene == BossRoster.SentinelRoom &&
                (!_arenaLives.TryGetValue(playerData.CurrentScene, out var participants) ||
                 !participants.Survivors.Contains((playerData.Id, playerData.Room.Visit))))
                entityUpdate.GenericData.RemoveAll(data => data.Type == EntityComponentType.NativeStrike);
            // Dispatch is server-only. Never forward or cache a client-authored dispatch.
            entityUpdate.GenericData.RemoveAll(data => data.Type == EntityComponentType.OwnedContact ||
                data.Type == EntityComponentType.HazardRespawn && data.Packet.Length != 2);
            if (!playerData.IsSceneHost) {
                entityUpdate.GenericData.RemoveAll(data => data.Type is EntityComponentType.FsmActivation or
                    EntityComponentType.Velocity or EntityComponentType.GravityScale or EntityComponentType.Collider or
                    EntityComponentType.ChildrenActivation or EntityComponentType.HazardRespawn);
            }
            entityUpdate.GenericData.RemoveAll(data => data.Type == EntityComponentType.PooledTrail &&
                (!playerData.IsSceneHost || playerData.CurrentScene is not (BossRoster.Nightmare or "GG_Grimm_Nightmare") ||
                    !data.ValidPooledTrail(playerData.Room.Lease)));
            entityUpdate.GenericData.RemoveAll(data => data.Type == EntityComponentType.DetachedFlight &&
                (!playerData.IsSceneHost || !BossRoster.HornetFight(playerData.CurrentScene) ||
                    !data.AcceptDetachedFlight(playerData.Room.Lease, false, ref entityData.DetachedFlightStamp)));
            entityUpdate.GenericData.RemoveAll(data => data.Type == EntityComponentType.Invincibility &&
                (!playerData.IsSceneHost || !data.AcceptProtection(playerData.Room.Lease, false, ref entityData.ProtectionStamp)));
            var previousHealth = entityData.Health;
            entityUpdate.GenericData.RemoveAll(data => data.Type == EntityComponentType.HealthSnapshot
                && (life.Dead || !entityData.AcceptHealth(data, playerData.CurrentScene, playerData.IsSceneHost, playerData.Room.Lease, (actor, count) => {
                    if (actor == id || !_playerData.TryGetValue(actor, out var attacker)
                        || !attacker.OccupiedRoomsVisited.ContainsKey(playerData.CurrentScene)) return;
                    _netServer.GetUpdateManagerForClient(actor)?.AddConfirmedNails(count);
                }, entityUpdate.Id, life.Epoch)));
            if (entityData.Health is { } settled && settled != previousHealth && entityData.PendingContacts.Count > 0) {
                var pending = entityData.PendingContacts;
                var previousCount = pending.Count;
                var landed = pending.Peek();
                if (landed.Receipt == settled.ContactReceipt && landed.VisitorHit &&
                    landed.RequestsStatus &&
                    _playerData.TryGetValue(landed.Owner, out var caster) && caster.CharacterRecords &&
                    caster.CurrentScene == playerData.CurrentScene && caster.Room == landed.Room) {
                    landed.ContactIndex = !settled.Dead && !settled.Returned && previousHealth != null &&
                        settled.Hp < previousHealth.Hp ? OwnedContact.Confirmed : OwnedContact.Blocked;
                    _netServer.GetUpdateManagerForClient(landed.Owner)?.AddEntityData(entityUpdate.Id,
                        new List<EntityNetworkData> { landed.Dispatch() });
                }
                while (pending.Count > 0 && (pending.Peek().Receipt == settled.ContactReceipt ||
                    settled.Dead || settled.Returned || pending.Peek().Release != settled.Release)) pending.Dequeue();
                if (pending.Count > 0 && pending.Count != previousCount) DispatchContact(serverEntityKey, entityData);
            }
            // The native corpse survives a departure before pickup. Commit
            // that world fact on the same leased terminal as the live death.
            // Native EnemyDeathEffects writes SceneData without going through
            // an FSM switch. Only an accepted scene-owner terminal can commit it.
            if (playerData.IsSceneHost && entityData.TerminalHealth is { Dead: true } death && death != previousHealth &&
                (SaveDataMapping.Instance.PermanentActors.TryGetValue((playerData.CurrentScene, entityUpdate.Id), out var key) ||
                 SaveDataMapping.HostileMiner(playerData.CurrentScene, entityUpdate.Id))) {
                var index = SaveDataMapping.Instance.PersistentBoolIndices[key ?? SaveDataMapping.Myla];
                if (TryCommitWorldFlag(index)) PublishWorldFlag(index);
            }
            if (playerData.CurrentScene == OrdinaryArenaScenes.LurkerRoom && playerData.IsSceneHost &&
                entityData.TerminalHealth is { } defeat && defeat != previousHealth &&
                _encounters.TryGetValue(playerData.CurrentScene, out var battle) &&
                !battle.Activated && battle.State == "Start" && battle.Members.Contains(entityUpdate.Id))
                RecordEncounter(playerData, battle with {
                    Activated = true, Remaining = 0, Revision = checked(battle.Revision + 1)
                }, battle, false);
            if (ServerSaveData.TeammateShadeRecovery && entityData.Health is { Dead: true } terminalShade && terminalShade != previousHealth)
                CommitShadeTerminal(playerData, entityUpdate.Id);
            if (entityData.Health is { } accepted && accepted != previousHealth && OrdinarySpawnCatalog.Contains(playerData.CurrentScene, entityUpdate.Id)
                && (accepted.Dead || accepted.Progress is { } wound && wound != life.Progress &&
                    (life.Hp > 0 || wound.Current < wound.Maximum) ||
                    accepted.Progress == null && accepted.Revision > 1 && accepted.Hp != previousHealth?.Hp && accepted.Hp != life.Hp)) {
                var world = ServerSaveData.OrdinaryWorld;
                bool recorded;
                lock (world) recorded = world.Record(playerData.CurrentScene, entityUpdate.Id, new SpawnLife(life.Epoch, accepted.Dead, accepted.Hp) { Progress = accepted.Progress });
                if (recorded) {
                    OnWorldChanged();
                    Logger.Info($"[T18] commit hp={accepted.Hp} scene={playerData.CurrentScene} pathId={entityUpdate.Id - OrdinarySpawnCatalog.Authored} epoch={life.Epoch} lease={playerData.Room.Lease} rev={accepted.Revision}");
                }
            }
            SendDataInSameScene(
                id,
                playerData.CurrentScene,
                otherId => {
                    _netServer.GetUpdateManagerForClient(otherId)?.AddEntityData(
                        entityUpdate.Id,
                        entityUpdate.GenericData
                    );
                }
            );

            void ReplaceExistingDataWithSameType(EntityComponentType type, Packet data) {
                var existingData = entityData.GenericData.Find(
                    d => d.Type == type
                );
                // HazardRespawnComponent ignores a lower step. Apply the
                // same ordering to late-entry and promotion snapshots. The
                // active flag can legitimately change at the current step.
                if (type == EntityComponentType.HazardRespawn && existingData != null &&
                    data.ToArray()[0] < existingData.Packet.ToArray()[0]) return;
                if (existingData == null) {
                    entityData.GenericData.Add(new EntityNetworkData {
                        Type = type,
                        Packet = data
                    });
                } else {
                    existingData.Packet = data;
                }
            }

            foreach (var updateData in entityUpdate.GenericData) {
                // Neither contact requests nor emitted hazards may replay on late entry or promotion.
                if (updateData.Type > EntityComponentType.Death &&
                    updateData.Type is not (EntityComponentType.NativeStrike or EntityComponentType.PooledTrail)) {
                    ReplaceExistingDataWithSameType(updateData.Type, updateData.Packet);
                }
            }
        }

        if (playerData.IsSceneHost && entityUpdate.UpdateTypes.Contains(EntityUpdateType.HostFsm)) {
            foreach (var pair in entityUpdate.HostFsmData) {
                var fsmIndex = pair.Key;
                var data = pair.Value;

                if (!entityData.HostFsmData.TryGetValue(fsmIndex, out var existingData)) {
                    existingData = new EntityHostFsmData();
                    entityData.HostFsmData[fsmIndex] = existingData;
                }

                existingData.MergeData(data);
                
                SendDataInSameScene(
                    id,
                    playerData.CurrentScene,
                    otherId => {
                        _netServer.GetUpdateManagerForClient(otherId)?.AddEntityHostFsmData(
                            entityUpdate.Id,
                            fsmIndex,
                            data
                        );
                    }
                );
            }
        }
    }

    /// <summary>
    /// Callback method for when a player disconnect is received.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    private void OnPlayerDisconnect(ushort id) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received PlayerDisconnect data, but player with ID {id} is not in mapping");
            return;
        }

        _netServer.GetUpdateManagerForClient(id)?.TraceSession("peer-left", id);
        Logger.Info($"Received PlayerDisconnect data from ({id}, {playerData.Username})");

        ProcessPlayerDisconnect(id);
    }

    /// <summary>
    /// Internal method for disconnecting a player with the given ID for the given reason.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="reason">The reason for the disconnect.</param>
    public void InternalDisconnectPlayer(ushort id, DisconnectReason reason) {
        if (reason == DisconnectReason.Kicked && _playerData.TryGetValue(id, out var player))
            lock (_removedGuests) _removedGuests.Add(player.AuthKey);
        _netServer.GetUpdateManagerForClient(id)?.SetDisconnect(reason);

        ProcessPlayerDisconnect(id);
    }

    /// <summary>
    /// Handle a player leaving a scene by transition, disconnect or timeout.
    /// </summary>
    /// <param name="playerData">The connection's player record, retained through disconnect cleanup.</param>
    /// <param name="disconnected">Whether the player disconnected from the server.</param>
    /// <param name="timeout">Whether the disconnect was due to connection timeout.</param>
    /// <param name="sceneName">The name of the scene that the player left (if known from a received packet), or null
    /// if no such name is known.</param>
    private void HandlePlayerLeaveScene(ServerPlayerData playerData, bool disconnected, bool timeout = false, string sceneName = null) {
        var id = playerData.Id;
        sceneName ??= playerData.CurrentScene;

        if (!disconnected && sceneName.Length == 0) {
            Logger.Warn($"Handling player leave scene for ID {id}, but there was no last scene registered");
            return;
        }
        
        Logger.Info($"Handling player leave scene (dc: {disconnected}) for ID {id}, left scene: {sceneName}");

        // If the current scene of the player is the one being left, we can set it to an empty string
        // It can happen that enter scene data arrives earlier than the leave scene packet, in which case this will
        // not be true, and we don't want to set the current scene (which is now already something else) to empty
        CombatLeave(playerData, sceneName);
        if (_decision?.Initiator == id) PublishDecision(StoryBallot.Outcome.Rejected);
        if (sceneName == BossRoster.Nightmare) _nightmareEntries?.Remove(id);
        if (playerData.CurrentScene == sceneName) {
            playerData.CurrentScene = "";
        }

        if (sceneName == ShadeRoster.RitualRoom) RevealShade(playerData);
        if (playerData.NpcDeparture is { } departure) {
            playerData.NpcDeparture = null;
            BroadcastWorldFlag(departure);
        }

        var leavingHost = playerData.IsSceneHost;
        var successor = leavingHost && sceneName == SaveDataMapping.MineEntrance
            ? _playerData.Values.FirstOrDefault(p => p.CurrentScene == sceneName && p.Id != id && HasCrystalHeart(p))
            : null;
        var username = playerData.Username;
        _arenaLives.TryGetValue(sceneName, out var lives);
        if (FullSynchronisation) LeaveChallenge(playerData, sceneName, lives, disconnected);

        // A Knight dying never revokes an existing lease. When the simulator
        // actually leaves mid-attempt, choose a surviving visit, not whichever
        // spectator happened to be enumerated first. On a wipe the ordinary
        // empty-room or retry bootstrap below still owns the next generation.
        if (leavingHost && lives is { Living: > 0 }) {
            successor ??= _playerData.Values.FirstOrDefault(p => p.Id != id &&
                p.CurrentScene == sceneName && !p.PendingAdmission &&
                lives.Entered(p.Id, p.Room.Visit) && !lives.Dead(p.Id, p.Room.Visit));
        }

        // Keep track of whether the scene that the player has left is now empty
        var isSceneNowEmpty = true;

        foreach (var idPlayerDataPair in _playerData) {
            if (idPlayerDataPair.Key == id) {
                continue;
            }

            var otherPlayerData = idPlayerDataPair.Value;
            if (disconnected) {
                _netServer.GetUpdateManagerForClient(idPlayerDataPair.Key)?.AddPlayerDisconnectData(id, username, timeout);
            }
            
            // Send a packet to all clients in the scene that the player has left their scene
            if (otherPlayerData.CurrentScene == sceneName) {
                Logger.Info($"Sending leave scene packet to {idPlayerDataPair.Key}");

                // We have now found at least one player that is still in this scene
                isSceneNowEmpty = false;

                var updateManager = _netServer.GetUpdateManagerForClient(idPlayerDataPair.Key);

                // We check if the player is the scene host, which will never be the case if FullSync is disabled
                if (playerData.IsSceneHost && (successor == null || successor == otherPlayerData)) {
                    // If the leaving player was the scene host, we can make this player the new scene host
                    // Reset the scene host variable in the leaving player, so only a single other player
                    // becomes the scene host
                    playerData.IsSceneHost = false;
                    
                    // Also set the player data of the new scene host
                    otherPlayerData.IsSceneHost = true;
                    
                    Logger.Info($"  {idPlayerDataPair.Key} has become scene host");
                }

                if (!disconnected) {
                    updateManager.AddPlayerLeaveSceneData(id, GodhomeDoor.Native(sceneName));
                }
            }
        }

        if (FullSynchronisation) {
            // In case there were no other players to make scene host, we still need to reset the leaving
            // player's status of scene host
            playerData.IsSceneHost = false;

            var failed = disconnected && FailAbandonedArena(sceneName);
            if (leavingHost && !isSceneNowEmpty && !failed) TransferRoom(sceneName);
            if (!isSceneNowEmpty && sceneName == SaveDataMapping.MineEntrance) SendMinerVisitors();
            if (leavingHost && !isSceneNowEmpty)
                foreach (var entry in _entityData.Where(e => e.Key.Scene == sceneName && e.Value.PendingContacts.Count > 0))
                    DispatchContact(entry.Key, entry.Value);
            if (!failed && !isSceneNowEmpty && lives != null) SendBossRoster(sceneName, lives);
            // If the scene is now empty, we can remove all data from stored entities in that scene
            if (isSceneNowEmpty) {
                Logger.Info($"[T18] empty scene={sceneName} generation={playerData.Room.Generation}");
                _encounters.Remove(sceneName);
                _arenaLives.Remove(sceneName);
                if (ServerSaveData.TeammateShadeRecovery) _shadeSlots.Remove(sceneName);
                foreach (var participant in _playerData.Values) {
                    participant.OccupiedRoomsVisited.TryRemove(sceneName, out _);
                }
                foreach (var keyDataPair in _entityData) {
                    if (keyDataPair.Key.Scene == sceneName) {
                        _entityData.TryRemove(keyDataPair.Key, out _);
                    }
                }
            }
        }

    }

    /// <summary>
    /// Process a disconnect for the player with the given ID.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="timeout">Whether this player timed out or disconnected normally.</param>
    private void ProcessPlayerDisconnect(ushort id, bool timeout = false) {
        if (!timeout) {
            // If this isn't a timeout, then we need to propagate this packet to the NetServer
            _netServer.OnClientDisconnect(id);
        }

        ServerPlayerData playerData;
        lock (_roomLock) {
            if (!_playerData.TryRemove(id, out playerData)) {
                return;
            }
            PublishDecision(StoryBallot.Outcome.Rejected);
            _nightmareEntries?.Remove(id);
            PublishPopulation();
            HandlePlayerLeaveScene(playerData, true, timeout);
            if (playerData.CooperativeChallenges && RunOf(playerData.AuthKey) is { } run)
                LeaveRun(run, playerData.AuthKey, true);
        }

        try {
            PlayerDisconnectEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Error($"Exception thrown while invoking PlayerDisconnect event:\n{e}");
        }
    }

    /// <summary>
    /// Callback method for when a player dies. 
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    private void OnPlayerDeath(ushort id) => AccountPlayerDeath(id, true);

    private void AccountPlayerDeath(ushort id, bool broadcast) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received PlayerDeath data, but player with ID {id} is not in mapping");
            return;
        }

        Logger.Info($"Received PlayerDeath data from ({id}, {playerData.Username})");

        if (ServerSaveData.IsSteelSoul()) {
            // We are running a Steel Soul save file, so we wipe the player-specific data for the player
            ServerSaveData.PlayerSaveData.Remove(playerData.AuthKey);
            
            Logger.Info("  Wiped player save data (Steel Soul)");
        }

        if (broadcast) SendDataInSameScene(
            id,
            playerData.CurrentScene,
            otherId => { _netServer.GetUpdateManagerForClient(otherId)?.AddPlayerDeathData(id); }
        );
    }

    /// <summary>
    /// Try to update the team for the player with the given ID.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="team">The team to change the player to.</param>
    /// <param name="reason">The reason if the team could not be updated, otherwise null.</param>
    /// <returns>True if the player's team was updated, false otherwise.</returns>
    public bool TryUpdatePlayerTeam(ushort id, Team team, out string reason) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received PlayerTeamUpdate data, but player with ID {id} is not in mapping");

            reason = SystemText.Wire("noPlayer");
            return false;
        }

        Logger.Info($"Received PlayerTeamUpdate data from ({id}, {playerData.Username}) for team: {team}");

        if (!ServerSettings.TeamsEnabled) {
            Logger.Info("  Teams are not enabled, won't update team");

            reason = SystemText.Wire("noTeam");
            return false;
        }

        // Update the team in the player data
        playerData.Team = team;

        // Broadcast the packet to all players except the player we received the update from
        foreach (var playerId in _playerData.Keys) {
            if (id == playerId) {
                _netServer.GetUpdateManagerForClient(playerId)?.AddPlayerSettingUpdateData(team: team);
                continue;
            }

            _netServer.GetUpdateManagerForClient(playerId)?.AddOtherPlayerSettingUpdateData(
                id,
                team: team
            );
        }

        reason = null;
        return true;
    }

    /// <summary>
    /// Try to update the skin for the player with the given ID.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="skinId">The ID of the skin to change the player to.</param>
    /// <param name="reason">The reason if the skin could not be updated, otherwise null.</param>
    /// <returns>True if the player's team was updated, false otherwise.</returns>
    public bool TryUpdatePlayerSkin(ushort id, byte skinId, out string reason) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Received PlayerSkinUpdate data, but player with ID {id} is not in mapping");
            
            reason = SystemText.Wire("noPlayer");
            return false;
        }
        
        Logger.Info($"Received PlayerSkinUpdate data from ({id}, {playerData.Username}) for skin ID: {skinId}");
        
        if (!ServerSettings.AllowSkins) {
            Logger.Info("  Skins are not allowed, won't update skin");
            
            reason = SystemText.Wire("noSkin");
            return false;
        }

        if (playerData.SkinId == skinId) {
            Logger.Info("  Skins is the same as current, won't update skin");
            
            reason = SystemText.Wire("skinBusy");
            return false;
        }

        // Update the skin ID in the player data
        playerData.SkinId = skinId;
        
        foreach (var idPlayerDataPair in _playerData) {
            var otherId = idPlayerDataPair.Key;
            
            if (otherId == id) {
                _netServer.GetUpdateManagerForClient(id)?.AddPlayerSettingUpdateData(skinId: skinId);
                continue;
            }
            
            var otherPd = idPlayerDataPair.Value;
            
            // Skip sending skin to players not in the same scene
            if (!string.Equals(otherPd.CurrentScene, playerData.CurrentScene)) {
                continue;
            }
            
            _netServer.GetUpdateManagerForClient(otherId)?.AddOtherPlayerSettingUpdateData(id, skinId: skinId);
        }
        
        reason = null;
        return true;
    }

    /// <summary>
    /// Callback method for when the server is shut down.
    /// </summary>
    private void OnServerShutdown() {
        lock (_removedGuests) _removedGuests.Clear();
        _playerData.Clear();
        _decision = null;
        _nightmareEntries = null;
        // Room snapshots are scoped to one running session, including on an in-process restart.
        _entityData.Clear();
        _encounters.Clear();
        _pantheonResults = null;
        _arenaLives.Clear();
        _runs.Clear();
        _bouts.Clear();
        _travel.Clear();
        _travelRevision = 0;
        _leasedArenaClears.Clear();
        _shadeSlots.Clear();
    }

    /// <summary>
    /// Handle a login request for a client that has invalid addons.
    /// </summary>
    /// <param name="serverInfo">The server info instance to send to the client containing the invalid addons
    /// result.</param>
    private void HandleInvalidLoginAddons(ServerInfo serverInfo) {
        serverInfo.ConnectionResult = ServerConnectionResult.InvalidAddons;
        serverInfo.AddonData = AddonManager.GetNetworkedAddonData();
    }

    /// <summary>
    /// Method for handling a login request for a new client.
    /// </summary>
    /// <param name="netServerClient">The net server client that tries to connect.</param>
    /// <param name="clientInfo">The information from the client.</param>
    /// <param name="serverInfo">The server info instance to modify based on whether the client should be accepted
    /// or not.</param>
    private void OnConnectionRequest(NetServerClient netServerClient, ClientInfo clientInfo, ServerInfo serverInfo) {
        Logger.Info($"Received connection request from {netServerClient.Steam?.ToDisplayString() ?? netServerClient.EndPoint.ToString()}");

        // Offline locators from a copied campaign are not valid login credentials.
        if (string.IsNullOrEmpty(clientInfo.AuthKey) || BranchKey.IsLocator(clientInfo.AuthKey)) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            return;
        }

        if (FullSynchronisation && !clientInfo.SupportsRoomProtocol) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = RoomStamp.ProtocolMismatch;
            return;
        }

        if (FullSynchronisation && !(clientInfo.BossParticipants && clientInfo.BossRetry)) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("retryFeature");
            return;
        }

        if (FullSynchronisation && clientInfo.BossTargeting && !clientInfo.HealthScaling) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("scaleFeature");
            return;
        }

        if (FullSynchronisation && !clientInfo.BossTargeting) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("bossFeature");
            return;
        }

        if (FullSynchronisation && !clientInfo.VictoryRevival) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("reviveFeature");
            return;
        }

        if (FullSynchronisation && !clientInfo.HornetAdmission) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("hornetFeature");
            return;
        }

        if (FullSynchronisation && !clientInfo.DetachedFlight) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("flightFeature");
            return;
        }

        if (FullSynchronisation && !clientInfo.HornetLifecycle) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = RoomStamp.HornetLifecycleMismatch;
            return;
        }

        var assistedShades = FullSynchronisation && ServerSaveData.TeammateShadeRecovery;
        var fixedLoot = assistedShades && ServerSaveData.FixedLoot;
        var keyPayments = fixedLoot && OwnsLocalSaveCampaign;
        if (keyPayments && !netServerClient.ConnectionManager.KeyPaymentsOffered) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = FileUtil.LoadObjectFromEmbeddedJson<string>("Hkmp.Resource.key-capability-message.json");
            return;
        }
        if (fixedLoot && !clientInfo.FixedLoot) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = FileUtil.LoadObjectFromEmbeddedJson<string>("Hkmp.Resource.loot-capability-message.json");
            return;
        }
        if (assistedShades && !netServerClient.ConnectionManager.ShadeOffered) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = FileUtil.LoadObjectFromEmbeddedJson<string>("Hkmp.Resource.shade-capability-message.json");
            return;
        }

        if (AdmissionProfile.CheckJoin(clientInfo, FullSynchronisation, GameCode, netServerClient.Steam is { Active: true }) is string mismatch) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = mismatch;
            return;
        }

        if (clientInfo.Admission?.Automatic == true) {
            lock (_removedGuests) {
                if (_removedGuests.Contains(clientInfo.AuthKey)) {
                    serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
                    serverInfo.ConnectionRejectedMessage = AdmissionProfile.Removed;
                    return;
                }
            }
        }

        if (netServerClient.Steam == null && _banList.IsIpBanned(netServerClient.EndPoint.Address.ToString()) || _banList.Contains(clientInfo.AuthKey)) {
            Logger.Debug("  Client is banned from the server, rejected connection");

            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("banned");
            return;
        }

        var preListed = _whiteList.IsEnabled && !_whiteList.Contains(clientInfo.AuthKey);
        if (preListed && !_whiteList.IsPreListed(clientInfo.Username)) {
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("notWhitelisted");
            return;
        }

        // Check whether the username is valid
        if (clientInfo.Username.Length > MaxUsernameLength) {
            Logger.Debug("  Client has username that is too long, rejected connection");
            
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("invalidName");
            return;
        }

        foreach (var character in clientInfo.Username) {
            if (!char.IsLetterOrDigit(character)) {
                Logger.Debug("  Client has invalid characters in username, rejected connection");
                
                serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
                serverInfo.ConnectionRejectedMessage = SystemText.Wire("invalidName");
                return;
            }
        }

        var addonData = clientInfo.AddonData;

        // Construct a string that contains all addons and respective versions by mapping the items in the addon data
        var addonStringList = string.Join(", ", addonData.Select(addon => $"{addon.Identifier} v{addon.Version}"));
        Logger.Info($"  Client tries to connect with following addons: {addonStringList}");

        // If there is a mismatch between the number of networked addons of the client and the server,
        // we can immediately invalidate the request
        if (addonData.Count != AddonManager.GetNetworkedAddonData().Count ||
            addonData.Select(addon => addon.Identifier).Distinct().Count() != addonData.Count) {
            Logger.Debug("  Client addons are invalid, rejected connection");
            
            HandleInvalidLoginAddons(serverInfo);
            return;
        }

        // Create a byte list denoting the order of the addons on the server
        var addonOrder = new List<byte>();

        foreach (var addon in addonData) {
            // Check and retrieve the server addon with the same name and version
            if (!AddonManager.TryGetNetworkedAddon(
                    addon.Identifier,
                    addon.Version,
                    out var correspondingServerAddon
                )) {
                Logger.Debug("  Client addons are invalid, rejected connection");
                
                // There was no corresponding server addon, so we send a login response with an invalid status
                // and the addon data that is present on the server, so the client knows what is invalid
                HandleInvalidLoginAddons(serverInfo);
                return;
            }

            if (!correspondingServerAddon.Id.HasValue) {
                continue;
            }

            // If the addon is also present on the server, we append the addon order with the correct index
            addonOrder.Add(correspondingServerAddon.Id.Value);
        }
        
        // HKMultiplayerMOD SessionDefaultFull (a5315d8, MIT). Authenticate first.
        // Check the last seat and unique identity under the same lock as publication.
        ServerPlayerData playerData;
        lock (_roomLock) {
            var connection = netServerClient.ConnectionManager;
            var matchExtras = keyPayments && connection.GiftsOffered && connection.MatchOffered && connection.MatchExtrasOffered;
            var royalMatch = matchExtras && connection.PeerMatchOffered && connection.RoyalMatchOffered;
            if (OwnsLocalSaveCampaign) ServerSaveData.BindBranchMember(clientInfo.AuthKey);
            // Only identities needing a newer native reader are restricted:
            // achievement provenance or the already-owned Palace half.
            if (keyPayments && (!matchExtras && MatchedMap(clientInfo.AuthKey) ||
                !royalMatch && ServerSaveData.PlayerSaveData.TryGetValue(clientInfo.AuthKey, out var royalRecord) &&
                (MatchProgress.NeedsPalaceReader(royalRecord) || MatchProgress.CharmGuard(royalRecord) != 0))) {
                serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
                serverInfo.ConnectionRejectedMessage = RoomStamp.ProtocolMismatch;
                return;
            }
            if (_playerData.Count >= SessionPopulation.Capacity) {
                serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
                serverInfo.ConnectionRejectedMessage = SystemText.Wire("sessionFull");
                return;
            }

            // Check whether the username is not already in use
            foreach (var existingPlayerData in _playerData.Values) {
                // One writer per campaign wallet, including reconnects under a different name.
                if (keyPayments && existingPlayerData.AuthKey == clientInfo.AuthKey) {
                    netServerClient.UpdateManager.TraceSession("member-busy", netServerClient.Id);
                    serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
                    serverInfo.ConnectionRejectedMessage = FileUtil.LoadObjectFromEmbeddedJson<string>(
                        "Hkmp.Resource.campaign-member-message.json");
                    return;
                }
                if (existingPlayerData.Username.ToLower().Equals(clientInfo.Username.ToLower())) {
                    Logger.Debug("  Client username is already in use, rejected connection");

                    serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
                    serverInfo.ConnectionRejectedMessage = SystemText.Wire("duplicateName");
                    return;
                }
            }

            if (preListed) {
                _whiteList.Add(clientInfo.AuthKey);
                _whiteList.RemovePreList(clientInfo.Username);
            }

            Logger.Debug("  Accepting client connection, preparing server info");

            // Finally after all the checks, the client is accepted, and we note that in the server info
            lock (_removedGuests) _removedGuests.Remove(clientInfo.AuthKey);
            serverInfo.ConnectionResult = ServerConnectionResult.Accepted;
            serverInfo.AddonOrder = addonOrder.ToArray();

            serverInfo.ServerSettingsUpdate = new ServerSettingsUpdate {
                ServerSettings = InternalServerSettings
            };

            serverInfo.FullSynchronisation = FullSynchronisation;
            serverInfo.FixedLoot = fixedLoot;

            // Construct the player info to send to the new client in the server info
            var playerInfo = new List<(ushort, string)>();

            foreach (var idPlayerDataPair in _playerData) {
                var otherId = idPlayerDataPair.Key;
                if (otherId == netServerClient.Id) {
                    continue;
                }

                var otherPd = idPlayerDataPair.Value;

                playerInfo.Add((otherId, otherPd.Username));

                // Send to the other players that this client has just connected
                _netServer.GetUpdateManagerForClient(otherId)?.AddPlayerConnectData(
                    netServerClient.Id,
                    clientInfo.Username
                );
            }

            serverInfo.PlayerInfo = playerInfo;

            // Create new player data and store it
            playerData = new ServerPlayerData(
                netServerClient.Id,
                netServerClient.EndPoint?.ToString() ?? string.Empty,
                clientInfo.Username,
                clientInfo.AuthKey,
                _authorizedList
            );
            playerData.BossRetry = FullSynchronisation && clientInfo.BossRetry;
            playerData.BossTargeting = FullSynchronisation && clientInfo.BossTargeting;
            playerData.BossParticipants = FullSynchronisation && clientInfo.BossParticipants;
            netServerClient.UpdateManager.ShadeCapability = assistedShades;
            if (assistedShades && ServerSaveData.Returns.TryGetValue(clientInfo.AuthKey, out var won))
                RecoverVictoryShade(clientInfo.AuthKey, won);
            if (assistedShades && !OwnsLocalSave(clientInfo.AuthKey) && ServerSaveData.ClaimShadeOnLogin(clientInfo.AuthKey)) {
                OnWorldChanged();
                Logger.Info($"[T29] owner reconnect settled peer={netServerClient.Id}");
            }
            if (OwnsLocalSaveCampaign) ServerSaveData.ResumeSeer(clientInfo.AuthKey);
            serverInfo.CurrentSave = ServerSaveData.GetCurrentSaveData(clientInfo.AuthKey);
            if (ServerSaveData.IsSet(serverInfo.CurrentSave.SaveData, SaveDataMapping.Instance.PlayerDataIndices["hasShadowDash"]))
                netServerClient.UpdateManager.TraceSession("cloak-resume", playerData.Id);
            playerData.ProductVersion = FullSynchronisation ? netServerClient.ConnectionManager.ProductVersion : null;
            var latest = playerData.ProductVersion;
            // Apply the same visit-local view to a new login, never to the saved world.
            foreach (var peer in _playerData.Values) {
                if (peer.NpcDeparture is { } departure) serverInfo.CurrentSave.SaveData.Remove(departure);
                if (playerData.ProductVersion == null || peer.ProductVersion == null) continue;
                if (PeerRelease.Newer(peer.ProductVersion, latest)) latest = peer.ProductVersion;
                if (PeerRelease.Newer(playerData.ProductVersion, peer.ProductVersion))
                    _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(PeerRelease.Index,
                        System.Text.Encoding.ASCII.GetBytes(playerData.ProductVersion));
            }
            // Echo support to capable guests even if their own build is the newest.
            if (latest != null)
                serverInfo.CurrentSave.SaveData[PeerRelease.Index] = System.Text.Encoding.ASCII.GetBytes(latest);
            else if (FullSynchronisation && !OwnsLocalSave(clientInfo.AuthKey) && clientInfo.Admission?.Automatic != true)
                playerData.PendingReleaseNotice = LegacyGuestNotice;
            playerData.RoomViewOffered = FullSynchronisation && netServerClient.ConnectionManager.RoomViewOffered;
            if (playerData.RoomViewOffered) serverInfo.CurrentSave.SaveData[RoomFrame.Index] = [1];
            playerData.PendingAdmission = keyPayments && !ServerSaveData.PlayerSaveData.ContainsKey(clientInfo.AuthKey);
            if (keyPayments)
                netServerClient.UpdateManager.TraceSession(playerData.PendingAdmission ? "member-new" : "member-known", playerData.Id);
            if (playerData.PendingAdmission) ServerSaveData.AdmissionBoundary(serverInfo.CurrentSave.SaveData);
            playerData.MixedQuests = FullSynchronisation && netServerClient.ConnectionManager.MixedQuestsOffered;
            if (playerData.MixedQuests) {
                serverInfo.CurrentSave.SaveData[SaveUpdate.MixedQuests] = [1];
            } else {
                foreach (var index in SaveDataMapping.Instance.MixedFields) serverInfo.CurrentSave.SaveData.Remove(index);
            }
            playerData.PersonalJournal = FullSynchronisation && netServerClient.ConnectionManager.JournalOffered;
            if (playerData.PersonalJournal) {
                serverInfo.CurrentSave.SaveData[SaveUpdate.PersonalJournal] = [1];
            } else {
                foreach (var bottle in SaveDataMapping.Instance.TowerBottles) serverInfo.CurrentSave.SaveData.Remove(bottle);
            }
            playerData.KeyPayments = keyPayments;
            if (keyPayments && netServerClient.ConnectionManager.GiftsOffered) {
                playerData.Gifts = new GiftBalance(BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0), 0,
                    GeoGift.Receipt(serverInfo.CurrentSave.SaveData), 0);
                serverInfo.CurrentSave.SaveData[GeoGift.Index] = playerData.Gifts.Bytes();
                playerData.WarriorRewards = netServerClient.ConnectionManager.EssenceOffered;
                playerData.StoryFinale = netServerClient.ConnectionManager.FinaleOffered;
                playerData.MatchOffered = netServerClient.ConnectionManager.MatchOffered;
                playerData.MatchExtrasOffered = matchExtras;
                playerData.PeerMatchOffered = matchExtras && connection.PeerMatchOffered;
                playerData.RoyalMatchOffered = royalMatch;
                playerData.CopyOffered = royalMatch && connection.CopyOffered;
                if (playerData.CopyOffered && connection.CharacterSlotOffered && OwnsLocalSaveCampaign)
                    serverInfo.CurrentSave.SaveData[CampaignFiles.CharacterSlot] = CampaignFiles.CharacterCampaign.ToByteArray();
                playerData.CharacterRecords = playerData.CopyOffered && connection.CharacterRecordOffered && OwnsLocalSaveCampaign;
                if (playerData.CharacterRecords)
                    serverInfo.CurrentSave.SaveData[CharacterRecord.Index] =
                        ServerSaveData.Characters.TryGetValue(playerData.AuthKey, out var personalHero) ? personalHero : [1];
                if (playerData.MatchOffered) serverInfo.CurrentSave.SaveData[MatchLevel.Index] = MatchSettings(playerData);
            }
            playerData.CooperativeChallenges = playerData.MixedQuests && playerData.BossRetry &&
                playerData.StoryFinale && netServerClient.ConnectionManager.ChallengesOffered;
            if (playerData.CooperativeChallenges) RejoinChallenge(playerData, serverInfo.CurrentSave);
            if (!playerData.MatchOffered) serverInfo.CurrentSave.SaveData.Remove(SaveDataMapping.Instance.ClosedFlower);
            if (playerData.StoryFinale) {
                serverInfo.CurrentSave.SaveData[Finale.Offer] = [1];
            } else {
                foreach (var record in Finale.Records) serverInfo.CurrentSave.SaveData.Remove(record);
            }
            if (playerData.WarriorRewards) {
                playerData.GhostClaims = connection.GhostClaimsOffered;
                playerData.Graves = playerData.GhostClaims && connection.GravesOffered && PublishGrave != null;
                if (playerData.GhostClaims)
                    serverInfo.CurrentSave.SaveData[WarriorEssence.OfferIndex] = playerData.Graves ? [3] : [2];
                serverInfo.CurrentSave.SaveData[WarriorEssence.ReceiptIndex] =
                    BitConverter.GetBytes(WarriorEssence.Receipt(serverInfo.CurrentSave.SaveData));
            } else {
                serverInfo.CurrentSave.SaveData.Remove(WarriorEssence.ReceiptIndex);
            }
            if (keyPayments) serverInfo.CurrentSave.SaveData[KeyPayments.UpdateIndex] =
                KeyPayments.From(serverInfo.CurrentSave.SaveData).Bytes();
            playerData.NailEconomyOffered = fixedLoot && OwnsLocalSaveCampaign;
            if (playerData.NailEconomyOffered) serverInfo.CurrentSave.SaveData[NailEconomy.OfferIndex] = [NailEconomy.Version];
            OfferEncounterReturn(playerData, serverInfo.CurrentSave);
            if (playerData.CooperativeChallenges) serverInfo.CurrentSave.SaveData[StoryBallot.Index] = [1];
            PublishDecision(StoryBallot.Outcome.Rejected);
            _playerData[netServerClient.Id] = playerData;
            serverInfo.Population = PublishPopulation();
            if (FullSynchronisation) netServerClient.UpdateManager.BeginLoginRoster(_membershipRevision);
        }
        
        try {
            PlayerConnectEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Error($"Exception thrown while invoking PlayerConnect event:\n{e}");
        }
    }

    /// <summary>
    /// Callback method for when a client times out.
    /// </summary>
    /// <param name="id">The ID of the client.</param>
    private void OnClientTimeout(ushort id) {
        if (!_playerData.TryGetValue(id, out _)) {
            Logger.Debug($"Received timeout from unknown player with ID: {id}");
            return;
        }

        // Since the client has timed out, we can formally disconnect them
        ProcessPlayerDisconnect(id, true);
    }

    /// <summary>
    /// Execute a given action by passing the ID of each player that is in the same scene as the given
    /// scene name except for the source ID.
    /// </summary>
    /// <param name="sourceId">The ID of the source player.</param>
    /// <param name="sceneName">The name of the scene to send to.</param>
    /// <param name="dataAction">The action to execute with each ID.</param>
    private void SendDataInSameScene(ushort sourceId, string sceneName, Action<ushort> dataAction) {
        foreach (var idPlayerDataPair in _playerData) {
            // Skip sending to same ID
            if (idPlayerDataPair.Key == sourceId) {
                continue;
            }

            var otherPd = idPlayerDataPair.Value;

            // Skip sending to players not in the same scene
            if (!string.Equals(otherPd.CurrentScene, sceneName)) {
                continue;
            }

            dataAction(idPlayerDataPair.Key);
        }
    }

    /// <summary>
    /// Try and process a given message by a given command sender as a command.
    /// </summary>
    /// <param name="commandSender">The command sender that sent the message.</param>
    /// <param name="message">The message that was sent.</param>
    /// <returns>true if the message was processed as a command, false otherwise.</returns>
    public bool TryProcessCommand(ICommandSender commandSender, string message) {
        return CommandManager.ProcessCommand(commandSender, message);
    }

    /// <summary>
    /// Callback method for when a chat message is received from a player.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="chatMessage">The ChatMessage packet data.</param>
    private void OnChatMessage(ushort id, ChatMessage chatMessage) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Debug($"Could not process chat message from unknown player ID: {id}");
            return;
        }

        Logger.Info($"Chat from ({id}, {playerData.Username})");

        var sender = new PlayerCommandSender(
            _authorizedList.Contains(playerData.AuthKey),
            id,
            _netServer.GetUpdateManagerForClient(id)
        );
        if (TryProcessCommand(sender, chatMessage.Message)) {
            Logger.Debug("Chat message was processed as command");
            return;
        }

        var playerChatEvent = new PlayerChatEvent(playerData, chatMessage.Message);
        
        try {
            PlayerChatEvent?.Invoke(playerChatEvent);
        } catch (Exception e) {
            Logger.Error($"Exception thrown while invoking PlayerChat event:\n{e}");
        }

        // If the event has been cancelled, we don't proceed with sending the chat message to other players
        if (playerChatEvent.Cancelled) {
            return;
        }

        // Check the original input even if a chat addon has prefixed the message.
        var messages = chatMessage.Message.Split('\n');
        if (OwnsLocalSaveCampaign && messages.Any(line => line.TrimStart().StartsWith("/", StringComparison.Ordinal))) {
            sender.SendMessage(AdmissionProfile.UnknownCommand);
            return;
        }
        if (playerChatEvent.Message != chatMessage.Message) messages = playerChatEvent.Message.Split('\n');
        foreach (var message in messages) {
            var formattedMsg = $"[{playerData.Username}]: {message}";

            foreach (var idPlayerDataPair in _playerData) {
                _netServer.GetUpdateManagerForClient(idPlayerDataPair.Key)?.AddChatMessage(formattedMsg);
            }
        }
    }

    /// <summary>
    /// Callback method for when a server settings update is received from a player.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="serverSettingsUpdate">The <see cref="ServerSettingsUpdate"/> packet data.</param>
    private void OnServerSettingsUpdate(ushort id, ServerSettingsUpdate serverSettingsUpdate) {
        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Debug($"Could not process server settings update from unknown player ID: {id}");
            return;
        }
        
        Logger.Info($"Received server settings update from ({id}, {playerData.Username})");

        if (!playerData.IsAuthorized || (OwnsLocalSaveCampaign && !IsLocalHost(id))) {
            Logger.Info("  Player is not authorized");
            
            SendMessage(id, SystemText.Wire("settingsPermission"));
            _netServer.GetUpdateManagerForClient(id).UpdateServerSettings(InternalServerSettings);
            
            return;
        }
        
        InternalServerSettings.SetAllProperties(serverSettingsUpdate.ServerSettings);
        OnUpdateServerSettings();
    }

    /// <summary>
    /// Callback method for when a player setting update is received from a player. This can include changes to their
    /// team, skin, etc.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="playerSettingUpdate">The <see cref="ServerPlayerSettingUpdate"/> packet data.</param>
    private void OnPlayerSettingUpdate(ushort id, ServerPlayerSettingUpdate playerSettingUpdate) {
        if (playerSettingUpdate.UpdateTypes.Contains(PlayerSettingUpdateType.Team)) {
            if (TryUpdatePlayerTeam(id, playerSettingUpdate.Team, out var reason)) {
                SendMessage(id, SystemText.Wire("teamChanged", playerSettingUpdate.Team));
            } else {
                SendMessage(id, reason);
            }
        }

        if (playerSettingUpdate.UpdateTypes.Contains(PlayerSettingUpdateType.Skin)) {
            if (TryUpdatePlayerSkin(id, playerSettingUpdate.SkinId, out var reason)) {
                SendMessage(id, SystemText.Wire("skinChanged", playerSettingUpdate.SkinId));
            } else {
                SendMessage(id, reason);
            }
        }
    }

    // WaitingRoom.OnReady (HKMultiplayerMOD 999e9563, MIT). The authenticated
    // connection owns its flag. No ready gate, profile write or actor repair.
    private void ReplyRoomView(ServerPlayerData player, byte[] bytes) {
        if (!player.RoomViewOffered || !RoomFrame.TryRequest(bytes, player.Room, out var sequence, out var change) ||
            sequence <= player.LastRoomQuery || _playerData.Count > RoomFrame.MaxMembers) return;
        player.LastRoomQuery = sequence;
        if (change != 0) player.Ready = change == 1;
        var view = new RoomFrame {
            Room = player.Room, Self = player.Id, Membership = _membershipRevision, Sequence = sequence
        };
        foreach (var member in _playerData.Values) view.Ready[member.Id] = member.Ready;
        for (var i = 0; i < RoomFrame.Flags.Length; i++) {
            if (SaveDataMapping.Instance.PlayerDataIndices.TryGetValue(RoomFrame.Flags[i], out var index) &&
                ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, index))
                view.Committed |= (ushort) (1 << i);
        }
        foreach (var pair in _entityData) {
            if (pair.Key.Scene == player.CurrentScene && pair.Value.Health is { Dead: false, Returned: false } &&
                OrdinarySpawnCatalog.Contains(player.CurrentScene, pair.Key.EntityId)) {
                view.Alive.Add(pair.Key.EntityId);
                if (view.Alive.Count == RoomFrame.MaxActors) break;
            }
        }
        _netServer.GetUpdateManagerForClient(player.Id)?.SetSaveUpdate(RoomFrame.Index, view.Bytes());
    }

    /// <summary>
    /// Callback method for when a save update is received from a player.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="packet">The SaveUpdate packet data.</param>
    protected virtual void OnSaveUpdate(ushort id, SaveUpdate packet) {
        if (packet.SaveDataIndex == PeerRelease.Index) return; // Only the login slice may announce a build.
        if (!FullSynchronisation) {
            return;
        }

        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Debug($"Could not process save update from unknown player ID: {id}");
            return;
        }

        if (playerData.PendingAdmission || packet.SaveDataIndex == SaveDataMapping.Instance.ClosedFlower ||
            packet.SaveDataIndex == SaveDataMapping.Instance.MatchedMap ||
            packet.SaveDataIndex == SaveDataMapping.Instance.MatchedCharms) return;
        // Never accept a character snapshot separately from its wallet.
        if (packet.SaveDataIndex == CharacterRecord.Index) return;
        if (packet.SaveDataIndex == CampaignCopy.Index) {
            OnCopyRequest(playerData, packet.Value);
            return;
        }
        if (packet.SaveDataIndex == GodhomeDoor.Index) {
            OnGodhomeDoor(playerData, packet.Value);
            return;
        }
        if (packet.SaveDataIndex == EncounterReturn.Index) {
            ReceiveVitals(playerData, packet.Value);
            return;
        }
        if (packet.SaveDataIndex == StoryBallot.Index) {
            OnStoryChoice(playerData, packet.Value);
            return;
        }
        if (packet.SaveDataIndex == SaveUpdate.PantheonNoHit) {
            ReportNoHit(playerData, packet.Value);
            return;
        }
        if (packet.SaveDataIndex == RoomFrame.Index) {
            ReplyRoomView(playerData, packet.Value);
            return;
        }
        if (packet.SaveDataIndex == MatchLevel.Index) {
            OnMatchLevel(playerData, packet.Value);
            return;
        }

        if (packet.SaveDataIndex == NailEconomy.TrialDoor) {
            if (playerData.MixedQuests && playerData.CurrentScene == NailEconomy.Foyer &&
                Finale.MatchesVisit(packet.Value, playerData.Gifts.Login, playerData.Room) &&
                NailEconomy.Board(packet.Value[0]) is { } trial)
                foreach (var peer in _playerData.Values) SendTrialDoor(peer, trial);
            return;
        }
        if (packet.SaveDataIndex == Finale.Offer) {
            CommitFinale(playerData, packet.Value);
            return;
        }
        if (Array.IndexOf(Finale.Records, packet.SaveDataIndex) >= 0) return;
        if (packet.SaveDataIndex == GeoGift.Index) {
            SettleGift(playerData, GeoGift.Read(packet.Value));
            return;
        }
        if (packet.SaveDataIndex == WarriorEssence.OfferIndex) {
            QueueGrave(playerData, packet.Value);
            return;
        }
        if (packet.SaveDataIndex == WarriorEssence.ReceiptIndex) {
            if (playerData.WarriorRewards) SettleEssence(playerData, EssenceUpdate.Read(packet.Value));
            return;
        }
        if (packet.SaveDataIndex == GeoGift.ReceiptIndex || KeyPayments.IsReceipt(packet.SaveDataIndex)) return;
        if (playerData.KeyPayments) {
            if (packet.SaveDataIndex == KeyPayments.UpdateIndex) {
                AcceptKeyAcquisition(playerData, packet.Value);
                return;
            }
            if (SaveDataMapping.Instance.PlayerDataIndices.TryGetValue(packet.SaveDataIndex, out var keyField)) {
                if (PaidDoor.IsKey(keyField)) return;
                if (PaidDoor.Find(keyField) is {} door) {
                    SettleDoor(playerData, door, packet.SaveDataIndex, packet.Value);
                    return;
                }
            }
        }
        if (FixedLootCatalog.Receipts.ContainsKey(packet.SaveDataIndex) || FixedLootCatalog.Legacy.Contains(packet.SaveDataIndex)) return;

        Logger.Info($"Save update from ({id}, {playerData.Username}), index: {packet.SaveDataIndex}");

        // Find the properties for syncing this save update, based on whether it is a geo rock, player data or 
        // persistent bool/int item
        SaveDataMapping.VarProperties varProps;
        string pdVarName = null;
        if (SaveDataMapping.Instance.GeoRockIndices.TryGetValue(packet.SaveDataIndex, out var persistentItemData)) {
            Logger.Debug($"  Found GeoRockData: {persistentItemData.Id}, {persistentItemData.SceneName}");
            
            if (!SaveDataMapping.Instance.GeoRockBools.TryGetValue(persistentItemData, out var syncRock) || !syncRock ||
                packet.Value.Length != 1 ||
                ServerSaveData.GlobalSaveData.TryGetValue(packet.SaveDataIndex, out var previousRock) &&
                previousRock.Length == 1 && packet.Value[0] >= previousRock[0]) {
                return;
            }

            varProps = new SaveDataMapping.VarProperties {
                Sync = true,
                SyncType = SaveDataMapping.SyncType.Server,
                IgnoreSceneHost = false
            };
        } else if (SaveDataMapping.Instance.PlayerDataIndices.TryGetValue(packet.SaveDataIndex, out pdVarName)) {
            Logger.Debug($"  Found PlayerData: {pdVarName}");
            if (HandleGodhomeProgress(playerData, pdVarName, packet)) return;
            if (pdVarName is "grubsCollected" or "scenesGrubRescued" or "liftArrival") return;
            if (NailEconomy.IsBoard(pdVarName)) return;
            if (playerData.MixedQuests && playerData.NailEconomyOffered &&
                (NailEconomy.MachineFlag(pdVarName) ||
                 pdVarName == "stationsOpened" && NailEconomy.Station(playerData.CurrentScene) != null)) return;
            if (pdVarName is "givenGodseekerFlower" or "destroyedNightmareLantern" or "defeatedNightmareGrimm" &&
                _playerData.Values.Any(p => p.CooperativeChallenges)) return;
            if (playerData.MixedQuests && HandleTroupe(playerData, pdVarName, packet.Value)) return;
            var fields = SaveDataMapping.Instance.PlayerDataIndices;
            var world = ServerSaveData.GlobalSaveData;
            if (pdVarName is "tramLowerPosition" or "tramRestingGroundsPosition" or "stagPosition") {
                if (packet.Value.Length != sizeof(int)) return;
                var station = BitConverter.ToInt32(packet.Value, 0);
                var room = playerData.CurrentScene;
                if (station < 0 || !(pdVarName switch {
                    "tramLowerPosition" => station <= 2 && room is "Room_Tram" or "Abyss_03" or "Abyss_03_b" or "Abyss_03_c",
                    "tramRestingGroundsPosition" => station <= 1 && room is "Room_Tram_RG" or "Crossroads_46" or "Crossroads_46b",
                    _ => station <= 10 && room is "Room_Town_Stag_Station" or "Crossroads_47" or "Fungus1_16_alt" or
                        "Fungus2_02" or "Ruins1_29" or "Ruins2_08" or "RestingGrounds_09" or "Deepnest_09" or
                        "Fungus3_40" or "Cliffs_03" or "Abyss_22" or "Cinematic_Stag_travel"
                })) return;
            }
            if (pdVarName == BossRoster.Chandelier &&
                (packet.Value is not [1] || ServerSaveData.IsSet(world, packet.SaveDataIndex))) return;
            if (pdVarName == "extraFlowerAppear" && (packet.Value is not [1] ||
                !ServerSaveData.IsSet(world, fields["xunFlowerGiven"]))) return;
            if (pdVarName is "hasXunFlower" or "xunFlowerBroken" && packet.Value is [1] &&
                ServerSaveData.IsSet(world, fields["xunFlowerGiven"]) &&
                !ServerSaveData.IsSet(world, fields["extraFlowerAppear"])) return;
            if (pdVarName == "divineInTown") {
                if (ServerSaveData.IsSet(world, fields["destroyedNightmareLantern"])) return;
                // Ritual and TimePasses use personal Leg Eater and conversation
                // progress. Remember a native departure as a member override.
                if (packet.Value is [0] && ServerSaveData.IsSet(world, packet.SaveDataIndex) &&
                    ServerSaveData.PlayerSaveData.TryGetValue(playerData.AuthKey, out var knight) &&
                    ServerSaveData.IsSet(knight, fields["legEaterLeft"])) knight[packet.SaveDataIndex] = [0];
                if (packet.Value is not [1] || ServerSaveData.IsSet(world, packet.SaveDataIndex)) return;
            }
            if (playerData.MixedQuests && playerData.NailEconomyOffered &&
                pdVarName is "pooedFragileHeart" or "pooedFragileGreed" or "pooedFragileStrength") return;
            if (!playerData.MixedQuests && SaveDataMapping.Instance.MixedFields.Contains(packet.SaveDataIndex)) return;
            if (!playerData.PersonalJournal && SaveDataMapping.Instance.RequiresJournalOffer(packet.SaveDataIndex, pdVarName)) return;
            if (playerData.WarriorRewards && (pdVarName == WarriorEssence.Balance || DreamWake.Personal(pdVarName, playerData.GhostClaims))) return;
            if (WarriorEssence.Warriors.TryGetValue(pdVarName, out var warrior) &&
                HandleAbsorption(playerData, packet, warrior)) return;
            
            if (!SaveDataMapping.Instance.PlayerDataVarProperties.TryGetValue(pdVarName, out varProps)) {
                return;
            }
        } else if (SaveDataMapping.Instance.PersistentBoolIndices.TryGetValue(
            packet.SaveDataIndex, 
            out persistentItemData)
        ) {
            // Leased encounter progress commits the shared clear under the room lock. Other
            // persistent bools, including personal item claims, keep their native save path.
            if (SaveDataMapping.IsMaggot(persistentItemData) || persistentItemData == SaveDataMapping.Myla ||
                SaveDataMapping.Instance.PermanentActors.ContainsFirst(persistentItemData) ||
                _leasedArenaClears.Contains(persistentItemData) || persistentItemData == SaveDataMapping.SanctumClear ||
                persistentItemData == SaveDataMapping.LurkerClear ||
                persistentItemData.Id == OrdinaryArenaScenes.Controller(persistentItemData.SceneName) &&
                ServerSaveData.GlobalSaveData.TryGetValue(packet.SaveDataIndex, out var clear) && clear[0] == 1) return;
            Logger.Debug($"  Found PersistentBoolData: {persistentItemData.Id}, {persistentItemData.SceneName}");
            
            if (!SaveDataMapping.Instance.PersistentBoolVarProperties.TryGetValue(persistentItemData, out varProps)) {
                return;
            }

            if (persistentItemData == SaveDataMapping.VesselClear || persistentItemData == SaveDataMapping.HiveClear ||
                FullSynchronisation && (persistentItemData == SaveDataMapping.BattleKey(persistentItemData.SceneName) ||
                    SaveDataMapping.BattleBodies.ContainsValue(persistentItemData))) return;
            if (playerData.MixedQuests && playerData.NailEconomyOffered &&
                NailEconomy.IsPaidMachine(persistentItemData.SceneName, persistentItemData.Id)) return;
            if (persistentItemData == CampaignCityVisit.Key || persistentItemData == SaveDataMapping.GrimmAudience)
                return; // The room visit and encounter roster are the only writers.
            if (SaveDataMapping.IsPersonalReward(persistentItemData) && packet.Value is not [1]) return;
            if (playerData.MatchOffered && MatchProgress.Finite(persistentItemData) && packet.Value is not [1]) return;

            var npcGrant = Array.Find(NpcGrant.FreeNailArts, grant => grant.Key == persistentItemData);
            if (npcGrant != null) {
                CommitNpcGrant(packet.SaveDataIndex, npcGrant, playerData, packet.Value);
                return;
            }

            if (varProps.SharedActivation) {
                var activationRoom = SaveDataMapping.ActivationRoom(persistentItemData);
                if (packet.Value is not [1] ||
                    playerData.CurrentScene != activationRoom && !playerData.OccupiedRoomsVisited.ContainsKey(activationRoom) ||
                    ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, packet.SaveDataIndex)) return;
            }
            if (SaveDataMapping.IsGrub(persistentItemData)) {
                CommitGrub(packet.SaveDataIndex, persistentItemData);
                return;
            }
        } else if (SaveDataMapping.Instance.PersistentIntIndices.TryGetValue(
            packet.SaveDataIndex, 
            out persistentItemData)
        ) {
            Logger.Debug($"  Found PersistentIntData: {persistentItemData.Id}, {persistentItemData.SceneName}");
            
            if (!SaveDataMapping.Instance.PersistentIntVarProperties.TryGetValue(persistentItemData, out varProps)) {
                return;
            }
        } else {
            Logger.Debug("  Could not find sync props for save update");
            return;
        }

        if (pdVarName == BossRoster.OrdealReward) return;
        if (pdVarName == BossRoster.BuzzerClear && _encounters.ContainsKey(BossRoster.BuzzerRoom)) return;
        if (pdVarName is "zoteRescuedBuzzer" or "zoteDead" or "zoteDeathPos") {
            CommitZoteDecision(playerData, pdVarName, packet.Value);
            return;
        }

        if (pdVarName is "guardiansDefeated" or "maskBrokenHegemol" or "maskBrokenLurien" or "maskBrokenMonomon") return;
        // The brazier sets several flags during a fade. Verify its observed
        // world edge against the native scene just like the authored grants.
        if (SaveDataMapping.NativeQuestFlagScenes(pdVarName) is { } sources) {
            if (packet.Value is not [1] || !sources.Contains(playerData.CurrentScene) &&
                !sources.Any(playerData.OccupiedRoomsVisited.ContainsKey)) return;
            // Set Bretta Leave runs on return. Someone waiting by the
            // statue can own the basement without running that OnEnable.
            if (pdVarName == "brettaLeftTown" && DreamWins("greyPrinceDefeats") <= 3) return;
            if (pdVarName is "abyssGateOpened" or "openedBlackEggPath") {
                // Neither native trigger requires the eligible Knight to simulate the room.
                var key = pdVarName == "abyssGateOpened" ? "hasKingsBrand" : "equippedCharm_36";
                if (!ServerSaveData.PlayerSaveData.TryGetValue(playerData.AuthKey, out var opener) ||
                    !ServerSaveData.IsSet(opener, SaveDataMapping.Instance.PlayerDataIndices[key])) return;
            }
            if (pdVarName == "xunFlowerGiven") {
                CommitFlower(playerData, packet.SaveDataIndex);
            } else if (Masks.TryGetValue(pdVarName, out var mask)) {
                CommitDreamer(playerData, pdVarName, mask);
            } else if ((pdVarName != "openedBlackEggDoor" || SealCount() == 3) && TryCommitWorldFlag(packet.SaveDataIndex)) {
                // HKMultiplayerMOD QuestNpcSync.PartnerRoomChange / AsPartnerSawIt (MIT).
                // Station's Set Left runs on load, before anyone speaks. Its only
                // consumer is the actor's own cold-load destroy check. Commit now,
                // but let other Knights see that actor until the writer leaves.
                if (pdVarName == "quirrelLeftStation" && sources.Contains(playerData.CurrentScene)) {
                    playerData.NpcDeparture = packet.SaveDataIndex;
                    OnWorldChanged();
                } else {
                    PublishWorldFlag(packet.SaveDataIndex);
                }
            }
            return;
        }

        if (pdVarName == "mrMushroomState") {
            CommitMushroom(playerData, packet.SaveDataIndex, packet.Value);
            return;
        }
        if (pdVarName != null && (pdVarName is "brettaState" or "marmOutside" ||
                                  Array.IndexOf(FinalSealFlags, pdVarName) >= 0)) {
            // Dreamer side effects were committed above, including concurrent third seals.
            if (playerData.CurrentScene?.StartsWith("Dream_Guardian_", StringComparison.Ordinal) == true) return;
        }

        // The two outro messages can be dismissed independently. The
        // simulator owns the win count, not the first return or TimePasses.
        if (playerData.WarriorRewards && pdVarName == "dungDefenderAwoken") {
            HandleDreamClosure(playerData, pdVarName, packet);
            return;
        }
        if (playerData.WarriorRewards && pdVarName == "dungDefenderLeft") {
            if (packet.Value is [1] && (playerData.IsSceneHost || playerData.CurrentScene == DreamWake.Defender.Room) &&
                ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, SaveDataMapping.Instance.PlayerDataIndices["dungDefenderAwoken"]) &&
                TryCommitWorldFlag(packet.SaveDataIndex)) PublishWorldFlag(packet.SaveDataIndex);
            return;
        }

        // Either Knight can break the sign. Only the native Chance action
        // on the elected Mender can clear it for the next visit.
        if (pdVarName == "menderSignBroken" && packet.Value is [1]) {
            if (playerData.CurrentScene == "Crossroads_01" && TryCommitWorldFlag(packet.SaveDataIndex))
                PublishWorldFlag(packet.SaveDataIndex);
            return;
        }

        // Check whether this save update requires the player to be scene host and do the check for it
        if (!varProps.IgnoreSceneHost && !playerData.IsSceneHost) {
            Logger.Debug("  Player is not scene host, but should be for update, not broadcasting");
            return;
        }

        // Opening pays the Crest. Only a later native Slam by that room's
        // simulator closes the gate. A delayed open snapshot cannot undo it.
        if (pdVarName == "cityGateClosed") {
            var door = PaidDoor.Find("openedCityGate");
            if (packet.Value is [1] && playerData.CurrentScene == door.Scene &&
                ServerSaveData.IsSet(ServerSaveData.GlobalSaveData, SaveDataMapping.Instance.PlayerDataIndices[door.Flag]) &&
                TryCommitWorldFlag(packet.SaveDataIndex)) PublishWorldFlag(packet.SaveDataIndex);
            return;
        }

        // Hornet commits only after the simulator reaches the native retreat boundary.
        if (FullSynchronisation && BossRoster.IsClearFlag(pdVarName)) return;
        if (FullSynchronisation && ServerSaveData.TeammateShadeRecovery &&
            (ShadeChange.PersonalField(pdVarName) ||
             pdVarName == "rancidEggs" && playerData.CurrentScene == ShadeRoster.RitualRoom)) return;
        if (playerData.NailEconomyActive && NailEconomy.IsField(pdVarName)) return;
        if (playerData.MixedQuests && playerData.NailEconomyOffered && pdVarName == NpcGrant.Oro.Ability) return;
        if (pdVarName == ServerSaveData.FalseKnightClear) {
            if (!playerData.BossRetry && BossRoster.Supports(playerData.CurrentScene) && playerData.Room.Lease != 0 &&
                packet.Value.Length == 1 && packet.Value[0] == 1 && CommitEncounterClear(packet.SaveDataIndex, true))
                Logger.Info($"[Boss] cleared {pdVarName} index={packet.SaveDataIndex} room={playerData.Room} peer={id}");
            return;
        }

        var playerSpecific = varProps.SyncType == SaveDataMapping.SyncType.Player;
        var destination = ServerSaveData.GlobalSaveData;
        if (playerSpecific) {
            if (!ServerSaveData.PlayerSaveData.TryGetValue(playerData.AuthKey, out var playerSaveData)) {
                playerSaveData = new Dictionary<ushort, byte[]>();
                ServerSaveData.PlayerSaveData[playerData.AuthKey] = playerSaveData;
            }
            destination = playerSaveData;
            // Permanent gains belong to the campaign member even on a legacy
            // connection that did not negotiate the bench menu.
            if ((playerData.MatchOffered || OwnsLocalSaveCampaign) && pdVarName != null) {
                if (MatchProgress.Permanent(pdVarName) && packet.Value is not [1] &&
                    (packet.Value is not [0] || ServerSaveData.IsSet(playerSaveData, packet.SaveDataIndex))) return;
                if (!MatchProgress.AcceptPersonalLevel(pdVarName, packet.Value, playerSaveData, packet.SaveDataIndex)) return;
            }

            // A delayed personal snapshot must not reopen a milestone or undo a kill.
            // newData (read/unread) and the derived journal totals can change both ways.
            var mapping = SaveDataMapping.Instance;
            var journal = mapping.JournalFields.Contains(packet.SaveDataIndex);
            if (pdVarName == "grubRewards") {
                if (packet.Value.Length != sizeof(int) ||
                    !ServerSaveData.GlobalSaveData.TryGetValue(mapping.PlayerDataIndices["grubsCollected"], out var rescued)) return;
                var released = BitConverter.ToInt32(packet.Value, 0);
                if (released < 0 || released > BitConverter.ToInt32(rescued, 0) ||
                    playerSaveData.TryGetValue(packet.SaveDataIndex, out var prior) && released < BitConverter.ToInt32(prior, 0)) return;
            }
            if (playerData.MixedQuests && playerData.NailEconomyOffered && pdVarName != null) {
                var ids = mapping.PlayerDataIndices;
                foreach (var job in NailEconomy.Divine) {
                    if (pdVarName == job.Upgraded && packet.Value is [1] &&
                        ServerSaveData.IsSet(playerSaveData, ids[job.Held]) &&
                        !ServerSaveData.IsSet(playerSaveData, ids[job.Paid])) return;
                    if ((pdVarName == job.Held && packet.Value is [1] || pdVarName == job.Owned && packet.Value is [0]) &&
                        ServerSaveData.IsSet(playerSaveData, ids[job.Upgraded])) return;
                }
            }
            if (pdVarName == "royalCharmState" && (packet.Value.Length != sizeof(int) ||
                !MatchProgress.RoyalTransition(playerSaveData, BitConverter.ToInt32(packet.Value, 0)))) return;
            if (journal && pdVarName.StartsWith("kills", StringComparison.Ordinal) &&
                (packet.Value.Length != sizeof(int) || playerSaveData.TryGetValue(packet.SaveDataIndex, out var left) &&
                 BitConverter.ToInt32(packet.Value, 0) > BitConverter.ToInt32(left, 0))) return;
            if ((journal && pdVarName.StartsWith("killed", StringComparison.Ordinal) ||
                 pdVarName?.StartsWith("dreamReward", StringComparison.Ordinal) == true ||
                 pdVarName is "gotKingFragment" or "gotQueenFragment" or "gotCharm_36" or "gotShadeCharm" or "xunRewardGiven" or
                     "fragileHealth_unbreakable" or "fragileGreed_unbreakable" or "fragileStrength_unbreakable" or
                     "hunterRewardOffered" or "hasHuntersMark" or "finalGrubRewardCollected" or "mothDeparted" or
                     "slugEncounterComplete") &&
                packet.Value is not [1] && ServerSaveData.IsSet(playerSaveData, packet.SaveDataIndex)) return;

            // The incoming personal snapshot can predate an already committed grant.
            if (NpcGrant.IsEntitlement(pdVarName) &&
                (packet.Value.Length != 1 || packet.Value[0] > 1 || packet.Value[0] == 0 &&
                 ServerSaveData.IsSet(playerSaveData, packet.SaveDataIndex))) return;

            // A personal snapshot queued before the clear can arrive after the grant.
            if (pdVarName == ServerSaveData.BossSceneList &&
                playerSaveData.TryGetValue(packet.SaveDataIndex, out var previous)) {
                var scenes = ServerSaveData.BossScenes(packet.Value);
                var count = scenes.Count;
                foreach (var earned in ServerSaveData.BossScenes(previous))
                    if (ServerSaveData.IsCampaignStatue(earned) && !scenes.Contains(earned))
                        scenes.Add(earned);
                if (count != scenes.Count) packet.Value = EncodeUtil.EncodeSaveDataValue(scenes);
            }
        }

        if (playerData.WarriorRewards && pdVarName == "greyPrinceDefeats" &&
            HandleDreamClosure(playerData, pdVarName, packet)) return;

        if (varProps.Additive) {
            if (pdVarName == null) return;
            var delta = EncodeUtil.DecodeSaveDataValue(pdVarName, packet.Value);
            var before = destination.TryGetValue(packet.SaveDataIndex, out var stored)
                ? EncodeUtil.DecodeSaveDataValue(pdVarName, stored)
                : varProps.InitialValue;
            var merged = (before, delta) switch {
                (int current, int increment) => current + increment,
                (List<string> current, List<string> additions) => current.Union(additions).ToList(),
                (null, _) => delta,
                _ => null
            };
            if (merged == null) return;
            packet.Value = EncodeUtil.EncodeSaveDataValue(merged);
        }

        var cloak = pdVarName == "hasShadowDash" && playerSpecific && packet.Value is [1] &&
                    !ServerSaveData.IsSet(destination, packet.SaveDataIndex);
        if (playerSpecific && pdVarName != null && OwnsLocalSaveCampaign && !OwnsLocalSave(playerData.AuthKey) &&
            MatchProgress.NeedsCheckpoint(pdVarName, packet.Value, destination, packet.SaveDataIndex))
            MemberSaveDue = true;
        destination[packet.SaveDataIndex] = packet.Value;
        if (!playerSpecific && pdVarName != null)
            CommitSharedStatue(ServerSaveData.StatueFor(packet.SaveDataIndex, packet.Value));
        if (cloak) _netServer.GetUpdateManagerForClient(id)?.TraceSession(
            playerData.CurrentScene != "Abyss_10" ? "cloak-elsewhere" :
            playerData.IsSceneHost ? "cloak-owner" : "cloak-peer", id, playerData.Room);
        // A remote Switch Control can enter Hit directly, skipping Player Data?.
        // Commit the downstream reader with the validated shared activation.
        if (persistentItemData != null && SaveDataMapping.SwitchFlags.TryGetValue(persistentItemData, out var field)) {
            var flag = SaveDataMapping.Instance.PlayerDataIndices[field];
            if (TryCommitWorldFlag(flag)) BroadcastWorldFlag(flag);
        }
        if (!playerSpecific) {
            foreach (var idPlayerDataPair in _playerData) {
                var otherId = idPlayerDataPair.Key;
                // For additive properties, it might happen (due to race conditions) that the resulting value needs to
                // be sent to the sender of this packet as well
                if (id == otherId && !varProps.Additive && pdVarName is not ("tramLowerPosition" or "tramRestingGroundsPosition" or "stagPosition")) {
                    continue;
                }

                _netServer.GetUpdateManagerForClient(otherId).SetSaveUpdate(packet.SaveDataIndex, packet.Value);
            }
        }
        OnWorldChanged();
    }
    
    #endregion

    #region IServerManager methods

    /// <inheritdoc />
    public IServerPlayer GetPlayer(ushort id) {
        return TryGetPlayer(id, out var player) ? player : null;
    }

    /// <inheritdoc />
    public bool TryGetPlayer(ushort id, out IServerPlayer player) {
        var found = _playerData.TryGetValue(id, out var playerData);
        player = playerData;

        return found;
    }

    /// <summary>
    /// Check whether a given string message is valid for sending over the network.
    /// </summary>
    /// <param name="message">The string message to check.</param>
    /// <exception cref="ArgumentException">Thrown if the message is null, exceeds the max length or contains
    /// invalid characters.</exception>
    private void CheckValidMessage(string message) {
        if (message == null) {
            throw new ArgumentException("Message cannot be null");
        }

        if (message.Length > ChatMessage.MaxMessageLength) {
            throw new ArgumentException($"Message length exceeds max length of {ChatMessage.MaxMessageLength}");
        }
    }

    /// <inheritdoc />
    public void SendMessage(ushort id, string message) {
        CheckValidMessage(message);

        var updateManager = _netServer.GetUpdateManagerForClient(id);
        
        // Break message up in parts denoted by newline
        var messages = message.Split('\n');
        foreach (var line in messages) {
            updateManager?.AddChatMessage(line);
        }
    }

    /// <inheritdoc />
    public void SendMessage(IServerPlayer player, string message) {
        if (player == null) {
            throw new ArgumentException("Player cannot be null");
        }

        SendMessage(player.Id, message);
    }

    /// <inheritdoc />
    public void BroadcastMessage(string message) {
        CheckValidMessage(message);

        foreach (var player in _playerData.Values) {
            SendMessage(player.Id, message);
        }
    }

    /// <inheritdoc />
    public void DisconnectPlayer(ushort id, DisconnectReason reason) {
        if (!_playerData.TryGetValue(id, out _)) {
            throw new ArgumentException("There is no player connected with the given ID");
        }

        InternalDisconnectPlayer(id, reason);
    }

    /// <inheritdoc />
    public void ApplyServerSettings(ServerSettings serverSettings) {
        if (serverSettings == null) {
            throw new ArgumentException("Cannot apply null ServerSettings", nameof(serverSettings));
        }
    
        // If these ServerSettings instances are equal in value, we can immediately return
        if (InternalServerSettings.Equals(serverSettings)) {
            return;
        }
        
        // Set all properties of the given instance and then call the OnUpdate method to network the changes
        InternalServerSettings.SetAllProperties(serverSettings);
        OnUpdateServerSettings();
    }

    #endregion
}
