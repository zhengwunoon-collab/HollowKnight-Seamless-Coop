using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using Hkmp.Game.Server.Save;
using Hkmp.Networking.Client;
using Hkmp.Ui;

namespace Hkmp.Game.Server;

// One immutable offer per host. Pulling one bounded reliable slice at a time
// keeps a large campaign out of the ordinary movement queue until consent.
internal sealed class CampaignCopy {
    internal const ushort Index = ushort.MaxValue - 18;
    internal const int Slice = 4096;
    private const int MaxPacked = 2 * 1024 * 1024, MaxText = 16 * 1024 * 1024;
    internal const int Decline = -1, Complete = -2, Failed = -3;
    internal readonly Guid Id;
    internal readonly int Slot, Minutes, Members;
    internal readonly DateTime Created;
    internal readonly byte[] Packed;
    private readonly byte[] _digest;
    private readonly DateTime _expiry = DateTime.UtcNow.AddMinutes(3);
    internal bool Expired => DateTime.UtcNow >= _expiry;
    internal string Summary => UiManager.Label("branchSummary", Slot, Members, Minutes,
        Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));

    internal CampaignCopy(byte[] raw, int slot, int minutes, int members) {
        if (raw.Length > MaxText) throw new InvalidDataException();
        Id = Guid.NewGuid();
        Slot = slot;
        Members = members;
        Minutes = minutes;
        Created = DateTime.UtcNow;
        using var stream = new MemoryStream();
        using (var zip = new DeflateStream(stream, CompressionLevel.Fastest, true))
            zip.Write(raw, 0, raw.Length);
        if (stream.Length > MaxPacked) throw new InvalidDataException();
        Packed = stream.ToArray();
        using var sha = SHA256.Create();
        _digest = sha.ComputeHash(Packed);
    }

    internal byte[] Header() {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Id.ToByteArray());
        writer.Write(-1);
        writer.Write(Slot);
        writer.Write(Minutes);
        writer.Write(Members);
        writer.Write(Created.Ticks);
        writer.Write(Packed.Length);
        writer.Write(_digest);
        return stream.ToArray();
    }

    private CampaignCopy(Guid id, BinaryReader reader) {
        Id = id;
        Slot = reader.ReadInt32();
        Minutes = reader.ReadInt32();
        Members = reader.ReadInt32();
        Created = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
        var size = reader.ReadInt32();
        if (size <= 0 || size > MaxPacked || Slot < 1 || Slot > CampaignFiles.Slots ||
            Members < 2 || Minutes < 0 || id == Guid.Empty) throw new InvalidDataException();
        Packed = new byte[size];
        _digest = reader.ReadBytes(32);
    }

    internal byte[] Read() {
        using var sha = SHA256.Create();
        if (!sha.ComputeHash(Packed).SequenceEqual(_digest)) throw new InvalidDataException();
        using var source = new DeflateStream(new MemoryStream(Packed), CompressionMode.Decompress);
        using var dest = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = source.Read(buffer, 0, buffer.Length)) != 0) {
            if (dest.Length + count > MaxText) throw new InvalidDataException();
            dest.Write(buffer, 0, count);
        }
        return dest.ToArray();
    }

    internal static CampaignCopy Pending { get; private set; }
    internal static string Result { get; private set; }
    private static Guid _last;
    private NetClient _net;
    private int _offset;
    internal int Destination { get; private set; }
    internal static void CheckExpiry() {
        if (Pending is { Expired: true }) {
            Pending.Cancel();
            Result = "branchFailed";
        }
    }

    internal static void Disconnect() { Pending = null; Result = null; _last = Guid.Empty; }

    private void Reply(int offset) {
        if (_net.IsConnected)
            _net.UpdateManager.SetSaveUpdate(Index, Id.ToByteArray().Concat(BitConverter.GetBytes(offset)).ToArray());
    }

    internal void Cancel() {
        if (Pending != this) return;
        Pending = null;
        Reply(Decline);
    }

    internal void Accept(int slot) {
        if (Pending != this || Destination != 0) return;
        if (Expired || !_net.IsConnected || slot == 0 || CampaignFiles.Exists(slot)) {
            Cancel();
            Result = "branchFailed";
            return;
        }
        Destination = slot;
        Reply(0);
    }

    internal static void Receive(byte[] data, NetClient net, string owner) {
        if (CampaignFiles.Hosting || !CampaignFiles.Active || data.Length < 20) return;
        using var reader = new BinaryReader(new MemoryStream(data));
        var id = new Guid(reader.ReadBytes(16));
        var offset = reader.ReadInt32();
        var copy = Pending;
        try {
            if (offset == -1 && data.Length == 76 && id != _last && (copy == null || copy.Expired)) {
                Pending = new CampaignCopy(id, reader) { _net = net };
                _last = id;
                Result = null;
                UiManager.InternalChatBox.AddMessage(UiManager.Label("branchNotice"));
                return;
            }
            if (copy == null || copy.Id != id || copy._net != net) return;
            if (offset == Decline && data.Length == 76) return;
            if (offset == Decline || copy.Expired) { Pending = null; Result = "branchFailed"; return; }
            if (copy.Destination == 0 || offset != copy._offset) return;
            int count = System.Math.Min(Slice, copy.Packed.Length - offset);
            if (data.Length != count + 20) throw new InvalidDataException();
            Array.Copy(data, 20, copy.Packed, offset, count);
            copy._offset += count;
            if (copy._offset < copy.Packed.Length) { copy.Reply(copy._offset); return; }
            CampaignFiles.ImportBranch(copy.Read(), copy.Destination, owner);
            Pending = null;
            Result = "branchSaved";
        } catch (Exception e) when (e is not OutOfMemoryException) {
            Logging.Logger.Warn("Campaign copy rejected: " + e.GetType().Name);
            if (copy == null || copy.Id != id) return;
            Pending = null;
            Result = "branchFailed";
        }
        copy.Reply(Result == "branchSaved" ? Complete : Failed);
        UiManager.InternalChatBox.AddMessage(UiManager.Label(Result));
    }
}

internal abstract partial class ServerManager {
    private ServerPlayerData _copyTarget;
    private CampaignCopy _copy;
    internal string CopyResult { get; private set; }

    private bool CanCopyTo(ServerPlayerData peer) =>
        OwnsLocalSaveCampaign && peer != null && peer.CopyOffered && !OwnsLocalSave(peer.AuthKey) &&
        !peer.PendingAdmission && peer.Room.Visit != 0 && _playerData.TryGetValue(peer.Id, out var active) &&
        active == peer && ServerSaveData.PlayerSaveData.ContainsKey(peer.AuthKey);

    internal ServerPlayerData[] CopyTargets() {
        lock (_roomLock) return _playerData.Values.Where(CanCopyTo).OrderBy(p => p.Id).ToArray();
    }

    internal CampaignCopy PreviewCopy(ServerPlayerData peer) {
        lock (_roomLock) {
            if (!CanCopyTo(peer)) return null;
            var raw = CampaignFiles.ExportBranch(peer.AuthKey, out var slot, out var minutes, out var members);
            return new CampaignCopy(raw, slot, minutes, members);
        }
    }

    internal void SendCopy(ServerPlayerData peer, CampaignCopy preview) {
        lock (_roomLock) {
            if (preview == null || preview.Expired || !CanCopyTo(peer) || SendingCopy) {
                CopyResult = "branchFailed";
                return;
            }
            _copyTarget = peer;
            _copy = preview;
            CopyResult = "branchWaiting";
            _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(CampaignCopy.Index, preview.Header());
        }
    }

    internal bool SendingCopy {
        get {
            lock (_roomLock) {
                if (_copy != null && (_copy.Expired || !CanCopyTo(_copyTarget))) FinishCopy("branchFailed");
                return _copy != null;
            }
        }
    }

    private void FinishCopy(string key) { _copy = null; _copyTarget = null; CopyResult = key; }

    internal void CancelCopy() {
        lock (_roomLock) {
            if (SendingCopy) {
                _netServer.GetUpdateManagerForClient(_copyTarget.Id)?.SetSaveUpdate(CampaignCopy.Index,
                    _copy.Id.ToByteArray().Concat(BitConverter.GetBytes(CampaignCopy.Decline)).ToArray());
                FinishCopy(null);
            }
        }
    }

    private void OnCopyRequest(ServerPlayerData peer, byte[] request) {
        if (request.Length != 20 || !SendingCopy || peer != _copyTarget ||
            !_copy.Id.ToByteArray().SequenceEqual(request.Take(16))) return;
        var offset = BitConverter.ToInt32(request, 16);
        if (offset < 0) {
            FinishCopy(offset == CampaignCopy.Complete ? "branchDelivered" : "branchFailed");
            return;
        }
        if (offset >= _copy.Packed.Length || offset % CampaignCopy.Slice != 0) return;
        var count = System.Math.Min(_copy.Packed.Length - offset, CampaignCopy.Slice);
        var frame = new byte[20 + count];
        Array.Copy(request, frame, 20);
        Array.Copy(_copy.Packed, offset, frame, 20, count);
        _netServer.GetUpdateManagerForClient(peer.Id)?.SetSaveUpdate(CampaignCopy.Index, frame);
    }
}
