using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using Hkmp.Api.Server;
using Hkmp.Api.Server.Networking;
using Hkmp.Logging;
using Hkmp.Networking.Packet.Connection;
using Hkmp.Networking.Packet.Data;
using Hkmp.Networking.Packet.Update;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Transport;

namespace Hkmp.Networking.Server;

/// <summary>
/// Server that manages connection with clients.
/// </summary>
internal class NetServer : INetServer {
    /// <summary>
    /// The time to throttle a client after they were rejected connection in milliseconds.
    /// </summary>
    private const int ThrottleTime = 2500;

    /// <summary>
    /// The packet manager instance.
    /// </summary>
    private readonly PacketManager _packetManager;
    
    /// <summary>
    /// Underlying DTLS server instance.
    /// </summary>
    private readonly DtlsServer _dtlsServer;
    private SteamEncryptedTransportServer _steam;
    internal bool SteamOnly { get; set; }

    internal void AttachSteam(SteamEncryptedTransportServer steam) {
        _steam = steam;
        steam.ClientConnectedEvent += OnSteamClient;
        steam.PeerLeft += OnSteamDeparture;
        steam.Start(0);
    }

    private void OnSteamClient(IEncryptedTransportClient peer) {
        var transport = (SteamEncryptedTransportClient) peer;
        var client = new NetServerClient(null, _packetManager, null) { Steam = transport };
        client.UpdateManager.ReliableSend = transport.SendReliable;
        client.UpdateManager.SteamWriter = transport.Writer;
        if (transport.Writer != null) transport.Writer.Slot = client.Id;
        client.UpdateManager.Timing = transport.Timing;
        StartPeer(client);
        transport.DataReceivedEvent += (data, length) => {
            if (transport.Overflow) return;
            if (Interlocked.Increment(ref transport.Queued) > SteamFrame.QueueLimit) {
                Interlocked.Decrement(ref transport.Queued);
                transport.Overflow = true;
                return;
            }
            _receivedQueue.Enqueue(new ReceivedData { Steam = client, Buffer = data, NumReceived = length, Arrival = SteamTiming.Now });
            _processingWaitHandle.Set();
        };
    }

    private void OnSteamDeparture(SteamEncryptedTransportClient peer) {
        foreach (var client in _clientsById.Values) {
            if (client.Steam == peer) HandleClientTimeout(client, true);
        }
    }


    /// <summary>
    /// Dictionary mapping IP end-points to net server clients.
    /// </summary>
    private readonly ConcurrentDictionary<IPEndPoint, NetServerClient> _clientsByEndPoint;

    /// <summary>
    /// Dictionary mapping client IDs to net server clients.
    /// </summary>
    private readonly ConcurrentDictionary<ushort, NetServerClient> _clientsById;

    /// <summary>
    /// Dictionary for the IP addresses of clients that have their connection throttled mapped to a stopwatch
    /// that keeps track of their last connection attempt. The client may use different local ports to establish
    /// connection so we only register the address and not the port as with established clients.
    /// </summary>
    private readonly ConcurrentDictionary<IPAddress, Stopwatch> _throttledClients;

    /// <summary>
    /// Concurrent queue that contains received data from a client ready for processing.
    /// </summary>
    private readonly ConcurrentQueue<ReceivedData> _receivedQueue;
    
    /// <summary>
    /// Wait handle for inter-thread signalling when new data is ready to be processed.
    /// </summary>
    private readonly AutoResetEvent _processingWaitHandle;

    /// <summary>
    /// Cancellation token source for all threads of the server.
    /// </summary>
    private CancellationTokenSource _taskTokenSource;

    /// <summary>
    /// Event that is called when a client times out.
    /// </summary>
    public event Action<ushort> ClientTimeoutEvent;

    /// <summary>
    /// Event that is called when the server shuts down.
    /// </summary>
    public event Action ShutdownEvent;

    /// <summary>
    /// Event that is called when a new client wants to connect.
    /// </summary>
    public event Action<NetServerClient, ClientInfo, ServerInfo> ConnectionRequestEvent;

    /// <inheritdoc />
    public bool IsStarted { get; private set; }

    public NetServer(PacketManager packetManager) {
        _packetManager = packetManager;

        _dtlsServer = new DtlsServer();

        _clientsByEndPoint = new ConcurrentDictionary<IPEndPoint, NetServerClient>();
        _clientsById = new ConcurrentDictionary<ushort, NetServerClient>();
        _throttledClients = new ConcurrentDictionary<IPAddress, Stopwatch>();

        _receivedQueue = new ConcurrentQueue<ReceivedData>();
        
        _processingWaitHandle = new AutoResetEvent(false);
        
        _packetManager.RegisterServerConnectionPacketHandler<ClientInfo>(
            ServerConnectionPacketId.ClientInfo, 
            OnClientInfoReceived
        );
    }

    /// <summary>
    /// Starts the server on the given port.
    /// </summary>
    /// <param name="port">The networking port.</param>
    public void Start(int port) {
        if (IsStarted) {
            Stop();
        }
        
        Logger.Info($"Starting NetServer on port {port}");
        IsStarted = true;
        
        if (!SteamOnly) _dtlsServer.Start(port);

        // Create a cancellation token source for the tasks that we are creating
        _taskTokenSource = new CancellationTokenSource();

        // Start a thread for handling the processing of received data
        // Capture this run before starting. An immediate reopen can already own the next token.
        var lifetime = _taskTokenSource;
        new Thread(() => {
            try {
                StartProcessing(lifetime.Token);
            } finally {
                // Dispose only after Cancel has finished signalling this run's wait handle.
                lock (lifetime) lifetime.Dispose();
            }
        }) { IsBackground = true }.Start();

        if (!SteamOnly) _dtlsServer.DataReceivedEvent += OnDataReceived;
    }

    /// <summary>
    /// Callback method for when data is received from the DTLS server. Will enqueue the data in the queue.
    /// </summary>
    /// <param name="dtlsServerClient">The DTLS server client from which the data was received.</param>
    /// <param name="buffer">Byte array for the buffer of data.</param>
    /// <param name="length">The number of bytes in the array that can be read.</param>
    private void OnDataReceived(DtlsServerClient dtlsServerClient, byte[] buffer, int length) {
        _receivedQueue.Enqueue(new ReceivedData {
            DtlsServerClient = dtlsServerClient,
            Buffer = buffer,
            NumReceived = length
        });
        _processingWaitHandle.Set();
    }

    /// <summary>
    /// Starts processing queued network data.
    /// </summary>
    /// <param name="token">The cancellation token for checking whether this task is requested to cancel.</param>
    private void StartProcessing(CancellationToken token) {
        WaitHandle[] waitHandles = [ _processingWaitHandle, token.WaitHandle ];

        while (!token.IsCancellationRequested) {
            WaitHandle.WaitAny(waitHandles);

            while (!token.IsCancellationRequested && _receivedQueue.TryDequeue(out var receivedData)) {
                // A decrypted datagram may still be queued when its connection retires.
                if (receivedData.Steam is { } steam) {
                    var queued = Interlocked.Decrement(ref steam.Steam.Queued) + 1;
                    steam.UpdateManager.Timing?.Dispatch(receivedData.Arrival, queued);
                    if (steam.Steam.Active && _clientsById.TryGetValue(steam.Id, out var active) && active == steam) {
                        var frames = PacketManager.HandleReceivedData(receivedData.Buffer, receivedData.NumReceived,
                            ref steam.SteamLeftover);
                        if (frames.Count == 0) steam.UpdateManager.Timing?.NoFrame(steam.SteamLeftover != null);
                        HandleClientPackets(steam, frames);
                    }
                    continue;
                }
                var dtlsServerClient = receivedData.DtlsServerClient;
                if (dtlsServerClient.ReceiveLoopTokenSource.IsCancellationRequested) continue;

                var endPoint = dtlsServerClient.EndPoint;

                if (!_clientsByEndPoint.TryGetValue(endPoint, out var client)) {
                    // If the client is throttled, check their stopwatch for how long still
                    if (_throttledClients.TryGetValue(endPoint.Address, out var clientStopwatch)) {
                        if (clientStopwatch.ElapsedMilliseconds < ThrottleTime) {
                            // Reset stopwatch and ignore packets so the client times out
                            clientStopwatch.Restart();
                            continue;
                        }

                        // Stopwatch exceeds max throttle time so we remove the client from the dict
                        _throttledClients.TryRemove(endPoint.Address, out _);
                    }

                    Logger.Info(
                        $"Received packet from unknown client with address: {endPoint.Address}:{endPoint.Port}, creating new client");

                    // We didn't find a client with the given address, so we assume it is a new client
                    // that wants to connect
                    client = CreateNewClient(dtlsServerClient);
                }

                var packets = PacketManager.HandleReceivedData(receivedData.Buffer, receivedData.NumReceived,
                    ref dtlsServerClient.LeftoverData, client.UpdateManager.Segments);
                HandleClientPackets(client, packets);
            }
        }
    }

    /// <summary>
    /// Create a new client and start sending UDP updates and registering the timeout event.
    /// </summary>
    /// <param name="dtlsServerClient">The DTLS server client to create the client from.</param>
    /// <returns>A new net server client instance.</returns>
    private NetServerClient CreateNewClient(DtlsServerClient dtlsServerClient) {
        var netServerClient = new NetServerClient(dtlsServerClient.DtlsTransport, _packetManager, dtlsServerClient.EndPoint);
        
        _clientsByEndPoint.TryAdd(dtlsServerClient.EndPoint, netServerClient);
        StartPeer(netServerClient);
        return netServerClient;
    }

    private void StartPeer(NetServerClient netServerClient) {
        netServerClient.ChunkSender.Start();

        netServerClient.ConnectionManager.ConnectionRequestEvent += OnConnectionRequest;
        netServerClient.ConnectionManager.ConnectionTimeoutEvent += () => HandleClientTimeout(netServerClient);
        netServerClient.ConnectionManager.StartAcceptingConnection();

        netServerClient.UpdateManager.TimeoutEvent += () => HandleClientTimeout(netServerClient);
        netServerClient.UpdateManager.StartUpdates();

        _clientsById.TryAdd(netServerClient.Id, netServerClient);
    }

    /// <summary>
    /// Handles the event when a client times out. Disconnects the UDP client and cleans up any references
    /// to the client.
    /// </summary>
    /// <param name="client">The client that timed out.</param>
    private void HandleClientTimeout(NetServerClient client, bool departed = false) {
        var id = client.Id;

        // A timer can be queued just before a fresh receive or a login
        // completing. Recheck like NetClient.OnUpdateTimedOut. An explicit
        // Steam departure is final, but only for this exact connection.
        if (!_clientsById.TryGetValue(id, out var current) || current != client ||
            !departed && client.IsRegistered && !client.UpdateManager.IsTimedOut) return;

        // Only execute the client timeout callback if the client is registered and thus has an ID
        if (client.IsRegistered) {
            var path = client.Steam == null ? "" : client.Steam.Writer == null ? " path=loopback" : " path=peer";
            client.UpdateManager.TraceSession(departed ? "steam-departure" : "peer-timeout", id, context: path);
            ClientTimeoutEvent?.Invoke(id);
        }

        client.Disconnect();
        ReleasePeer(client);
        _clientsById.TryRemove(id, out _);

        Logger.Info(departed ? $"Steam peer {id} left" : $"Client {id} timed out");
    }

    /// <summary>
    /// Handle a list of packets from a registered client.
    /// </summary>
    /// <param name="client">The registered client.</param>
    /// <param name="packets">The list of packets to handle.</param>
    private void HandleClientPackets(NetServerClient client, List<Packet.Packet> packets) {
        var id = client.Id;

        foreach (var packet in packets) {
            // Create a server update packet from the raw packet instance
            var serverUpdatePacket = new ServerUpdatePacket();
            if (!serverUpdatePacket.ReadPacket(packet)) {
                client.UpdateManager.Timing?.BadPacket();
                // If ReadPacket returns false, we received a malformed packet
                if (client.IsRegistered) {
                    // Since the client is registered already, we simply ignore the packet
                    continue;
                }

                // If the client is not yet registered, we log the malformed packet, and throttle the client
                Logger.Debug($"Received malformed packet from client with IP: {client.EndPoint}");

                // We throttle the client, because chances are that they are using an outdated version of the
                // networking protocol, and keeping connection will potentially never time them out
                if (client.Steam == null) _throttledClients[client.EndPoint.Address] = Stopwatch.StartNew();

                continue;
            }

            client.UpdateManager.OnReceivePacket<ServerUpdatePacket, ServerUpdatePacketId>(serverUpdatePacket);

            // First process slice or slice ack data if it exists and pass it onto the chunk sender or chunk receiver
            if (client.IsRegistered) client.UpdateManager.Fragments.Apply(serverUpdatePacket, client.UpdateManager.ReceivedThrough);
            var packetData = serverUpdatePacket.GetPacketData();
            if (packetData.TryGetValue(ServerUpdatePacketId.Slice, out var sliceData)) {
                packetData.Remove(ServerUpdatePacketId.Slice);
                if (!client.IsRegistered) {
                    client.ConnectionManager.ShadeOffered |= serverUpdatePacket.ShadeCapability;
                    if (packetData.TryGetValue(ServerUpdatePacketId.SaveUpdate, out var offer) &&
                        offer is PacketDataCollection<SaveUpdate> values) {
                        if (values.DataInstances.Find(item => item is SaveUpdate { SaveDataIndex: PeerRelease.Index })
                            is SaveUpdate version)
                            client.ConnectionManager.ProductVersion ??= PeerRelease.Read(version.Value);
                        client.ConnectionManager.GiftsOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == GeoGift.Index && entry.Value is [1]);
                        client.ConnectionManager.EssenceOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == WarriorEssence.OfferIndex && entry.Value is [1]);
                        client.ConnectionManager.GhostClaimsOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == WarriorEssence.OfferIndex && entry.Value is [2]);
                        client.ConnectionManager.GravesOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == WarriorEssence.OfferIndex && entry.Value is [3]);
                        client.ConnectionManager.FinaleOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == Finale.Offer && entry.Value is [1]);
                        client.ConnectionManager.JournalOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == SaveUpdate.PersonalJournal && entry.Value is [1]);
                        client.ConnectionManager.MixedQuestsOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == SaveUpdate.MixedQuests && entry.Value is [1]);
                        client.ConnectionManager.ChallengesOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == GodhomeDoor.Index && entry.Value is [1]);
                        client.SegmentsOffered |= client.Steam == null && values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == UdpSegments.Offer && entry.Value is [1]);
                        client.ConnectionManager.RoomViewOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == RoomFrame.Index && entry.Value is [1]);
                        client.ConnectionManager.MatchOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == MatchLevel.Index && entry.Value is [1]);
                        client.ConnectionManager.MatchExtrasOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == MatchLevel.Index && entry.Value is [2]);
                        client.ConnectionManager.PeerMatchOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == MatchLevel.Index && entry.Value is [3]);
                        client.ConnectionManager.CharacterSlotOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == MatchLevel.Index && entry.Value is [6]);
                        client.ConnectionManager.CharacterRecordOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == MatchLevel.Index && entry.Value is [8]);
                        client.ConnectionManager.CopyOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == MatchLevel.Index && entry.Value is [5]);
                        client.ConnectionManager.RoyalMatchOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == MatchLevel.Index && entry.Value is [4]);
                        client.ConnectionManager.KeyPaymentsOffered |= values.DataInstances.Exists(item =>
                            item is SaveUpdate entry && entry.SaveDataIndex == KeyPayments.UpdateIndex && entry.Value is [1]);
                    }
                }
                client.ChunkReceiver.ProcessReceivedData((SliceData) sliceData);
            }

            if (packetData.TryGetValue(ServerUpdatePacketId.SliceAck, out var sliceAckData)) {
                packetData.Remove(ServerUpdatePacketId.SliceAck);
                client.ChunkSender.ProcessReceivedData((SliceAckData) sliceAckData);
            }
            
            // Then, if the client is registered, we let the packet manager handle the rest of the data
            if (client.IsRegistered) {
                // Let the packet manager handle the received data
                _packetManager.HandleServerUpdatePacket(id, serverUpdatePacket);
            }
        }
    }

    private void ReleasePeer(NetServerClient client) {
        if (client.Steam != null) {
            _steam?.DisconnectClient(client.Steam);
        } else {
            _dtlsServer.DisconnectClient(client.EndPoint);
            _clientsByEndPoint.TryRemove(client.EndPoint, out _);
        }
    }

    /// <summary>
    /// Callback method for when a connection request is received.
    /// </summary>
    /// <param name="clientId">The ID of the client.</param>
    /// <param name="clientInfo">The client info instance containing details about the client.</param>
    /// <param name="serverInfo">The server info instance that should be modified to reflect whether the client's
    /// connection is accepted or not.</param>
    private void OnConnectionRequest(ushort clientId, ClientInfo clientInfo, ServerInfo serverInfo) {
        if (!_clientsById.TryGetValue(clientId, out var client)) {
            Logger.Error($"Connection request for client without known ID: {clientId}");
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = SystemText.Wire("unknownClient");

            return;
        }
        
        // Invoke the connection request event ourselves first, then check the result
        ConnectionRequestEvent?.Invoke(client, clientInfo, serverInfo);

        if (serverInfo.ConnectionResult == ServerConnectionResult.Accepted) {
            client.IsRegistered = true;
            if (serverInfo.FullSynchronisation && client.SegmentsOffered) {
                serverInfo.CurrentSave.SaveData[UdpSegments.Offer] = [1];
                client.UpdateManager.Segments = new UdpSegments { Enabled = true };
            }
            client.UpdateManager.TraceSession("admit", clientId);
            if (serverInfo.FullSynchronisation) client.UpdateManager.UseSessionTimeout();
            client.ConnectionManager.StopAcceptingConnection();
        } else {
            // ProcessClientInfo queues the reply *after* this callback. An idle sender hasn't sent it yet.
            if (client.Steam == null) _throttledClients[client.EndPoint.Address] = Stopwatch.StartNew();
            client.ChunkSender.ChunkAcknowledged += () => OnClientDisconnect(clientId);
        }
    }

    /// <summary>
    /// Callback method for when client info is received in a connection packet.
    /// </summary>
    /// <param name="clientId">The ID of the client that sent the client info.</param>
    /// <param name="clientInfo">The client info instance.</param>
    private void OnClientInfoReceived(ushort clientId, ClientInfo clientInfo) {
        if (!_clientsById.TryGetValue(clientId, out var client)) {
            Logger.Error($"ClientInfo received from client without known ID: {clientId}");
            return;
        }
        
        client.ConnectionManager.ProcessClientInfo(clientInfo);
    }

    /// <summary>
    /// Stops the server and cleans up everything.
    /// </summary>
    public void Stop() {
        Logger.Info("Stopping NetServer");
        
        // Clean up existing clients
        foreach (var client in _clientsById.Values) {
            client.Disconnect();
        }

        if (_steam != null) {
            _steam.ClientConnectedEvent -= OnSteamClient;
            _steam.PeerLeft -= OnSteamDeparture;
            _steam.Stop();
            _steam = null;
        }
        _clientsByEndPoint.Clear();
        _clientsById.Clear();
        _throttledClients.Clear();
        
        if (!SteamOnly) {
            _dtlsServer.Stop();
            _dtlsServer.DataReceivedEvent -= OnDataReceived;
        }

        IsStarted = false;

        // Request cancellation for the tasks that are still running
        var lifetime = Interlocked.Exchange(ref _taskTokenSource, null);
        if (lifetime != null) {
            lock (lifetime) lifetime.Cancel();
        }

        // Invoke the shutdown event to notify all registered parties of the shutdown
        ShutdownEvent?.Invoke();
    }

    /// <summary>
    /// Callback method for when a client disconnects from the server.
    /// </summary>
    /// <param name="id">The ID of the client.</param>
    public void OnClientDisconnect(ushort id) {
        if (!_clientsById.TryGetValue(id, out var client)) {
            Logger.Warn($"Handling disconnect from ID {id}, but there's no matching client");
            return;
        }

        client.Disconnect();
        ReleasePeer(client);
        _clientsById.TryRemove(id, out _);

        Logger.Info($"Client {id} disconnected");
    }

    /// <summary>
    /// Get the update manager for the client with the given ID.
    /// </summary>
    /// <param name="id">The ID of the client.</param>
    /// <returns>The update manager for the client, or null if there does not exist a client with the
    /// given ID.</returns>
    public ServerUpdateManager GetUpdateManagerForClient(ushort id) {
        if (!_clientsById.TryGetValue(id, out var netServerClient)) {
            return null;
        }

        return netServerClient.UpdateManager;
    }

    /// <summary>
    /// Execute a given action for the update manager of all connected clients.
    /// </summary>
    /// <param name="dataAction">The action to execute with each update manager.</param>
    public void SetDataForAllClients(Action<ServerUpdateManager> dataAction) {
        foreach (var netServerClient in _clientsById.Values) {
            dataAction(netServerClient.UpdateManager);
        }
    }

    /// <inheritdoc />
    public IServerAddonNetworkSender<TPacketId> GetNetworkSender<TPacketId>(
        ServerAddon addon
    ) where TPacketId : Enum {
        if (addon == null) {
            throw new ArgumentException("Parameter 'addon' cannot be null");
        }

        // Check whether this addon has actually requested network access through their property
        // We check this otherwise an ID has not been assigned and it can't send network data
        if (!addon.NeedsNetwork) {
            throw new InvalidOperationException("Addon has not requested network access through property");
        }

        // Check whether there already is a network sender for the given addon
        if (addon.NetworkSender != null) {
            if (!(addon.NetworkSender is IServerAddonNetworkSender<TPacketId> addonNetworkSender)) {
                throw new InvalidOperationException(
                    "Cannot request network senders with differing generic parameters");
            }

            return addonNetworkSender;
        }

        // Otherwise create one, store it and return it
        var newAddonNetworkSender = new ServerAddonNetworkSender<TPacketId>(this, addon);
        addon.NetworkSender = newAddonNetworkSender;

        return newAddonNetworkSender;
    }

    /// <inheritdoc />
    public IServerAddonNetworkReceiver<TPacketId> GetNetworkReceiver<TPacketId>(
        ServerAddon addon,
        Func<TPacketId, IPacketData> packetInstantiator
    ) where TPacketId : Enum {
        if (addon == null) {
            throw new ArgumentException("Parameter 'addon' cannot be null");
        }

        if (packetInstantiator == null) {
            throw new ArgumentException("Parameter 'packetInstantiator' cannot be null");
        }

        // Check whether this addon has actually requested network access through their property
        // We check this otherwise an ID has not been assigned and it can't send network data
        if (!addon.NeedsNetwork) {
            throw new InvalidOperationException("Addon has not requested network access through property");
        }

        if (!addon.Id.HasValue) {
            throw new InvalidOperationException("Addon has no ID assigned");
        }

        ServerAddonNetworkReceiver<TPacketId> networkReceiver = null;

        // Check whether an existing network receiver exists
        if (addon.NetworkReceiver == null) {
            networkReceiver = new ServerAddonNetworkReceiver<TPacketId>(addon, _packetManager);
            addon.NetworkReceiver = networkReceiver;
        } else if (!(addon.NetworkReceiver is IServerAddonNetworkReceiver<TPacketId>)) {
            throw new InvalidOperationException(
                "Cannot request network receivers with differing generic parameters");
        }

        // After we know that this call did not use a different generic, we can update packet info
        ServerUpdatePacket.AddonPacketInfoDict[addon.Id.Value] = new AddonPacketInfo(
            // Transform the packet instantiator function from a TPacketId as parameter to byte
            networkReceiver?.TransformPacketInstantiator(packetInstantiator),
            (byte) Enum.GetValues(typeof(TPacketId)).Length
        );

        return addon.NetworkReceiver as IServerAddonNetworkReceiver<TPacketId>;
    }
}

/// <summary>
/// Data class for storing received data from a given IP end-point.
/// </summary>
internal class ReceivedData {
    /// <summary>
    /// The DTLS server client that sent this data.
    /// </summary>
    public DtlsServerClient DtlsServerClient { get; init; }
    internal NetServerClient Steam { get; init; }
    internal long Arrival { get; init; }
    
    /// <summary>
    /// Byte array of the buffer containing received data.
    /// </summary>
    public byte[] Buffer { get; init; }
    
    /// <summary>
    /// The number of bytes in the buffer that were received. The rest of the buffer is empty.
    /// </summary>
    public int NumReceived { get; init; }
}
