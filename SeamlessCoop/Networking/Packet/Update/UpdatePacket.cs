using System;
using System.Collections.Generic;
using Hkmp.Logging;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Networking.Packet.Update;

/// <summary>
/// Abstract base class for the update packet.
/// </summary>
/// <typeparam name="TPacketId"></typeparam>
internal abstract class UpdatePacket<TPacketId> : BasePacket<TPacketId> where TPacketId : Enum {
    /// <summary>
    /// The sequence number of this packet.
    /// </summary>
    public ushort Sequence { get; set; }

    private AddonPacketData _extra;
    private byte _extraId;
    internal SkinBandwidth Skins { private get; set; }

    // Replaceable, pull-based skin traffic. Never put a chunk in front of
    // game data, alongside a resend/another addon, or into a split packet.
    internal void Offer(byte addon, byte id, byte size, Observation part) {
        _extraId = addon;
        _extra ??= new AddonPacketData(size);
        _extra.PacketData[id] = part;
    }

    // Server fan-out, at most one current signal per remote Knight per flush.
    internal void OfferSignal(byte addon, byte size, Observation signal) {
        _extraId = addon;
        _extra ??= new AddonPacketData(size);
        const byte id = (byte) ObservationId.Quick;
        if (!_extra.PacketData.TryGetValue(id, out var old))
            _extra.PacketData[id] = old = new PacketDataCollection<Observation>();
        var items = ((RawPacketDataCollection) old).DataInstances;
        for (var i = 0; i < items.Count; ++i) {
            if (((Observation) items[i]).Peer != signal.Peer) continue;
            items[i] = signal;
            return;
        }
        if (items.Count < 5) items.Add(signal);
    }

    protected override void UseSpareSpace(int written) {
        if (_extra == null || ResendPacketData.Count != 0 || ResendAddonPacketData.Count != 0) return;
        // A request and a reply travel in opposite transfers. Reserve space
        // for a fitting, budgeted reply first. An oversized or rate-limited
        // reply must not suppress a small request that would fit on its own.
        const int header = sizeof(ushort) + 2 * sizeof(uint) + sizeof(ushort); // Peer, Token, Sequence, Length
        var remaining = 1200 - written - 64;
        const byte quick = (byte) ObservationId.Quick;
        if (_extra.PacketData.TryGetValue(quick, out var signal)) {
            remaining -= ViewBytes(signal);
            // Same negotiated addon only. A camera or duel sample may share
            // a tick with a tiny signal. Do not displace it or cross the MTU.
            if (AddonPacketData.Count == 1 && AddonPacketData.TryGetValue(_extraId, out var view)) {
                foreach (var data in view.PacketData.Values) {
                    remaining -= ViewBytes(data);
                    if (remaining < 0) return;
                }
                if (remaining >= 0) view.PacketData[quick] = signal;
                return;
            }
            if (remaining < 0) {
                _extra.PacketData.Remove(quick);
                remaining += ViewBytes(signal);
            }
        }
        if (AddonPacketData.Count != 0) return;
        if (_extra.PacketData.TryGetValue((byte) ObservationId.Piece, out var piece)) {
            var cost = header + ((Observation) piece).Data.Length;
            if (cost > remaining || Skins?.TrySend(Sequence) == false)
                _extra.PacketData.Remove((byte) ObservationId.Piece);
            else
                remaining -= cost;
        }
        if (_extra.PacketData.TryGetValue((byte) ObservationId.Ask, out var ask) &&
            header + ((Observation) ask).Data.Length > remaining)
            _extra.PacketData.Remove((byte) ObservationId.Ask);
        if (_extra.PacketData.Count != 0) AddonPacketData[_extraId] = _extra;
    }

    // Observation.WriteData plus the count prefix on collection rows.
    private static int ViewBytes(IPacketData data) {
        const int header = 12;
        if (data is Observation one) return header + one.Data.Length;
        if (data is not PacketDataCollection<Observation> batch) return 1201;
        var bytes = sizeof(ushort);
        foreach (Observation item in batch.DataInstances) bytes += header + item.Data.Length;
        return bytes;
    }

    internal bool OnlyPose {
        get {
            if (ShadeCapability || _extra != null || AddonPacketData.Count != 0 ||
                ResendPacketData.Count != 0 || ResendAddonPacketData.Count != 0) return false;
            foreach (var data in NormalPacketData.Values) {
                if (data is PlayerUpdate player) {
                    if (!Pose(player)) return false;
                } else if (data is PacketDataCollection<PlayerUpdate> players) {
                    foreach (var item in players.DataInstances)
                        if (item is not PlayerUpdate update || !Pose(update)) return false;
                } else if (data is PacketDataCollection<EntityUpdate> entities) {
                    // Both update managers already replace a position only within
                    // the same visit, lease, incarnation and entity. Never defer
                    // animations, state changes, or any accepted Steam fragment.
                    foreach (var item in entities.DataInstances)
                        if (item is not EntityUpdate motion || !motion.OnlyPosition) return false;
                } else return false;
            }
            return true;
        }
    }

    private static bool Pose(PlayerUpdate update) {
        foreach (var type in update.UpdateTypes)
            if (type is not (PlayerUpdateType.Position or PlayerUpdateType.Scale)) return false;
        return true;
    }

    internal bool HasPayload => NormalPacketData.Count != 0 || AddonPacketData.Count != 0;

    // Optional trailing offer/echo on login slices. Legacy v25 reads exactly its known
    // update sections and skips the rest of this length-delimited datagram.
    private const uint ShadeMarker = 0x01393254; // T29, format 1
    internal bool ShadeCapability { get; set; }

    /// <summary>
    /// The acknowledgement number of this packet.
    /// </summary>
    public ushort Ack { get; set; }

    /// <summary>
    /// An array containing booleans that indicate whether sequence number (Ack - x) is also acknowledged
    /// for the x-th value in the array.
    /// </summary>
    public bool[] AckField { get; private set; }
    
    /// <summary>
    /// Resend packet data indexed by sequence number it originates from.
    /// </summary>
    protected readonly Dictionary<ushort, Dictionary<TPacketId, IPacketData>> ResendPacketData;
    
    /// <summary>
    /// Resend addon packet data indexed by sequence number it originates from.
    /// </summary>
    protected readonly Dictionary<ushort, Dictionary<byte, AddonPacketData>> ResendAddonPacketData;
    
    protected UpdatePacket() {
        AckField = new bool[UdpUpdateManager.AckSize];
        
        ResendPacketData = new Dictionary<ushort, Dictionary<TPacketId, IPacketData>>();
        ResendAddonPacketData = new Dictionary<ushort, Dictionary<byte, AddonPacketData>>();
    }
    
    /// <summary>
    /// Write header info into the given packet (sequence number, acknowledgement number and ack field).
    /// </summary>
    /// <param name="packet">The packet to write the header info into.</param>
    private void WriteHeaders(Packet packet) {
        packet.Write(Sequence);
        packet.Write(Ack);

        ulong ackFieldInt = 0;
        ulong currentFieldValue = 1;
        for (var i = 0; i < UdpUpdateManager.AckSize; i++) {
            if (AckField[i]) {
                ackFieldInt |= currentFieldValue;
            }

            currentFieldValue *= 2;
        }

        packet.Write(ackFieldInt);
    }

    /// <summary>
    /// Read header info from the given packet (sequence number, acknowledgement number and ack field).
    /// </summary>
    /// <param name="packet">The packet to read header info from.</param>
    private void ReadHeaders(Packet packet) {
        Sequence = packet.ReadUShort();
        Ack = packet.ReadUShort();

        // Initialize the AckField array
        AckField = new bool[UdpUpdateManager.AckSize];

        var ackFieldInt = packet.ReadULong();
        ulong currentFieldValue = 1;
        for (var i = 0; i < UdpUpdateManager.AckSize; i++) {
            AckField[i] = (ackFieldInt & currentFieldValue) != 0;

            currentFieldValue *= 2;
        }
    }

    /// <inheritdoc />
    public override void CreatePacket(Packet packet) {
        WriteHeaders(packet);
        
        base.CreatePacket(packet);
        
        // Put the length of the resend data as an ushort in the packet
        var resendLength = (ushort) ResendPacketData.Count;
        if (ResendPacketData.Count > ushort.MaxValue) {
            resendLength = ushort.MaxValue;

            Logger.Error("Length of resend packet data dictionary does not fit in ushort");
        }

        packet.Write(resendLength);

        // Add each entry of lost data to resend to the packet
        foreach (var seqPacketDataPair in ResendPacketData) {
            var seq = seqPacketDataPair.Key;
            var packetData = seqPacketDataPair.Value;

            // Make sure to not put more resend data in the packet than we specified
            if (resendLength-- == 0) {
                break;
            }

            // First write the sequence number it belongs to
            packet.Write(seq);

            // Then write the reliable packet data and note that this packet now contains reliable data
            WritePacketData(packet, packetData);
            ContainsReliableData = true;
        }
        
        // Put the length of the addon resend data as an ushort in the packet
        resendLength = (ushort) ResendAddonPacketData.Count;
        if (ResendAddonPacketData.Count > ushort.MaxValue) {
            resendLength = ushort.MaxValue;

            Logger.Error("Length of addon resend packet data dictionary does not fit in ushort");
        }

        packet.Write(resendLength);

        // Add each entry of lost addon data to resend to the packet
        foreach (var seqAddonDictPair in ResendAddonPacketData) {
            var seq = seqAddonDictPair.Key;
            var addonDataDict = seqAddonDictPair.Value;

            // Make sure to not put more resend data in the packet than we specified
            if (resendLength-- == 0) {
                break;
            }

            // First write the sequence number it belongs to
            packet.Write(seq);

            // Then write the reliable addon data for all addons and note that this packet
            // now contains reliable data
            WriteAddonDataDict(packet, addonDataDict);
            ContainsReliableData = true;
        }
        
        if (ShadeCapability) packet.Write(ShadeMarker);
        packet.WriteLength();
    }

    /// <inheritdoc />
    public override bool ReadPacket(Packet packet) {
        // TODO: maybe get rid of exception catching in packet reading and rely on bool return values for all
        // packet reading methods (including Packet class)
        try {
            ReadHeaders(packet);
        } catch (Exception e) {
            Logger.Debug($"Exception while reading headers of packet:\n{e}");
            return false;
        }

        if (!base.ReadPacket(packet)) {
            return false;
        }

        try {
            // Read the length of the resend data
            var resendLength = packet.ReadUShort();

            while (resendLength-- > 0) {
                // Read the sequence number of the packet it was lost from
                var seq = packet.ReadUShort();

                // Create a new dictionary for the packet data and read the data from the packet into it
                var packetData = new Dictionary<TPacketId, IPacketData>();
                ReadPacketData(packet, packetData);

                // Input the data into the resend dictionary keyed by its sequence number
                ResendPacketData[seq] = packetData;
            }

            // Read the length of the addon resend data
            resendLength = packet.ReadUShort();

            while (resendLength-- > 0) {
                // Read the sequence number of the packet it was lost from
                var seq = packet.ReadUShort();

                // Create a new dictionary for the addon data and read the data from the packet into it
                var addonDataDict = new Dictionary<byte, AddonPacketData>();
                ReadAddonDataDict(packet, addonDataDict);

                // Input the dictionary into the resend dictionary keyed by its sequence number
                ResendAddonPacketData[seq] = addonDataDict;
            }
        } catch (Exception e) {
            Logger.Debug($"Exception while reading update packet resend data:\n{e}");
            return false;
        }

        ShadeCapability = packet.Remaining == 4 && packet.ReadUInt() == ShadeMarker;
        return true;
    }
    
    /// <summary>
    /// Set the reliable packet data contained in the lost packet as resend data in this one.
    /// </summary>
    /// <param name="lostPacket">The update packet instance that was lost.</param>
    public void SetLostReliableData(UpdatePacket<TPacketId> lostPacket) {
        // Keep the original sequence even if a resend itself was lost. GetPacketData()
        // flattens earlier collections into the newest one and loses their provenance.
        var lostPacketData = lostPacket.NormalPacketData;

        var reliable = CopyReliableDataDict(lostPacketData, t => NormalPacketData.ContainsKey(t));
        if (reliable.Count != 0) ResendPacketData[lostPacket.Sequence] = reliable;
        foreach (var prior in lostPacket.ResendPacketData) {
            var data = CopyReliableDataDict(prior.Value,
                t => NormalPacketData.ContainsKey(t) || lostPacketData.ContainsKey(t));
            if (data.Count != 0) ResendPacketData[prior.Key] = data;
        }

        var lostAddonData = lostPacket.AddonPacketData;
        // Create a new dictionary of addon data in which we store all reliable data from the lost packet
        // for all addons in the dictionary
        var toResendAddonData = new Dictionary<byte, AddonPacketData>();

        foreach (var idLostDataPair in lostAddonData) {
            var addonId = idLostDataPair.Key;
            var addonPacketData = idLostDataPair.Value;

            // Construct a new AddonPacketData instance that holds the reliable data only
            var newAddonPacketData = addonPacketData.GetEmptyCopy();
            newAddonPacketData.PacketData = CopyReliableDataDict(
                addonPacketData.PacketData,
                rawPacketId =>
                    AddonPacketData.TryGetValue(addonId, out var existingAddonData)
                    && existingAddonData.PacketData.ContainsKey(rawPacketId));

            if (newAddonPacketData.PacketData.Count != 0) toResendAddonData[addonId] = newAddonPacketData;
        }

        // Put the addon data dictionary in the resend dictionary keyed by its sequence number
        if (toResendAddonData.Count != 0) ResendAddonPacketData[lostPacket.Sequence] = toResendAddonData;
        foreach (var prior in lostPacket.ResendAddonPacketData) {
            ResendAddonPacketData[prior.Key] = prior.Value;
        }
    }
    
    /// <summary>
    /// Copy all reliable data in the given dictionary of lost packet data into a new dictionary.
    /// </summary>
    /// <param name="lostPacketData">The dictionary containing all packet data from a lost packet.</param>
    /// <param name="reliabilityCheck">Function that checks whether for a given key there is newer data
    /// available. If it returns true, lost data will be dropped.</param>
    /// <typeparam name="TKey">The key parameter of the dictionaries to copy.</typeparam>
    /// <returns>A new dictionary containing only the reliable data.</returns>
    private Dictionary<TKey, IPacketData> CopyReliableDataDict<TKey>(
        Dictionary<TKey, IPacketData> lostPacketData,
        Func<TKey, bool> reliabilityCheck
    ) {
        // Create a new dictionary of packet data in which we store all reliable data
        var reliablePacketData = new Dictionary<TKey, IPacketData>();

        foreach (var keyDataPair in lostPacketData) {
            var key = keyDataPair.Key;
            var data = keyDataPair.Value;

            // Check if the packet data is supposed to be reliable
            if (!data.IsReliable) {
                continue;
            }

            // Check whether we can drop it since a newer version of that data already exists
            if (data.DropReliableDataIfNewerExists && reliabilityCheck(key)) {
                continue;
            }

            // Logger.Info($"  Resending {data.GetType()} data");
            reliablePacketData[key] = data;
        }

        return reliablePacketData;
    }

    /// <inheritdoc />
    protected override void CacheAllPacketData() {
        base.CacheAllPacketData();
        
        void AddResendData<TKey>(
            Dictionary<TKey, IPacketData> dataDict,
            Dictionary<TKey, IPacketData> cachedData
        ) {
            foreach (var packetIdDataPair in dataDict) {
                // Get the ID and the data itself
                var packetId = packetIdDataPair.Key;
                var packetData = packetIdDataPair.Value;

                // Check whether for this ID there already exists data
                if (cachedData.TryGetValue(packetId, out var existingPacketData)) {
                    // If the existing data is a PacketDataCollection, we can simply add all the data instance to it
                    // If not, we simply discard the resent data, since it is older
                    if (existingPacketData is RawPacketDataCollection existingPacketDataCollection
                        && packetData is RawPacketDataCollection packetDataCollection) {
                        existingPacketDataCollection.DataInstances.AddRange(packetDataCollection.DataInstances);
                    }
                } else {
                    // If no data exists for this ID, we can simply set the resent data for that key
                    cachedData[packetId] = packetData;
                }
            }
        }
        
        // Iteratively add the resent packet data, but make sure to merge it with existing data
        foreach (var resentPacketData in ResendPacketData.Values) {
            AddResendData(resentPacketData, CachedAllPacketData);
        }
        
        // Iteratively add the resent addon data, but make sure to merge it with existing data
        foreach (var resentAddonData in ResendAddonPacketData.Values) {
            foreach (var addonIdDataPair in resentAddonData) {
                var addonId = addonIdDataPair.Key;
                var addonPacketData = addonIdDataPair.Value;

                if (CachedAllAddonData.TryGetValue(addonId, out var existingAddonPacketData)) {
                    AddResendData(addonPacketData.PacketData, existingAddonPacketData.PacketData);
                } else {
                    CachedAllAddonData[addonId] = addonPacketData;
                }
            }
        }
        
        IsAllPacketDataCached = true;
    }
    
    /// <summary>
    /// Drops resend data that is duplicate, i.e. that we already received in an earlier packet.
    /// </summary>
    /// <param name="receivedSequenceNumbers">A queue containing sequence numbers that were already
    /// received.</param>
    public void DropDuplicateResendData(Queue<ushort> receivedSequenceNumbers) {
        // For each key in the resend dictionary, we check whether it is contained in the
        // queue of sequence numbers that we already received. If so, we remove it from the dictionary
        // because it is duplicate data that we already handled
        foreach (var resendSequence in new List<ushort>(ResendPacketData.Keys)) {
            if (receivedSequenceNumbers.Contains(resendSequence)) {
                // Logger.Info("Dropping resent data due to duplication");
                ResendPacketData.Remove(resendSequence);
            }
        }

        // Do the same for addon data
        foreach (var resendSequence in new List<ushort>(ResendAddonPacketData.Keys)) {
            if (receivedSequenceNumbers.Contains(resendSequence)) {
                // Logger.Info("Dropping resent data due to duplication");
                ResendAddonPacketData.Remove(resendSequence);
            }
        }
    }
}
