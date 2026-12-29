using System;
using System.Timers;
using Hkmp.Concurrency;
using Hkmp.Logging;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using Hkmp.Networking.Packet.Update;
using Org.BouncyCastle.Tls;
using Timer = System.Timers.Timer;

namespace Hkmp.Networking;

/// <summary>
/// Class that manages sending the update packet. Has a simple congestion avoidance system to
/// avoid flooding the channel.
/// </summary>
internal abstract class UdpUpdateManager {
    /// <summary>
    /// The number of ack numbers from previous packets to store in the packet. 
    /// </summary>
    public const int AckSize = 64;

    // Keep the log origin non-generic for the support report's strict header parser.
    protected static void Record(string step, bool steam, int slot, int rx, int tx, string details = "") {
        Logger.Info(FormattableString.Invariant($"[SessionCheck] {DateTime.UtcNow:HHmmssfff} {step} {(steam ? "steam" : "udp")} slot={slot} rxMs={rx} txMs={tx}{details}"));
    }
}

/// <inheritdoc />
internal abstract class UdpUpdateManager<TOutgoing, TPacketId> : UdpUpdateManager
    where TOutgoing : UpdatePacket<TPacketId>, new()
    where TPacketId : Enum {
    /// <summary>
    /// The time in milliseconds to disconnect after not receiving any updates.
    /// </summary>
    private const int ConnectionTimeout = 5000;
    // HKMultiplayerMOD 999e9563 NetConstants.TimeoutSeconds (MIT), after admission only.
    internal const int SessionTimeout = 30000;
    private int _lastReceive;
    private volatile int _lastSend;

    // Elapsed time since a valid update (or timeout reset) and a local send attempt.
    // No peer identifiers or payloads. Slots are temporary server-side numbers.
    internal void TraceSession(string step, int slot = -1, RoomStamp? room = null, int peers = 0, string context = "") {
        var sent = _lastSend;
        Record(step, ReliableSend != null, slot, SilenceMs,
            sent == 0 ? -1 : System.Math.Max(0, unchecked(Environment.TickCount - sent)),
            (room is { } r ? FormattableString.Invariant($" visit={r.Visit} generation={r.Generation} lease={r.Lease} peers={peers}") : "") + context);
    }
    private int _timeout;
    internal int SilenceMs => System.Math.Max(0, unchecked(Environment.TickCount - _lastReceive));

    internal bool IsTimedOut {
        get {
            lock (Lock) {
                return _isUpdating && SilenceMs >= _timeout;
            }
        }
    }

    internal void UseSessionTimeout() {
        lock (Lock) {
            if (!_isUpdating) return;
            _lastReceive = Environment.TickCount;
            _heartBeatTimer.Interval = _timeout = SessionTimeout;
        }
    }

    /// <summary>
    /// The MTU (maximum transfer unit) to use to send packets with. If the length of a packet exceeds this, we break
    /// it up into smaller packets before sending. This ensures that we control the breaking of packets in most
    /// cases and do not rely on smaller network devices for the breaking up as this could impact performance.
    /// This size is lower than the limit for DTLS packets, since there is a slight DTLS overhead for packets.
    /// </summary>
    private const int PacketMtu = Transport.UdpSegments.Mtu;
    internal volatile Transport.UdpSegments Segments;

    /// <summary>
    /// The number of sequence numbers to store in the received queue to construct ack fields with and
    /// to check against resent data.
    /// </summary>
    private const int ReceiveQueueSize = AckSize;

    /// <summary>
    /// The UDP congestion manager instance.
    /// </summary>
    private UdpCongestionManager<TOutgoing, TPacketId> _udpCongestionManager;

    /// <summary>
    /// The last sent sequence number.
    /// </summary>
    private ushort _localSequence;

    /// <summary>
    /// The last received sequence number.
    /// </summary>
    // Local only. A player can go longer than half a ushort cycle between pickups.
    internal long ReceivedThrough { get; private set; }
    private ushort _remoteSequence => unchecked((ushort) ReceivedThrough);

    /// <summary>
    /// Fixed-size queue containing sequence numbers that have been received.
    /// </summary>
    private readonly ConcurrentFixedSizeQueue<ushort> _receivedQueue;

    /// <summary>
    /// Object to lock asynchronous accesses.
    /// </summary>
    protected readonly object Lock = new object();

    /// <summary>
    /// The current instance of the update packet.
    /// </summary>
    protected TOutgoing CurrentUpdatePacket;

    /// <summary>
    /// Timer for keeping track of when to send an update packet.
    /// </summary>
    private readonly Timer _sendTimer;

    /// <summary>
    /// Timer for keeping track of the connection timing out.
    /// </summary>
    private readonly Timer _heartBeatTimer;

    /// <summary>
    /// The last used send rate for the send timer. Used to check whether the interval of the timers needs to be
    /// updated.
    /// </summary>
    private int _lastSendRate;
    private int _lastUrgent;

    /// <summary>
    /// Whether this update manager is actually updating and sending packets.
    /// </summary>
    private bool _isUpdating;
    
    /// <summary>
    /// The Socket instance to use to send packets.
    /// </summary>
    public DtlsTransport DtlsTransport { get; set; }

    // HKMP may split a length-prefixed update across multiple sends. Keep these on
    // one ordered reliable Steam channel, including the first slice and acknowledgements.
    internal Action<byte[], int, int> ReliableSend { get; set; }
    internal Transport.SteamWriter SteamWriter { get; set; }
    internal Transport.SteamTiming Timing { get; set; }

    /// <summary>
    /// The current send rate in milliseconds between sending packets.
    /// </summary>
    public int CurrentSendRate { get; set; } = UdpCongestionManager<TOutgoing, TPacketId>.HighSendRate;

    /// <summary>
    /// Moving average of round trip time (RTT) between sending and receiving a packet.
    /// </summary>
    internal (long Sent, long Timeouts, long Bytes) SupportCounters {
        get {
            var window = _udpCongestionManager;
            return (window.Datagrams, window.AckTimeouts, window.BytesSent);
        }
    }

    internal int TrackedPackets => _udpCongestionManager.TrackedPackets;

    public int AverageRtt => (int) System.Math.Round(_udpCongestionManager.AverageRtt);

    /// <summary>
    /// Event that is called when the client times out.
    /// </summary>
    public event Action TimeoutEvent;

    /// <summary>
    /// Construct the update manager with a UDP socket.
    /// </summary>
    protected UdpUpdateManager() {
        _udpCongestionManager = new UdpCongestionManager<TOutgoing, TPacketId>(this);

        _receivedQueue = new ConcurrentFixedSizeQueue<ushort>(ReceiveQueueSize);

        CurrentUpdatePacket = new TOutgoing();

        // Construct the timers with correct intervals and register the Elapsed events
        _sendTimer = new Timer {
            AutoReset = true,
            Interval = CurrentSendRate
        };
        _sendTimer.Elapsed += OnSendTimerElapsed;

        _heartBeatTimer = new Timer {
            AutoReset = false,
            Interval = ConnectionTimeout
        };
        _heartBeatTimer.Elapsed += OnHeartBeatTimerElapsed;
    }

    /// <summary>
    /// Start the update manager. This will start the send and heartbeat timers, which will respectively trigger
    /// sending update packets and trigger on connection timing out.
    /// </summary>
    public void StartUpdates() {
        lock (Lock) {
            _lastSendRate = CurrentSendRate;
            _lastSend = 0;
            _isUpdating = true;
            _lastReceive = Environment.TickCount;
            _heartBeatTimer.Interval = _timeout = ConnectionTimeout;
            _sendTimer.Start();
            _heartBeatTimer.Start();
        }
    }

    /// <summary>
    /// Send the final update and discard the transport state belonging to this connection.
    /// </summary>
    public void StopUpdates() {
        lock (Lock) {
            if (!_isUpdating) return;

            _sendTimer.Stop();
            _heartBeatTimer.Stop();
            try {
                CreateAndSendUpdatePacket();
            } finally {
                _isUpdating = false;
                DtlsTransport = null;
                ReliableSend = null;
                SteamWriter = null;
                Segments = null;
                Timing = null;
                _localSequence = 0;
                ReceivedThrough = 0;
                _receivedQueue.Clear();
                CurrentUpdatePacket = new TOutgoing();
                _udpCongestionManager = new UdpCongestionManager<TOutgoing, TPacketId>(this);
                CurrentSendRate = _lastSendRate = UdpCongestionManager<TOutgoing, TPacketId>.HighSendRate;
                _sendTimer.Interval = CurrentSendRate;
            }
        }
    }

    /// <summary>
    /// Callback method for when a packet is received.
    /// </summary>
    /// <param name="packet"></param>
    /// <typeparam name="TIncoming"></typeparam>
    /// <typeparam name="TOtherPacketId"></typeparam>
    public void OnReceivePacket<TIncoming, TOtherPacketId>(TIncoming packet)
        where TIncoming : UpdatePacket<TOtherPacketId>
        where TOtherPacketId : Enum {
        lock (Lock) {
            if (!_isUpdating) return;
            _udpCongestionManager.OnReceivePackets<TIncoming, TOtherPacketId>(packet);

            // Get the sequence number from the packet and add it to the receive queue
            var sequence = packet.Sequence;
            _receivedQueue.Enqueue(sequence);

            // Instruct the packet to drop all resent data that was received already
            packet.DropDuplicateResendData(_receivedQueue.GetCopy());

            // Update the latest remote sequence number if applicable
            var advanced = IsSequenceGreaterThan(sequence, _remoteSequence);
            if (advanced) {
                ReceivedThrough += unchecked((ushort) (sequence - _remoteSequence));
            }

            // Reset the heart beat timer, as we have received a packet and the connection is alive
            _lastReceive = Environment.TickCount;
            Timing?.Accepted(advanced);
            _heartBeatTimer.Stop();
            if (_heartBeatTimer.Interval != _timeout) _heartBeatTimer.Interval = _timeout;
            _heartBeatTimer.Start();
        }
    }

    /// <summary>
    /// Create and send the current update packet.
    /// </summary>
    private void CreateAndSendUpdatePacket() {
        if (DtlsTransport == null && ReliableSend == null) {
            return;
        }

        // Keep using the current snapshot during native backpressure. Scene changes,
        // actions and any other payload still serialize in sequence behind the refusal.
        if (SteamWriter != null && !SteamWriter.Drain(_timeout) &&
            (SteamWriter.Failed || CurrentUpdatePacket.OnlyPose)) return;
        var packet = new Packet.Packet();
        TOutgoing updatePacket;

        CurrentUpdatePacket.Sequence = _localSequence;
        CurrentUpdatePacket.Ack = _remoteSequence;

        // Fill the ack field according to which packets have been acknowledged
        var receivedQueue = _receivedQueue.GetCopy();

        for (ushort i = 0; i < AckSize; i++) {
            var pastSequence = (ushort) (_remoteSequence - i - 1);

            // Set the value in the array to whether we have this sequence number in our receive queue
            CurrentUpdatePacket.AckField[i] = receivedQueue.Contains(pastSequence);
        }

        try {
            CurrentUpdatePacket.CreatePacket(packet);
        } catch (Exception e) {
            Logger.Error($"An error occurred while trying to create packet:\n{e}");
            return;
        }

        // Reset the packet by creating a new instance,
        // but keep the original instance for reliability data re-sending
        updatePacket = CurrentUpdatePacket;
        CurrentUpdatePacket = new TOutgoing();

        _udpCongestionManager.OnSendPacket(_localSequence, updatePacket);

        // Increase (and potentially wrap) the current local sequence number
        _localSequence++;

        // Check if the packet exceeds (usual) MTU and break it up if so
        if (packet.Length > PacketMtu) {
            // Get the original packet's bytes as an array
            var byteArray = packet.ToArray();
            if (ReliableSend == null && Segments is { Enabled: true } parts && byteArray.Length <= ushort.MaxValue + 2) {
                foreach (var part in parts.Split(byteArray)) SendPacket(new Packet.Packet(part));
                return;
            }
            
            // Keep track of the index in the original array for copying
            var index = 0;
            // While we have not reached the end of the original array yet with the index
            while (index < byteArray.Length) {
                // Take the minimum of what's left to copy in the original array and the max MTU
                var length = System.Math.Min(byteArray.Length - index, PacketMtu);
                // Create a new array that is this calculated length
                var newBytes = new byte[length];
                // Copy over the length of bytes starting from index into the new array
                Array.Copy(byteArray, index, newBytes, 0, length);

                SendPacket(new Packet.Packet(newBytes));

                index += length;
            }

            return;
        }
        
        SendPacket(packet);
    }

    /// <summary>
    /// Callback method for when the send timer elapses. Will create and send a new update packet and update the
    /// timer interval in case the send rate changes.
    /// </summary>
    private void OnSendTimerElapsed(object sender, ElapsedEventArgs elapsedEventArgs) {
        lock (Lock) {
            if (!_isUpdating) return;
            CreateAndSendUpdatePacket();

            if (_lastSendRate != CurrentSendRate) {
                _sendTimer.Interval = CurrentSendRate;
                _lastSendRate = CurrentSendRate;
            }
        }
    }

    /// <summary>
    /// Callback method for when the heart beat timer elapses. Will invoke the timeout event.
    /// </summary>
    private void OnHeartBeatTimerElapsed(object sender, ElapsedEventArgs elapsedEventArgs) {
        // The timer has surpassed the connection timeout value, so we call the timeout event
        lock (Lock) {
            if (!_isUpdating) return;
            var remaining = _timeout - SilenceMs;
            if (remaining > 0) {
                _heartBeatTimer.Interval = remaining;
                _heartBeatTimer.Start();
                return;
            }
        }
        TimeoutEvent?.Invoke();
    }

    /// <summary>
    /// Check whether the first given sequence number is greater than the second given sequence number.
    /// Accounts for sequence number wrap-around, by inverse comparison if differences are larger than half
    /// of the sequence number space.
    /// </summary>
    /// <param name="sequence1">The first sequence number to compare.</param>
    /// <param name="sequence2">The second sequence number to compare.</param>
    /// <returns>True if the first sequence number is greater than the second sequence number.</returns>
    private bool IsSequenceGreaterThan(ushort sequence1, ushort sequence2) {
        return sequence1 > sequence2 && sequence1 - sequence2 <= 32768
               || sequence1 < sequence2 && sequence2 - sequence1 > 32768;
    }

    /// <summary>
    /// Resend the given packet that was (supposedly) lost by adding data that needs to be reliable to the
    /// current update packet.
    /// </summary>
    /// <param name="lostPacket">The packet instance that was lost.</param>
    public abstract void ResendReliableData(TOutgoing lostPacket);

    /// <summary>
    /// Send the given packet over the corresponding medium.
    /// </summary>
    /// <param name="packet">The raw packet instance.</param>
    private void SendPacket(Packet.Packet packet) {
        var buffer = packet.ToArray();
        
        if (ReliableSend is { } send) send(buffer, 0, buffer.Length);
        else if (DtlsTransport is { } transport) {
            transport.Send(buffer, 0, buffer.Length);
            _udpCongestionManager.Datagrams++;
            _udpCongestionManager.BytesSent += buffer.Length;
        } else return;
        _lastSend = Environment.TickCount;
    }

    /// <summary>
    /// Either get or create an AddonPacketData instance for the given addon.
    /// </summary>
    /// <param name="addonId">The ID of the addon.</param>
    /// <param name="packetIdSize">The size of the packet ID size.</param>
    /// <returns>The instance of AddonPacketData already in the packet or a new one if no such instance
    /// exists</returns>
    private AddonPacketData GetOrCreateAddonPacketData(byte addonId, byte packetIdSize) {
        lock (Lock) {
            if (!CurrentUpdatePacket.TryGetSendingAddonPacketData(
                    addonId,
                    out var addonPacketData
                )) {
                addonPacketData = new AddonPacketData(packetIdSize);
                CurrentUpdatePacket.SetSendingAddonPacketData(addonId, addonPacketData);
            }

            return addonPacketData;
        }
    }

    /// <summary>
    /// Set (non-collection) addon data to be networked for the addon with the given ID.
    /// </summary>
    /// <param name="addonId">The ID of the addon.</param>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <param name="packetIdSize">The size of the packet ID space.</param>
    /// <param name="packetData">The packet data to send.</param>
    public void SetAddonData(
        byte addonId,
        byte packetId,
        byte packetIdSize,
        IPacketData packetData
    ) {
        lock (Lock) {
            if (packetData is Observation { Spare: true } part) {
                if (packetId == (byte) ObservationId.Quick ||
                    CurrentSendRate == UdpCongestionManager<TOutgoing, TPacketId>.HighSendRate) {
                    CurrentUpdatePacket.Skins = _udpCongestionManager.Skins;
                    CurrentUpdatePacket.Offer(addonId, packetId, packetIdSize, part);
                }
                return;
            }
            var addonPacketData = GetOrCreateAddonPacketData(addonId, packetIdSize);

            addonPacketData.PacketData[packetId] = packetData;
        }
    }

    /// <summary>
    /// Set addon data as a collection to be networked for the addon with the given ID.
    /// </summary>
    /// <param name="addonId">The ID of the addon.</param>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <param name="packetIdSize">The size of the packet ID space.</param>
    /// <param name="packetData">The packet data to send.</param>
    /// <typeparam name="TPacketData">The type of the packet data in the collection.</typeparam>
    /// <exception cref="InvalidOperationException">Thrown if the packet data could not be added.</exception>
    public void SetAddonDataAsCollection<TPacketData>(
        byte addonId,
        byte packetId,
        byte packetIdSize,
        TPacketData packetData
    ) where TPacketData : IPacketData, new() {
        lock (Lock) {
            if (packetData is Observation { Spare: true } signal && packetId == (byte) ObservationId.Quick) {
                CurrentUpdatePacket.OfferSignal(addonId, packetIdSize, signal);
                return;
            }
            // Obtain the AddonPacketData object from the packet
            var addonPacketData = GetOrCreateAddonPacketData(addonId, packetIdSize);

            // Check whether there is already data associated with the given packet ID
            // If not, we create a new instance of PacketDataCollection and add it for that ID
            if (!addonPacketData.PacketData.TryGetValue(packetId, out var existingPacketData)) {
                existingPacketData = new PacketDataCollection<TPacketData>();
                addonPacketData.PacketData[packetId] = existingPacketData;
            }

            // Make sure that the existing packet data is a data collection and throw an exception if not
            if (!(existingPacketData is RawPacketDataCollection existingDataCollection)) {
                throw new InvalidOperationException("Could not add addon data with existing non-collection data");
            }

            // Based on whether the given packet data is a collection or not, we correctly add it to the
            // new or existing collection
            if (packetData is RawPacketDataCollection packetDataAsCollection) {
                existingDataCollection.DataInstances.AddRange(packetDataAsCollection.DataInstances);
            } else {
                // A fan-out slash can update the whole scoreboard thirty times
                // before one network flush. Keep the latest complete snapshot,
                // without coalescing contacts, confirmations or final results.
                if (packetData is Observation { ReplaceInFrame: true })
                    existingDataCollection.DataInstances.RemoveAll(d => d is Observation { ReplaceInFrame: true });
                existingDataCollection.DataInstances.Add(packetData);
                // Bring the existing send forward for a contact burst. Never send
                // synchronously from Unity or under the server's room lock. Keep
                // the normal queue, ACKs, split handling and congestion backoff.
                if (packetData is Observation { Urgent: true } && _sendTimer.Enabled &&
                    CurrentSendRate == UdpCongestionManager<TOutgoing, TPacketId>.HighSendRate &&
                    _lastSendRate == CurrentSendRate &&
                    (uint) unchecked(Environment.TickCount - _lastUrgent) >= UdpCongestionManager<TOutgoing, TPacketId>.HighSendRate) {
                    _lastUrgent = Environment.TickCount;
                    _sendTimer.Interval = _lastSendRate = 1;
                }
            }
        }
    }
}
