using System;
using System.Timers;
using Hkmp.Logging;
using Hkmp.Networking.Chunk;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Connection;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Networking.Server;

/// <summary>
/// Server-side manager for handling the initial connection to a new client.
/// </summary>
internal class ServerConnectionManager : ConnectionManager {
    /// <summary>
    /// Server-side chunk sender used to handle sending chunks.
    /// </summary>
    private readonly ServerChunkSender _chunkSender;
    /// <summary>
    /// Server-side chunk received used to receive chunks.
    /// </summary>
    private readonly ServerChunkReceiver _chunkReceiver;

    /// <summary>
    /// The ID of the client that this class manages.
    /// </summary>
    private readonly ushort _clientId;
    internal bool GiftsOffered { get; set; }
    internal string ProductVersion { get; set; }
    internal bool EssenceOffered { get; set; }
    internal bool GhostClaimsOffered { get; set; }
    internal bool GravesOffered { get; set; }
    internal bool FinaleOffered { get; set; }
    internal bool JournalOffered { get; set; }
    internal bool ChallengesOffered { get; set; }
    internal bool MixedQuestsOffered { get; set; }
    internal bool MatchOffered { get; set; }
    internal bool PeerMatchOffered;
    internal bool RoyalMatchOffered;
    internal bool CopyOffered;
    internal bool CharacterSlotOffered;
    internal bool CharacterRecordOffered;
    internal bool MatchExtrasOffered { get; set; }
    internal bool RoomViewOffered { get; set; }
    internal bool KeyPaymentsOffered { get; set; }
    internal bool ShadeOffered { get; set; }

    /// <summary>
    /// Timer that triggers when the connection takes too long and thus times out.
    /// </summary>
    private readonly Timer _timeoutTimer;

    /// <summary>
    /// Event that is called when the client has sent the client info, and thus we can check the connection request.
    /// </summary>
    public event Action<ushort, ClientInfo, ServerInfo> ConnectionRequestEvent;
    /// <summary>
    /// Event that is called when the connection times out.
    /// </summary>
    public event Action ConnectionTimeoutEvent;

    public ServerConnectionManager(
        PacketManager packetManager,
        ServerChunkSender chunkSender,
        ServerChunkReceiver chunkReceiver,
        ushort clientId
    ) : base(packetManager) {
        _chunkSender = chunkSender;
        _chunkReceiver = chunkReceiver;

        _clientId = clientId;

        _timeoutTimer = new Timer {
            Interval = TimeoutMillis,
            AutoReset = false
        };
        _timeoutTimer.Elapsed += (_, _) => ConnectionTimeoutEvent?.Invoke();

        _chunkReceiver.ChunkReceivedEvent += OnChunkReceived;
    }

    /// <summary>
    /// Start accepting connections, which will start the timeout timer.
    /// </summary>
    public void StartAcceptingConnection() {
        Logger.Debug("StartAcceptingConnection");
        
        _timeoutTimer.Start();
    }

    /// <summary>
    /// Stop accepting connections, which will stop the timeout timer.
    /// </summary>
    public void StopAcceptingConnection() {
        Logger.Debug("StopAcceptingConnection");
        
        _timeoutTimer.Stop();
    }

    private bool _processed;

    /// <summary>
    /// Process the given (received) client info. This will invoke the <see cref="ConnectionRequestEvent"/> and
    /// communicate the resulting server info back to the client.
    /// </summary>
    /// <param name="clientInfo"></param>
    public void ProcessClientInfo(ClientInfo clientInfo) {
        if (_processed) return;
        _processed = true;

        Logger.Debug($"Received client info from client with ID: {_clientId}");

        var serverInfo = new ServerInfo();

        try {
            ConnectionRequestEvent?.Invoke(_clientId, clientInfo, serverInfo);
        } catch (Exception e) {
            Logger.Error($"Exception occurred while executing the connection request event:\n{e}");
        }

        var connectionPacket = new ClientConnectionPacket();
        connectionPacket.SetSendingPacketData(ClientConnectionPacketId.ServerInfo, serverInfo);

        var packet = new Packet.Packet();
        if (serverInfo.FullSynchronisation && clientInfo.BossParticipants)
            connectionPacket.SetSendingPacketData(ClientConnectionPacketId.BossParticipantsV1, new EmptyData());
        if (serverInfo.FullSynchronisation && clientInfo.BossRetry)
            connectionPacket.SetSendingPacketData(ClientConnectionPacketId.BossRetryV1, new EmptyData());
        if (serverInfo.FullSynchronisation && clientInfo.VictoryRevival)
            connectionPacket.SetSendingPacketData(ClientConnectionPacketId.VictoryRevivalV1, new EmptyData());
        if (serverInfo.FullSynchronisation && clientInfo.HornetAdmission)
            connectionPacket.SetSendingPacketData(ClientConnectionPacketId.HornetAdmissionV1, new EmptyData());
        if (serverInfo.FullSynchronisation && clientInfo.DetachedFlight)
            connectionPacket.SetSendingPacketData(ClientConnectionPacketId.DetachedFlightV1, new EmptyData());
        if (serverInfo.FullSynchronisation && clientInfo.HealthScaling && serverInfo.Population != null)
            connectionPacket.SetSendingPacketData(ClientConnectionPacketId.HealthScalingV1, serverInfo.Population);
        if (serverInfo.FullSynchronisation && clientInfo.BossTargeting)
            connectionPacket.SetSendingPacketData(ClientConnectionPacketId.BossTargetingV1, new EmptyData());
        connectionPacket.CreatePacket(packet);
        if (serverInfo.FullSynchronisation) AdmissionProfile.Local.Write(packet);
        RoomStamp.WriteProtocol(packet, clientInfo.HornetLifecycle, serverInfo.FixedLoot);

        _chunkSender.EnqueuePacket(packet);
    }

    /// <summary>
    /// Callback method for when a chunk is received. Will construct a connection packet and try to read the chunk
    /// into it. If successful, will let the packet manager handle the data in it.
    /// </summary>
    /// <param name="packet">The raw packet that contains the data from the chunk.</param>
    private void OnChunkReceived(Packet.Packet packet) {
        var connectionPacket = new ServerConnectionPacket();
        if (!connectionPacket.ReadPacket(packet)) {
            Logger.Debug($"Received malformed connection packet chunk from client: {_clientId}");
            return;
        }

        var fields = connectionPacket.GetPacketData();
        if (fields.TryGetValue(ServerConnectionPacketId.ClientInfo, out var info)) {
            ((ClientInfo) info).BossRetry = connectionPacket.TakeRetryCapability();
            ((ClientInfo) info).VictoryRevival = connectionPacket.TakeVictoryCapability();
            ((ClientInfo) info).HornetAdmission = connectionPacket.TakeAdmissionCapability();
            ((ClientInfo) info).DetachedFlight = connectionPacket.TakeFlightCapability();
            ((ClientInfo) info).HealthScaling = connectionPacket.TakeScalingCapability();
            ((ClientInfo) info).BossTargeting = connectionPacket.TakeTargetingCapability();
            ((ClientInfo) info).BossParticipants = connectionPacket.TakeBossCapability();
            AdmissionProfile.ReadLogin(packet, (ClientInfo) info);
            ((ClientInfo) info).SupportsRoomProtocol = RoomStamp.ReadProtocol(packet, out var hornetLifecycle, out var fixedLoot);
            ((ClientInfo) info).HornetLifecycle = hornetLifecycle;
            ((ClientInfo) info).FixedLoot = fixedLoot;
        }

        PacketManager.HandleServerConnectionPacket(_clientId, connectionPacket);
    }
}
