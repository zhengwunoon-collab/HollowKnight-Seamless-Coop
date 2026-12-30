using Hkmp.Game.Client.Save;
using Hkmp.Game.Command.Server;
using Hkmp.Game.Server.Save;
using Hkmp.Game.Settings;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using Hkmp.Networking.Server;
using Hkmp.Ui;
using Modding;
using Hkmp.Util;

namespace Hkmp.Game.Server;

/// <summary>
/// Specialization of <see cref="ServerManager"/> that adds handlers for the mod specific things.
/// </summary>
internal class ModServerManager : ServerManager {
    /// <summary>
    /// The UiManager instance for registering events for starting and stopping a server.
    /// </summary>
    private readonly UiManager _uiManager;
    
    /// <summary>
    /// The mod settings instance for retrieving the auth key of the local player to set player save data when
    /// hosting a server.
    /// </summary>
    private readonly ModSettings _modSettings;
    
    /// <summary>
    /// The settings command.
    /// </summary>
    private readonly SettingsCommand _settingsCommand;
    
    /// <summary>
    /// Save data that was loaded from selecting a save file. Will be retroactively applied to a server, if one was
    /// requested to be started after selecting a save file.
    /// </summary>
    private ModSaveFile _vanillaSidecar;
    private ServerSaveData _loadedLocalSaveData;
    
    public ModServerManager(
        NetServer netServer,
        PacketManager packetManager,
        ServerSettings serverSettings,
        UiManager uiManager,
        ModSettings modSettings
    ) : base(netServer, packetManager, serverSettings) {
        _uiManager = uiManager;
        _modSettings = modSettings;
        _settingsCommand = new SettingsCommand(this, InternalServerSettings);
    }

    protected override int BossBonus => _modSettings.BossBonus;
    protected override bool OwnsLocalSave(string member) => member == _modSettings.AuthKey;
    // Keep command permissions stable through teardown, even after the title
    // scene has cleared the active slot.
    private bool _managedCampaign;
    protected override bool OwnsLocalSaveCampaign => _managedCampaign;

    /// <inheritdoc />
    public override void Initialize() {
        base.Initialize();
        CampaignFiles.Install();
        PublishGrave = CampaignFiles.CommitPersonal;
        MonoBehaviourUtil.Instance.OnUpdateEvent += CommitGraves;
        PublishMatch = CampaignFiles.CommitMatch;
        MonoBehaviourUtil.Instance.OnUpdateEvent += CommitMatches;
        MonoBehaviourUtil.Instance.OnUpdateEvent += SaveMemberProgress;
        CampaignFiles.Snapshot += native => {
            lock (_roomLock) {
                // A regular host save can collect a pending request too.
                if (MemberSaveDue) TakeMemberSave();
                if (Client.PlayableHero.Current?.CaptureCharacter() is { } character &&
                    (!ServerSaveData.FixedLoot || CharacterRecord.SamePool(
                        ServerSaveData.Characters.TryGetValue(_modSettings.AuthKey, out var previous) ? previous : null, character)))
                    ServerSaveData.Characters[_modSettings.AuthKey] = character;
                return new CampaignSave {
                    Native = native,
                    SplitGodhome = true,
                    CampaignOwner = _modSettings.AuthKey,
                    AllowMatchHost = AllowMatchHost,
                    AllowPartnerTravel = AllowPartnerTravel,
                    FriendlyKnockback = KnockbackMode,
                    Members = ModSaveFile.FromServerSaveData(ServerSaveData),
                    World = EncodeUtil.ConvertFromServerSaveData(ServerSaveData.GlobalSaveData)
                };
            }
        };
        
        // Start addon loading once all mods have finished loading
        ModHooks.FinishedLoadingModsHook += AddonManager.LoadAddons;

        // Register handlers for UI events
        _uiManager.RequestServerStartHostEvent += port => OnRequestServerStartHost(port, _modSettings.FullSynchronisation);
        _uiManager.RequestServerStopHostEvent += Stop;
        _netServer.ShutdownEvent += () => {
            if (_uiManager.Steam?.Hosting == true) _uiManager.Steam.Close();
        };

        // Register application quit handler
        ModHooks.ApplicationQuitHook += () => {
            if (CampaignFiles.Hosting) global::GameManager.instance.SaveGame();
            Stop();
            _uiManager.Steam?.Dispose();
        };
    }

    // Coalesce changes into the existing atomic campaign writer. Never invoke
    // Unity on the network thread or snapshot a loading, dead or locked host.
    private void SaveMemberProgress() {
        if ((!MemberSaveDue && !CampaignFiles.RetryMemberSave) || !_managedCampaign || !Hosting || !CampaignFiles.Hosting ||
            !SaveManager.CanSettleReward() || global::GameManager.instance.gameState != GlobalEnums.GameState.PLAYING ||
            HeroController.instance.controlReqlinquished) return;
        if (CampaignFiles.RetryMemberSave) CampaignFiles.TraceSave("retry");
        lock (_roomLock) TakeMemberSave();
        global::GameManager.instance.SaveGame();
    }

    // Under the room lock. A new request arms one retry on the next safe
    // update. Publication disarms it. A repeated failure waits for a new
    // request or an ordinary host save instead of retrying every frame.
    private void TakeMemberSave() {
        CampaignFiles.RetryMemberSave = MemberSaveDue;
        MemberSaveDue = false;
    }

    /// <summary>
    /// Callback method for when the UI requests the server to be started as a host.
    /// </summary>
    /// <param name="port">The port to start the server on.</param>
    /// <param name="fullSynchronisation">Whether full synchronisation is enabled.</param>
    private void OnRequestServerStartHost(int port, bool fullSynchronisation) {
        _managedCampaign = fullSynchronisation && CampaignFiles.Hosting;
        ServerSaveData.BranchFamily = _managedCampaign ? CampaignFiles.Family : System.Guid.Empty;
        if (!_managedCampaign) ServerSaveData.Characters.Clear();
        MemberSaveDue = false;
        // Resolve the sender's language on the game thread, before network callbacks.
        LegacyGuestNotice = _managedCampaign && _modSettings.AutoCheckUpdates && PeerRelease.Offer != null
            ? UiManager.Label("legacyPeerBuild", PeerRelease.Local) : null;
        if (_managedCampaign) {
            var record = _uiManager.SelectedCampaign;
            AllowMatchHost = record?.AllowMatchHost == true;
            AllowPartnerTravel = record?.AllowPartnerTravel == true;
            KnockbackMode = record is { FriendlyKnockback: <= 2 } ? record.FriendlyKnockback : (byte) 0;
            var saved = record?.ReadProgress() ?? new ServerSaveData();
            ServerSaveData.PlayerSaveData = saved.PlayerSaveData;
            ServerSaveData.OrdinaryWorld = saved.OrdinaryWorld;
            ServerSaveData.Shades = saved.Shades;
            ServerSaveData.Characters = saved.Characters;
            ServerSaveData.Returns = saved.Returns;
            ServerSaveData.TeammateShadeRecovery = saved.TeammateShadeRecovery;
            ServerSaveData.GlobalSaveData = record == null
                ? SaveManager.GetCurrentSaveData(true)
                : saved.GlobalSaveData;
            ServerSaveData.RestoreRecordOwnership();
            ServerSaveData.FixedLoot = saved.FixedLoot;
            if (ServerSaveData.TeammateShadeRecovery) ServerSaveData.EnableFixedLoot();
            if (record == null) {
                ServerSaveData.PlayerSaveData[_modSettings.AuthKey] = SaveManager.GetCurrentSaveData(false);
            } else if (ServerSaveData.PlayerSaveData.TryGetValue(_modSettings.AuthKey, out var owner)) {
                var native = record.Native.playerData;
                MatchProgress.RestoreOwner(owner, native.GetBoolInternal);
                if (record.PendingOwnerMatch == null)
                    MatchProgress.RestoreRoyalOwner(owner, native.royalCharmState, native.charmsOwned, native.GetBoolInternal);
            }
        } else if (fullSynchronisation) {
            ServerSaveData.FixedLoot = false;
            // Get the global save data from the save manager, which obtains the global save data from the loaded
            // save file that the user selected
            ServerSaveData.GlobalSaveData = SaveManager.GetCurrentSaveData(true);

            // Then we import the player save data from the (potentially) loaded modded save file from the user selected
            // save file
            ServerSaveData.OrdinaryWorld = _loadedLocalSaveData?.OrdinaryWorld.Copy() ?? new();
            if (_loadedLocalSaveData != null) {
                ServerSaveData.PlayerSaveData = _loadedLocalSaveData.PlayerSaveData;
                ServerSaveData.Shades = _loadedLocalSaveData.Shades;
                ServerSaveData.Returns = _loadedLocalSaveData.Returns;
                ServerSaveData.TeammateShadeRecovery = _loadedLocalSaveData.TeammateShadeRecovery;
            }

            // Lastly, we get the player save data from the save manager, which obtains the player save data from the
            // loaded save file that the user selected. We add this data to the server save as the local player
            ServerSaveData.PlayerSaveData[_modSettings.AuthKey] = SaveManager.GetCurrentSaveData(false);
            ServerSaveData.RestoreGodhome();
        }

        if (fullSynchronisation) {
            GrimmchildGift.RestoreFlames(ServerSaveData.GlobalSaveData);
            RestoreSeals();
        }
        _netServer.SteamOnly = port == 0 && _uiManager.Steam?.Hosting == true;
        Start(port, fullSynchronisation);
        if (_uiManager.Steam?.Server is { } steam) _netServer.AttachSteam(steam);
    }

    /// <inheritdoc />
    protected override void RegisterCommands() {
        base.RegisterCommands();

        CommandManager.RegisterCommand(_settingsCommand);
    }

    /// <inheritdoc />
    protected override void DeregisterCommands() {
        base.DeregisterCommands();
        
        CommandManager.DeregisterCommand(_settingsCommand);
    }

    /// <summary>
    /// Callback for when a local save is loaded.
    /// </summary>
    /// <param name="modSaveFile">The deserialized ModSaveFile instance.</param>
    public void OnLoadLocal(ModSaveFile modSaveFile) {
        _vanillaSidecar = modSaveFile;
        _loadedLocalSaveData = modSaveFile.ToServerSaveData();
    }

    /// <summary>
    /// Callback for when a local save is saved.
    /// </summary>
    /// <returns>The ModSaveFile instance to serialize to file.</returns>
    public ModSaveFile OnSaveLocal() {
        return _vanillaSidecar ?? new ModSaveFile();
    }
}
