using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Hkmp.Api.Client;
using Hkmp.Api.Client.Networking;
using Hkmp.Logging;
using Hkmp.Networking.Chunk;
using Hkmp.Networking.Packet.Data;
using Hkmp.Networking.Packet.Update;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Transport;
using Hkmp.Util;
using Org.BouncyCastle.Tls;

namespace Hkmp.Networking.Client;

/// <summary>
/// The networking client that manages the UDP client for sending and receiving data. This only
/// manages client side networking, e.g. sending to and receiving from the server.
/// </summary>
internal class NetClient : INetClient {
    /// <summary>
    /// The packet manager instance.
    /// </summary>
    private readonly PacketManager _packetManager;

    /// <summary>
    /// The client update manager for this net client.
    /// </summary>
    public ClientUpdateManager UpdateManager { get; }

    /// <summary>
    /// Event that is called when the client connects to a server.
    /// </summary>
    public event Action<ServerInfo> ConnectEvent;

    /// <summary>
    /// Event that is called when the client fails to connect to a server.
    /// </summary>
    public event Action<ConnectionFailedResult> ConnectFailedEvent;

    /// <summary>
    /// Event that is called when the client disconnects from a server.
    /// </summary>
    public event Action DisconnectEvent;

    /// <summary>
    /// Event that is called when the client times out from a connection.
    /// </summary>
    public event Action TimeoutEvent;

    /// <summary>
    /// The connection status of the client.
    /// </summary>
    public ClientConnectionStatus ConnectionStatus { get; private set; } = ClientConnectionStatus.NotConnected;

    /// <inheritdoc />
    internal bool ShadeRecovery { get; private set; }

    public bool IsConnected => ConnectionStatus == ClientConnectionStatus.Connected;

    /// <summary>
    /// The DTLS client instance for handling DTLS connections.
    /// </summary>
    private DtlsClient _dtlsClient;
    private readonly object _receiveLock = new();
    private Action<byte[], int> _receive;
    // A fragment may reach the transport without forming a valid heartbeat.
    private volatile int _lastInbound;
    internal int InboundAge {
        get {
            var tick = _lastInbound;
            return tick == 0 ? -1 : System.Math.Max(0, unchecked(Environment.TickCount - tick));
        }
    }
    private IReliableTransport _steam;

    // Local dispatch generation, not an account or campaign identifier.
    // Disconnect retires it before the native return-to-title transition.
    internal void TraceLifecycle(string step) {
        var generation = _packetManager.ClientGeneration;
        if (generation != 0)
            Logger.Info(FormattableString.Invariant($"[CampaignCheck] {DateTime.UtcNow:HHmmssfff} session={step} conn={generation}"));
    }

    /// <summary>
    /// Chunk sender instance for sending large amounts of data.
    /// </summary>
    private readonly ClientChunkSender _chunkSender;
    /// <summary>
    /// Chunk receiver instance for receiving large amounts of data.
    /// </summary>
    private readonly ClientChunkReceiver _chunkReceiver;

    /// <summary>
    /// The client connection manager responsible for handling sending and receiving connection data.
    /// </summary>
    private readonly ClientConnectionManager _connectionManager;

    /// <summary>
    /// Byte array containing received data that was not included in a packet object yet.
    /// </summary>
    private byte[] _leftoverData;

    /// <summary>
    /// Construct the net client with the given packet manager.
    /// </summary>
    /// <param name="packetManager">The packet manager instance.</param>
    public NetClient(PacketManager packetManager) {
        _packetManager = packetManager;



        UpdateManager = new ClientUpdateManager();

        _chunkSender = new ClientChunkSender(UpdateManager);
        _chunkReceiver = new ClientChunkReceiver(UpdateManager);
        _connectionManager = new ClientConnectionManager(_packetManager, _chunkSender, _chunkReceiver);


        _connectionManager.ServerInfoReceivedEvent += OnServerInfoReceived;
    }
    
    /// <summary>
    /// Starts establishing a connection with the given host on the given port.
    /// </summary>
    /// <param name="address">The address of the host to connect to.</param>
    /// <param name="port">The port of the host to connect to.</param>
    /// <param name="username">The username of the client.</param>
    /// <param name="authKey">The auth key of the client.</param>
    /// <param name="addonData">A list of addon data that the client has.</param>
    /// <param name="automatic">True only for a timed-out direct guest retry.</param>
    /// <param name="gameCode">Transient credential for this direct session.</param>
    /// <param name="steam">Authenticated lobby transport, including host loopback.</param>
    public void Connect(
        string address,
        int port,
        string username,
        string authKey,
        List<AddonData> addonData,
        string gameCode,
        IReliableTransport steam = null,
        bool automatic = false
    ) {
        Logger.Debug("Starting client connection");
        ConnectionStatus = ClientConnectionStatus.Connecting;
        var generation = _packetManager.BeginClientSession();
        TraceLifecycle(automatic ? "retry-udp" : steam == null ? "manual-udp" : "manual-steam");
        _lastInbound = 0;
        // A DTLS receive can already be in flight when unsubscribed. Finish
        // decoding it before resetting the shared chunk and sequence state.
        _receive = (bytes, length) => {
            lock (_receiveLock) {
                if (generation == _packetManager.ClientGeneration) OnReceiveData(bytes, length);
            }
        };
        if (steam != null) {
            _steam = steam;
            _steam.DataReceivedEvent += _receive;
            _steam.Connect(address, port);
            UpdateManager.ReliableSend = _steam.SendReliable;
            UpdateManager.SteamWriter = (_steam as SteamEncryptedTransport)?.Writer;
            UpdateManager.Timing = (_steam as SteamEncryptedTransport)?.Timing;
            BeginLogin();
            return;
        }


        var transport = new DtlsClient();
        void Failed(ConnectionFailedResult result) => HandleConnectFailed(result, generation);
        // Start a new thread for establishing the connection, otherwise Unity will hang
        new Thread(() => {
            try {
                transport.Connect(address, port);
            } catch (TlsTimeoutException) {
                Logger.Info("DTLS connection timed out");

                Failed(new ConnectionFailedResult {
                    Reason = ConnectionFailedReason.TimedOut
                });
                return;
            } catch (SocketException e) {
                Logger.Error($"Failed to connect due to SocketException:\n{e}");

                Failed(new ConnectionFailedResult {
                    Reason = ConnectionFailedReason.SocketException
                });
                return;
            } catch (IOException e) {
                Logger.Error($"Failed to connect due to IOException:\n{e}");

                Failed(new ConnectionFailedResult {
                    Reason = ConnectionFailedReason.IOException
                });
                return;
            }

            // A cancelled DTLS handshake owns only its own socket.
            ThreadUtil.RunActionOnMainThread(() => {
                if (_packetManager.ClientGeneration != generation) {
                    transport.Disconnect();
                    return;
                }
                _dtlsClient = transport;
                transport.DataReceivedEvent += _receive;
                UpdateManager.DtlsTransport = transport.DtlsTransport;
                // A large login response may itself be segmented. Wait for the
                // explicit echo before sending any indexed updates in return.
                UpdateManager.Segments = new UdpSegments();
                BeginLogin();
            });
        }).Start();

        void BeginLogin() {
            UpdateManager.TimeoutEvent += OnConnectTimedOut;

            UpdateManager.StartUpdates();

            Logger.Debug("Starting connection with connection manager");
            _chunkSender.Start();
            ShadeRecovery = false;
            _connectionManager.StartConnection(username, authKey, addonData, gameCode, automatic);
        }
    }

    /// <summary>
    /// Disconnect from the current server.
    /// </summary>
    public void Disconnect() {
        lock (_receiveLock) _packetManager.ClientGeneration++;
        UpdateManager.StopUpdates();
        UpdateManager.TimeoutEvent -= OnConnectTimedOut;
        UpdateManager.TimeoutEvent -= OnUpdateTimedOut;
        
        _chunkSender.Stop();
        _chunkReceiver.Reset();
        
        if (_steam != null) {
            _steam.DataReceivedEvent -= _receive;
            SteamSession.Trace("disconnect");
            _steam.Disconnect();
            _steam = null;
        } else if (_dtlsClient != null) {
            _dtlsClient.DataReceivedEvent -= _receive;
            _dtlsClient.Disconnect();
            _dtlsClient = null;
        }
        _receive = null;
        _leftoverData = null;

        ConnectionStatus = ClientConnectionStatus.NotConnected;

        // Clear all client addon packet handlers, because their IDs become invalid
        _packetManager.ClearClientAddonUpdatePacketHandlers();

        // Invoke callback if it exists
        DisconnectEvent?.Invoke();
    }

    /// <summary>
    /// Callback method for when the DTLS client receives data. This will update the update manager that we have
    /// received data, handle packet creation from raw data, handle login responses, and forward received packets to
    /// the packet manager.
    /// </summary>
    /// <param name="buffer">Byte array containing the received bytes.</param>
    /// <param name="length">The number of bytes in the <paramref name="buffer"/>.</param>
    private void OnReceiveData(byte[] buffer, int length) {
        if (ConnectionStatus == ClientConnectionStatus.NotConnected) {
            Logger.Error("Client is not connected to a server, but received data, ignoring");
            return;
        }
        
        _lastInbound = Environment.TickCount;
        var packets = PacketManager.HandleReceivedData(buffer, length, ref _leftoverData, UpdateManager.Segments);
        if (packets.Count == 0) UpdateManager.Timing?.NoFrame(_leftoverData != null);
        
        foreach (var packet in packets) {
            // Create a ClientUpdatePacket from the raw packet instance,
            // and read the values into it
            var clientUpdatePacket = new ClientUpdatePacket();
            if (!clientUpdatePacket.ReadPacket(packet)) {
                UpdateManager.Timing?.BadPacket();
                // If ReadPacket returns false, we received a malformed packet, which we simply ignore for now
                continue;
            }

            UpdateManager.OnReceivePacket<ClientUpdatePacket, ClientUpdatePacketId>(clientUpdatePacket);
            // Count accepted updates, not 1200-byte pieces of one update.
            UpdateManager.Timing?.Delivery.Delivered();
            clientUpdatePacket.StampRoster(UpdateManager.ReceivedThrough);

            // First check for slice or slice ack data and handle it separately by passing it onto either the chunk 
            // sender or chunk receiver
            var packetData = clientUpdatePacket.GetPacketData();
            if (packetData.ContainsKey(ClientUpdatePacketId.Slice)) UpdateManager.Timing?.MergePosition(null);
            if (packetData.TryGetValue(ClientUpdatePacketId.Slice, out var sliceData)) {
                packetData.Remove(ClientUpdatePacketId.Slice);
                if (!IsConnected) ShadeRecovery |= clientUpdatePacket.ShadeCapability;
                _chunkReceiver.ProcessReceivedData((SliceData) sliceData);
            }

            if (packetData.TryGetValue(ClientUpdatePacketId.SliceAck, out var sliceAckData)) {
                packetData.Remove(ClientUpdatePacketId.SliceAck);
                _chunkSender.ProcessReceivedData((SliceAckData) sliceAckData);
            }

            // Then, if we are already connected to a server, we let the packet manager handle the rest of the packet
            // data
            if (ConnectionStatus == ClientConnectionStatus.Connected) {
                _packetManager.HandleClientUpdatePacket(clientUpdatePacket, UpdateManager.Timing);
            }
        }
    }
    
    private void OnServerInfoReceived(ServerInfo serverInfo) {
        if (ConnectionStatus != ClientConnectionStatus.Connecting) return;
        if (serverInfo.ConnectionResult == ServerConnectionResult.Accepted && serverInfo.FullSynchronisation &&
            AdmissionProfile.CheckReply(serverInfo) is string mismatch) {
            HandleConnectFailed(new ConnectionFailedMessageResult {
                Reason = ConnectionFailedReason.Other,
                Message = mismatch
            });
            return;
        }
        if (serverInfo.ConnectionResult == ServerConnectionResult.Accepted) {
            Logger.Debug("Connection to server accepted");
            
            // De-register the "connect failed" and register the actual timeout handler if we time out
            UpdateManager.TimeoutEvent -= OnConnectTimedOut;
            UpdateManager.TimeoutEvent += OnUpdateTimedOut;
            if (UpdateManager.Segments is { } parts) {
                if (serverInfo.FullSynchronisation && serverInfo.CurrentSave.SaveData.Remove(UdpSegments.Offer, out var echo) &&
                    echo is [1]) parts.Enabled = true;
                else UpdateManager.Segments = null;
            }
            if (serverInfo.FullSynchronisation) UpdateManager.UseSessionTimeout();

            // PacketManager already dispatched this reply on the main thread.
            // Install gameplay handlers now, before the next frame can receive
            // and acknowledge an update for the new session.
            ConnectionStatus = ClientConnectionStatus.Connected;
            if (_steam != null) SteamSession.Trace("admitted");
            ConnectEvent?.Invoke(serverInfo);
            return;
        }

        ConnectionFailedResult result;

        if (serverInfo.ConnectionResult == ServerConnectionResult.InvalidAddons) {
            Logger.Debug("Connection to server failed due to invalid addons");
            
            result = new ConnectionInvalidAddonsResult {
                Reason = ConnectionFailedReason.InvalidAddons,
                AddonData = serverInfo.AddonData
            };
        } else if (serverInfo.ConnectionResult == ServerConnectionResult.RejectedOther) {
            Logger.Debug($"Connection to server failed, message: {serverInfo.ConnectionRejectedMessage}");

            result = new ConnectionFailedMessageResult {
                Reason = ConnectionFailedReason.Other,
                Message = serverInfo.ConnectionRejectedMessage
            };
        } else {
            throw new NotImplementedException("Unknown connection result in server info");
        }
        
        HandleConnectFailed(result);
    }

    /// <summary>
    /// Callback method for when the client connection fails.
    /// </summary>
    private void OnConnectTimedOut() => HandleConnectFailed(new ConnectionFailedResult {
        Admission = true,
        Reason = ConnectionFailedReason.TimedOut
    }, heartbeat: true);

    /// <summary>
    /// Callback method for when the client times out while connected.
    /// </summary>
    private void OnUpdateTimedOut() {
        UpdateManager.TraceSession("timeout-pending");
        var generation = _packetManager.ClientGeneration;
        ThreadUtil.RunActionOnMainThread(() => {
            // A valid update can arrive while this callback waits for the Unity main thread.
            if (generation != _packetManager.ClientGeneration || !IsConnected) return;
            if (!UpdateManager.IsTimedOut) {
                UpdateManager.TraceSession("timeout-cleared");
                return;
            }
            UpdateManager.TraceSession("timed-out");
            TimeoutEvent?.Invoke();
        });
    }

    /// <summary>
    /// Handles a failed connection with the given result.
    /// </summary>
    private void HandleConnectFailed(ConnectionFailedResult result, int? attempt = null, bool heartbeat = false) {
        var generation = attempt ?? _packetManager.ClientGeneration;
        ThreadUtil.RunActionOnMainThread(() => {
            if (generation != _packetManager.ClientGeneration || ConnectionStatus != ClientConnectionStatus.Connecting) return;
            if (heartbeat && !UpdateManager.IsTimedOut) return;
            TraceLifecycle(result.Reason switch {
                ConnectionFailedReason.TimedOut => "login-timeout",
                ConnectionFailedReason.IOException or ConnectionFailedReason.SocketException => "login-io",
                ConnectionFailedReason.InvalidAddons => "login-addons",
                _ => "login-denied"
            });
            Disconnect();
            ConnectFailedEvent?.Invoke(result);
        });
    }

    /// <inheritdoc />
    public IClientAddonNetworkSender<TPacketId> GetNetworkSender<TPacketId>(
        ClientAddon addon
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
            if (!(addon.NetworkSender is IClientAddonNetworkSender<TPacketId> addonNetworkSender)) {
                throw new InvalidOperationException(
                    "Cannot request network senders with differing generic parameters");
            }

            return addonNetworkSender;
        }

        // Otherwise create one, store it and return it
        var newAddonNetworkSender = new ClientAddonNetworkSender<TPacketId>(this, addon);
        addon.NetworkSender = newAddonNetworkSender;

        return newAddonNetworkSender;
    }

    /// <inheritdoc />
    public IClientAddonNetworkReceiver<TPacketId> GetNetworkReceiver<TPacketId>(
        ClientAddon addon,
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

        ClientAddonNetworkReceiver<TPacketId> networkReceiver = null;

        // Check whether an existing network receiver exists
        if (addon.NetworkReceiver == null) {
            networkReceiver = new ClientAddonNetworkReceiver<TPacketId>(addon, _packetManager);
            addon.NetworkReceiver = networkReceiver;
        } else if (!(addon.NetworkReceiver is IClientAddonNetworkReceiver<TPacketId>)) {
            throw new InvalidOperationException(
                "Cannot request network receivers with differing generic parameters");
        }

        networkReceiver?.AssignAddonPacketInfo(packetInstantiator);

        return addon.NetworkReceiver as IClientAddonNetworkReceiver<TPacketId>;
    }
}
