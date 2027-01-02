using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Hkmp.Game.Client.Save;
using Hkmp.Util;
using Hkmp.Ui;
using Modding;
using Modding.Patches;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Server.Save;

// Adapted from HKMultiplayerMOD CoopSaves and WorldStore (MIT, Yesid Robayo).
// HKMP supplies the authoritative member records and bootstraps the guest in memory.
internal sealed class CampaignSave {
    public Guid CampaignId { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public Guid CopyFamily { get; set; }
    public int CampaignSlot { get; set; }
    public string CampaignOwner { get; set; }
    public bool AllowMatchHost { get; set; }
    public bool AllowPartnerTravel { get; set; }
    public byte FriendlyKnockback { get; set; }
    public bool SplitGodhome { get; set; }
    public SaveGameData Native { get; set; }
    public ModSaveFile Members { get; set; }
    // Only until the owner's loopback receipt reaches the native Knight.
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public ModSaveFile.SaveData PendingOwnerMatch { get; set; }
    public ModSaveFile.SaveData World { get; set; }

    internal ServerSaveData ReadProgress() {
        var save = Members.ToServerSaveData();
        save.GlobalSaveData = ReadWorld();
        // The old host could save in the frame between the native callback
        // and its member packet. After the split only the committed records
        // are authoritative, including when the host saw a provisional win.
        if (!SplitGodhome && save.PlayerSaveData.TryGetValue(CampaignOwner, out var owner))
            SaveManager.IncludeLegacyGodhome(Native.playerData, save.GlobalSaveData, owner);
        save.RestoreGodhome();
        return save;
    }

    internal Dictionary<ushort, byte[]> ReadWorld() {
        var world = EncodeUtil.ConvertToServerSaveData(World);
        // SharedProgress.Excluded (HKMultiplayerMOD). Only a local Lift Move / New Scene
        // enters via elev_entrance. Never replay an old transit on a walking entrance.
        world.Remove(SaveDataMapping.Instance.PlayerDataIndices["liftArrival"]);

        // Older hosts indexed the physical room instead of the authored PersistentBoolItem
        // scene in 05c and 31b. Only fill missing permanent switches from this record's host.
        foreach (var item in Native.sceneData.persistentBoolItems) {
            if (!item.activated || item.semiPersistent) continue;
            var key = new PersistentItemKey { Id = item.id, SceneName = item.sceneName };
            if (key == SaveDataMapping.Myla || SaveDataMapping.Instance.PermanentActors.ContainsFirst(key)) {
                world[SaveDataMapping.Instance.PersistentBoolIndices[key]] = [1];
                continue;
            }
            if (SaveDataMapping.ActivationRoom(key) == key.SceneName) continue;
            world.TryAdd(SaveDataMapping.Instance.PersistentBoolIndices[key], [1]);
        }

        return world;
    }
}

internal static partial class CampaignFiles {
    private const int CoopSlot = -1;
    internal const int Slots = 4;
    private static Guid _id;
    private static bool _recovered;
    private static CampaignHistory.Commit _committed;
    private static int _slot;
    private static int _savedCloaks;
    private static bool _guest;
    private static readonly MethodInfo ResetTimer = typeof(global::GameManager)
        .GetMethod("ResetGameTimer", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly JsonSerializerSettings Settings = new() {
        ContractResolver = ShouldSerializeContractResolver.Instance,
        TypeNameHandling = TypeNameHandling.None,
        ObjectCreationHandling = ObjectCreationHandling.Replace,
        Converters = JsonConverterTypes.ConverterTypes
    };

    private static (int charge, int reserve)? _resumeSoul;

    internal static void PrepareContinue() {
        if (!Hosting && !_guest) return;
        var pd = PlayerData.instance;
        // Separate a saved return to the dish from walking in after login.
        // Only fixed categories go to the offline support report.
        var source = pd.respawnScene == "Abyss_10" ? "dish" : pd.respawnScene == "Abyss_09" ? "shore" : "other";
        var point = pd.respawnMarkerName == "Death Respawn Marker" && pd.respawnType == 0 ? "ground" : "other";
        TraceSave($"resume-{source}-{point}-{(pd.hasShadowDash ? "owned" : "missing")}-{(pd.playTime > 0 ? "timed" : "zero")}");
        _resumeSoul = (pd.MPCharge, pd.MPReserve);
        global::GameManager.instance.OnFinishedEnteringScene += FinishContinue;
    }

    // ContinueGame uses the native death/bench respawn coroutine, which clears Soul.
    // Reapply only this loaded character's saved amounts at the end of its initial entry.
    private static void FinishContinue() {
        if (_resumeSoul is not {} saved) return;
        CancelContinue();
        TraceSave("entered");
        PlayerData.instance.SetInt("MPCharge", saved.charge);
        PlayerData.instance.SetInt("MPReserve", saved.reserve);
    }

    private static void CancelContinue() {
        if (!_resumeSoul.HasValue) return;
        _resumeSoul = null;
        global::GameManager.instance.OnFinishedEnteringScene -= FinishContinue;
    }

    private static ModSaveFile.SaveData _ownerMatch;
    internal static void OwnerApplied() => _ownerMatch = null;

    // A guest may be at a bench while the host is mid-fight, dead or in transit.
    // Checkpoint the recipient against the last intact native image. Never run a
    // new host bench save or overwrite a live level from a network callback.
    internal static bool CommitMatch(string member, Dictionary<ushort, byte[]> personal, MatchProgress plan) =>
        CommitPersonal(member, personal, plan.Changes);

    internal static bool CommitPersonal(string member, Dictionary<ushort, byte[]> personal,
        Dictionary<ushort, byte[]> changes) {
        if (!Hosting || _committed == null) return false;
        try {
            var next = _committed.WithPersonal(_slot, _id, member, personal, changes, JsonSerializer.Create(Settings), out var pending);
            if (next == null) return false;
            SafeFile.Publish(FileFor(_slot), next.Text, !_recovered);
            _recovered = false;
            _committed = next;
            if (pending != null) _ownerMatch = pending;
            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) {
            Logger.Error($"Campaign {_slot}: {e.GetType().Name} saving approved progress");
            return false;
        }
    }

    // Bootstrap is scoped to the authenticated member, never the other players' sidecars.
    internal static byte[] CharacterBootstrap { get; private set; }
    internal const ushort CharacterSlot = ushort.MaxValue - 19;
    internal static Guid CharacterCampaign => Active ? _id : Guid.Empty;

    internal static void SetGuestCharacterCampaign(Guid id, byte[] character) {
        if (!_guest || Hosting || _id != Guid.Empty) return;
        _id = id;
        CharacterBootstrap = character;
    }

    internal static string CharacterFile(Guid id, bool host) =>
        Path.Combine(ProfileDirectory, "SeamlessCoop", "Characters", (host ? "host-" : "guest-") + id.ToString("N") + ".json");

    internal static bool Hosting => _slot != 0;
    internal static bool Active => Hosting || _guest;
    internal static bool RetryMemberSave { get; set; }
    internal static event Func<SaveGameData, CampaignSave> Snapshot;

#if HK_UNITY6
    // Keep DesktopPlatform.Awake, shared.dat, ModHooks and the campaign root on
    // the isolated profile. Only Start Game can opt the four local slots into
    // the native directory. Resolve the path before native I/O, never on completion.
    private static MonoMod.RuntimeDetour.Hook _metadataHook;
    private static readonly MethodInfo DesktopSlotPath = typeof(DesktopPlatform)
        .GetMethod("GetSaveSlotPath", BindingFlags.Instance | BindingFlags.NonPublic);
    private static bool _nativeSlots;
    internal static bool SeparateProfiles => _metadataHook != null;
    internal static bool HasLegacySlots => SeparateProfiles && Enumerable.Range(1, Slots)
        .Any(n => File.Exists(Path.Combine(ProfileDirectory, $"user{n}.dat")));

    internal static void SelectSinglePlayer(bool native) {
        RequireInactive();
        _nativeSlots = native && SeparateProfiles;
    }

    internal static void IsolateSlots() => _nativeSlots = false;

    private static bool Native(int slot) => _nativeSlots && !Hosting && !_guest && slot is >= 1 and <= Slots;

    private static string SlotPath(On.DesktopPlatform.orig_GetSaveSlotPath orig, DesktopPlatform self,
        int slot, int usage) {
        var path = orig(self, slot, usage);
        if (!Native(slot)) return path;
        // Respect mod-specific filenames without forwarding them to the vanilla directory.
        var name = $"user{slot}.dat" + (usage == 1 ? ".bak" : usage == 2 ? ".del" : "");
        return path == Path.Combine(ProfileDirectory, name) ? Path.Combine(Application.persistentDataPath, name) : path;
    }

    private static string MetadataPath(Func<int, string> orig, int slot) {
        if (!Native(slot)) return orig(slot);
        // A filename hook can keep an alternative save in the private profile.
        // Resolve the same desktop slot before reading, rotating or clearing its metadata.
        var path = (string) DesktopSlotPath.Invoke(Platform.Current, new object[] { slot, 0 });
        return path == Path.Combine(Application.persistentDataPath, $"user{slot}.dat")
            ? Path.Combine(Application.persistentDataPath, $"user{slot}.modded.json")
            : orig(slot);
    }

    private static void InstallSlotRouting() {
        if (ProfileDirectory == Application.persistentDataPath || DesktopSlotPath == null) return;
        var method = typeof(global::GameManager).GetMethod("ModdedSavePath", BindingFlags.NonPublic | BindingFlags.Static);
        // PR164 keeps per-save mod settings outside DesktopPlatform. Install both
        // hooks before allowing reads, clears or writes to select the native root.
        var hook = new MonoMod.RuntimeDetour.Hook(method, MetadataPath);
        On.DesktopPlatform.GetSaveSlotPath += SlotPath;
        _metadataHook = hook;
    }
#else
    internal static void IsolateSlots() { }
#endif

    private static string FileFor(int slot) {
        if (slot < 1 || slot > Slots) throw new ArgumentOutOfRangeException(nameof(slot));
        return Path.Combine(ProfileDirectory, "SeamlessCoop", "Campaigns", $"campaign-{slot}.json");
    }

    // The private Windows installation redirects the platform before its first read.
    // Standard installations continue using the game's original directory.
    private static string ProfileDirectory {
#if HK_UNITY6
        get => Platform.Current.UserDataDirectory;
#else
        get => Application.persistentDataPath;
#endif
    }

    internal static bool Exists(int slot) {
        var path = FileFor(slot);
        return SafeFile.Candidates(path).Any(File.Exists) || CampaignHistory.Archives(path).Any();
    }

    private static void RequireInactive() {
        if (Active) throw new InvalidOperationException("Campaign already active");
    }

    private static CampaignSave Decode(JObject document) {
        if (!CampaignHistory.HasHostImage(document)) return null;
        try {
            return document?.ToObject<CampaignSave>(JsonSerializer.Create(Settings));
        } catch (Exception e) when (e is JsonException or FormatException or OverflowException or InvalidCastException) {
            Logger.Warn($"Campaign: {e.GetType().Name} while decoding");
            return null;
        }
    }

    // WorldStore.ReadSlot and CreateFromSave (HKMultiplayerMOD 999e9563, MIT,
    // Yesid Robayo). Read only the platform's string envelope or plain JSON.
    // Never construct objects from serialized runtime type names.
    internal static void ReadSlot(int slot, Action<SaveGameData> done) {
        if (Platform.Current == null || !Platform.IsSaveSlotIndexValid(slot)) {
            done(null);
            return;
        }

        var main = System.Threading.SynchronizationContext.Current;
        void Preview(byte[] bytes) {
            var data = DecodeVanilla(bytes);
            main.Post(_ => done(data), null);
        }
        if (ProfileDirectory == Application.persistentDataPath) {
            Platform.Current.ReadSaveSlot(slot, Preview);
            return;
        }

        // FC31 reads across profiles without opening the native slot menu. Never ask the
        // redirected platform to load, rotate or restore a vanilla backup.
        byte[] source = null;
        if (slot is >= 1 and <= Slots) {
            var path = Path.Combine(Application.persistentDataPath, $"user{slot}.dat");
            try {
                if (File.Exists(path)) source = File.ReadAllBytes(path);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                Logger.Warn($"Vanilla preview unavailable ({e.GetType().Name})");
            }
        }
        Preview(source);
    }

    internal static SaveGameData DecodeVanilla(byte[] bytes) {
        SaveGameData data = null;
        try {
            if (bytes != null && bytes.Length > 0) {
                string text;
                using var reader = new BinaryReader(new MemoryStream(bytes));
                if (bytes[0] == 0) {
                    if (bytes.Length < 24 || bytes[17] != 6) throw new InvalidDataException();
                    reader.BaseStream.Position = 22;
                    var encrypted = reader.ReadString();
                    if (reader.ReadByte() != 11 || reader.BaseStream.Position != bytes.Length)
                        throw new InvalidDataException();
                    text = StringEncrypt.DecryptData(encrypted);
                } else {
                    text = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
                }

                var root = JObject.Parse(text);
                if (root["playerData"] is JObject && root["sceneData"] is JObject) {
                    var candidate = root.ToObject<SaveGameData>(JsonSerializer.Create(Settings));
                    if (candidate?.playerData != null && candidate.sceneData != null &&
                        candidate.playerData.permadeathMode != 2) data = candidate;
                }
            }
        } catch (Exception e) when (e is not OutOfMemoryException) {
            Logger.Warn($"Vanilla preview failed ({e.GetType().Name})");
        }
        return data;
    }

    internal static void CreateFromSave(int slot, string owner, SaveGameData data) {
        RequireInactive();
        if (Exists(slot) || string.IsNullOrEmpty(owner) || data?.playerData == null ||
            data.sceneData == null) throw new InvalidDataException();
        if (!ServerSaveData.SupportsCampaignMode(data.playerData.permadeathMode, data.playerData.bossRushMode))
            throw new NotSupportedException();
        var server = new ServerSaveData {
            GlobalSaveData = SaveManager.Extract(true, data.playerData, data.sceneData)
        };
        // At vanilla import only, this is the native predicate for the five
        // Abyss_19 readers. A managed member's Journal is never proof of a win.
        if (data.playerData.killedInfectedKnight)
            server.GlobalSaveData[SaveDataMapping.Instance.PersistentBoolIndices[SaveDataMapping.VesselClear]] = [1];
        server.PlayerSaveData[owner] = SaveManager.Extract(false, data.playerData, data.sceneData);
        server.EnableFixedLoot();
        var record = new CampaignSave {
            CampaignId = Guid.NewGuid(), CampaignSlot = slot, CampaignOwner = owner, SplitGodhome = true,
            Native = data, Members = ModSaveFile.FromServerSaveData(server),
            World = EncodeUtil.ConvertFromServerSaveData(server.GlobalSaveData)
        };
        var text = JsonConvert.SerializeObject(record, Formatting.None, Settings);
        if (!CampaignHistory.OwnedBy(CampaignHistory.Document(text, slot), owner))
            throw new InvalidDataException("Incomplete import");
        var path = FileFor(slot);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        SafeFile.PublishNew(path, text);
    }

    // WorldStore.ReadInfo/RebuildInfo (HKMultiplayerMOD, MIT). Derive the card
    // from the committed owner snapshot, never publish an info file or load a slot.
    internal static (string label, JObject player) Card(int slot, string owner) {
        try {
            var path = FileFor(slot);
            foreach (var candidate in SafeFile.Candidates(path)) {
                var doc = CampaignHistory.Document(CampaignHistory.Contents(candidate), slot);
                if (doc == null) continue;
                if (!CampaignHistory.OwnedBy(doc, owner)) return ("slotOther", null);
                if (!CampaignHistory.HasHostImage(doc)) continue;
                return (candidate == path ? "slotOwner" : "slotBackup", (JObject) doc["Native"]["playerData"]);
            }
            return (Exists(slot) ? "slotCorrupt" : "slotEmpty", null);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) {
            return ("slotCorrupt", null);
        }
    }

    internal static bool CanDelete(int slot, string owner) {
        var path = FileFor(slot);
        try {
            foreach (var candidate in SafeFile.Candidates(path)) {
                if (!File.Exists(candidate)) continue;
                var document = CampaignHistory.Document(CampaignHistory.Contents(candidate), slot);
                if (document != null) return CampaignHistory.OwnedBy(document, owner);
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Logger.Warn($"Campaign {slot}: {e.GetType().Name} while checking ownership");
        }
        return false;
    }

    internal static CampaignSave Read(int slot, string owner) {
        RequireInactive();
        if (!Exists(slot)) return null;
        var path = FileFor(slot);
        foreach (var candidate in SafeFile.Candidates(path)) {
            string text;
            try {
                text = CampaignHistory.Contents(candidate);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                Logger.Warn($"Campaign {slot}: {e.GetType().Name} while loading");
                continue;
            }
            var document = CampaignHistory.Document(text, slot);
            if (document != null && !CampaignHistory.OwnedBy(document, owner))
                throw new UnauthorizedAccessException("Campaign owner mismatch");
            var record = Decode(document);
            if (record == null) continue;
            var player = record.Native.playerData;
            if (!ServerSaveData.SupportsCampaignMode(player.permadeathMode, player.bossRushMode, record.World.PlayerDataEntries))
                throw new NotSupportedException();
            _committed = new CampaignHistory.Commit(text, document);
            _recovered = candidate != path;
            if (_recovered) Logger.Info($"Campaign {slot}: restored committed backup");
            // Keep the unmodified original as the recovery point. No write to
            // either snapshot until normal campaign publication.
            if (!_recovered) RestoreInterruptedPickups(record, path);
            TryCheckpoint(path, text, _recovered ? CampaignHistory.Rescue : "");
            return record;
        }
        throw new InvalidDataException($"No complete record for campaign {slot}");
    }

    // Older clients could publish the removal on Get and disconnect before
    // receiving the fragment. Do not scan history for a normal campaign.
    private static void RestoreInterruptedPickups(CampaignSave record, string path) {
        if (record.CampaignId == Guid.Empty) return;
        try {
            var pending = new List<(string Member, bool Mask, Dictionary<ushort, byte[]> Data)>();
            foreach (var (member, saved) in record.Members.PlayerSaveData) {
                if (member == record.CampaignOwner && record.PendingOwnerMatch != null) continue;
                if (saved?.SceneData?.PersistentBoolData == null) continue;
                var data = EncodeUtil.ConvertToServerSaveData(saved);
                foreach (var mask in new[] { true, false }) {
                    var (count, receipts) = MatchProgress.FragmentTally(data, mask);
                    if (count >= 0 && receipts == count + 1) pending.Add((member, mask, data));
                }
            }
            if (pending.Count == 0) return;
            foreach (var candidate in CampaignHistory.Points(path).Where(file => file != path)) {
                if (candidate.EndsWith(CampaignHistory.BeforeRestore + ".json", StringComparison.Ordinal)) break;
                var old = Decode(CampaignHistory.Document(CampaignHistory.Contents(candidate), record.CampaignSlot));
                if (old?.Members?.PlayerSaveData == null || old.CampaignId != record.CampaignId ||
                    old.CampaignOwner != record.CampaignOwner || old.CopyFamily != record.CopyFamily) break;
                for (var i = pending.Count - 1; i >= 0; i--) {
                    var (member, mask, data) = pending[i];
                    if (!old.Members.PlayerSaveData.TryGetValue(member, out var prior) ||
                        prior?.SceneData?.PersistentBoolData == null || member == old.CampaignOwner && old.PendingOwnerMatch != null) {
                        pending.RemoveAt(i);
                        continue;
                    }
                    var previous = EncodeUtil.ConvertToServerSaveData(prior);
                    if (MatchProgress.FragmentTally(previous, mask) == MatchProgress.FragmentTally(data, mask) &&
                        MatchProgress.FragmentReceipts(mask).All(id =>
                            ServerSaveData.IsSet(previous, id) == ServerSaveData.IsSet(data, id))) continue;
                    pending.RemoveAt(i); // Only the nearest different state can establish the transition.
                    var key = MatchProgress.InterruptedPickup(data, previous, mask);
                    if (key == null) continue;
                    var items = record.Members.PlayerSaveData[member].SceneData.PersistentBoolData;
                    var item = items.SingleOrDefault(p => p.GetKey() == key);
                    if (item == null || !item.Activated) continue;
                    if (member == record.CampaignOwner) {
                        var native = record.Native;
                        var state = native.sceneData.persistentBoolItems.SingleOrDefault(p =>
                            p.id == key.Id && p.sceneName == key.SceneName);
                        if (state == null || !state.activated ||
                            MatchProgress.InterruptedPickup(SaveManager.Extract(false, native.playerData, native.sceneData),
                                previous, mask) != key) continue;
                        state.activated = false;
                    }
                    item.Activated = false;
                    Logger.Info($"Reopened interrupted {key.Id} in {key.SceneName}");
                }
                if (pending.Count == 0) break;
            }
        } catch (Exception e) {
            // A damaged optional archive cannot disqualify the validated current save.
            Logger.Warn($"Fragment history unavailable ({e.GetType().Name})");
        }
    }

    // Like WorldStore.Backup, automatic history must not block ordinary play.
    // Manual restore requires its undo point and calls Archive directly.
    private static bool TryCheckpoint(string path, string text, string kind) {
        try {
            CampaignHistory.Archive(path, text, kind);
            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Logger.Warn($"Campaign checkpoint unavailable ({e.GetType().Name})");
            return false;
        }
    }

    internal static string[] Points(int slot) {
        RequireInactive();
        var path = FileFor(slot);
        return CampaignHistory.Points(path).ToArray();
    }

    internal static CampaignHistory.Preview Inspect(int slot, string source, string host) {
        RequireInactive();
        return new CampaignHistory.Preview(FileFor(slot), source, slot, host, doc => Decode(doc) != null);
    }

    internal static void Restore(CampaignHistory.Preview preview) {
        RequireInactive();
        preview.Restore(FileFor(preview.Slot));
    }

    internal static void Delete(int slot) {
        RequireInactive();
        var path = FileFor(slot);
        CampaignHistory.Delete(path);
        foreach (var file in SafeFile.Candidates(path).Append(path + ".tmp")) {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    internal static void Install() {
#if HK_UNITY6
        InstallSlotRouting();
#endif
        On.GameManager.SaveGame_int_Action1 += Save;
        ModHooks.BeforePlayerDeadHook += CancelContinue;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += (_, next) => {
            if (next.name == "Menu_Title") Detach();
        };
    }

    internal static void TraceSave(string phase) =>
        Logger.Info(FormattableString.Invariant($"[CampaignCheck] {DateTime.UtcNow:HHmmssfff} save={phase}"));

    internal static void Detach() {
        if (Active) TraceSave("detached");
        IsolateSlots();
        _slot = 0;
        _id = Guid.Empty;
        CharacterBootstrap = null;
        Family = Guid.Empty;
        _guest = false;
        _committed = null;
        _ownerMatch = null;
        RetryMemberSave = false;
        _recovered = false;
        CancelContinue();
    }

    internal static void Enter(int slot, CampaignSave record) {
        RequireInactive();
        IsolateSlots();
        var gm = global::GameManager.instance;
        _slot = slot;
        _ownerMatch = record?.PendingOwnerMatch;
        _savedCloaks = -1;
        _id = record?.CampaignId ?? Guid.NewGuid();
        CharacterBootstrap = record != null && record.Members.PlayerSaveData.TryGetValue(record.CampaignOwner, out var member)
            ? member.Character : null;
        Family = record?.CopyFamily ?? Guid.Empty;
        gm.profileID = CoopSlot;
        if (record == null) {
            _committed = null;
            _recovered = false;
            gm.playerData.Reset();
            gm.sceneData.Reset();
        } else {
            PlayerData.instance = gm.playerData = record.Native.playerData;
            gm.playerData.liftArrival = false;
            SceneData.instance = gm.sceneData = record.Native.sceneData;
        }
        BindProfile(gm);
        TraceSave(_recovered ? "recovered" : "host");
    }

    internal static bool EnterGuest() {
        if (Active) {
            TraceSave("rejected");
            return false;
        }
        IsolateSlots();
        var gm = global::GameManager.instance;
        _guest = true;
        gm.profileID = CoopSlot;
        gm.playerData.Reset();
        gm.sceneData.Reset();
        BindProfile(gm);
        TraceSave("guest");
        return true;
    }

    private static void BindProfile(global::GameManager gm) {
        // The native timer still refers to the previous Knight until the first
        // scene transition. A save on quit can arrive during the initial fade.
        ResetTimer?.Invoke(gm, null);
        gm.inputHandler.RefreshPlayerData();
    }

    private static void Save(On.GameManager.orig_SaveGame_int_Action1 orig, global::GameManager gm,
        int slot, Action<bool> callback) {
        if (!Active) { orig(gm, slot, callback); return; }
        var success = false;
        string notice = null;
        try {
            if (gm.profileID != CoopSlot || gm.playerData != PlayerData.instance || gm.sceneData != SceneData.instance)
                throw new InvalidDataException("Inactive campaign profile");
            gm.SaveLevelState();
            var pd = gm.playerData;
            pd.SetFloat("playTime", gm.PlayTime);
            ResetTimer?.Invoke(gm, null);
            if (Hosting) {
                pd.CountGameCompletion();
                var record = Snapshot(new SaveGameData(pd, gm.sceneData));
                var path = FileFor(_slot);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                record.PendingOwnerMatch = _ownerMatch;
                record.CampaignSlot = _slot;
                record.CampaignId = _id;
                record.CopyFamily = Family;
                var text = JsonConvert.SerializeObject(record, Formatting.None, Settings);
                var next = CampaignHistory.Commit.Prepare(text, _slot, _id, _committed);
                if (next.LostProgressSince(_committed)) {
                    notice = TryCheckpoint(path, _committed.Text, CampaignHistory.Rescue) ? "rescueSaved" : "rescueFailed";
                }
                SafeFile.Publish(path, text, !_recovered);
                _committed = next;
                _recovered = false;
                RetryMemberSave = false;
                // Only report a count from the committed snapshot. No member keys.
                var cloaks = record.Members.PlayerSaveData.Values.Count(member =>
                    member.PlayerDataEntries.Exists(entry => entry.Name == "hasShadowDash" && entry.Value is true));
                if (_savedCloaks != cloaks) {
                    _savedCloaks = cloaks;
                    Logger.Info(FormattableString.Invariant($"[CampaignCheck] {DateTime.UtcNow:HHmmssfff} savedCloaks={cloaks}"));
                }
            }
            Client.PlayableHero.Current?.SaveCharacter(_id, Hosting);
            success = true;
        } catch (Exception e) {
            TraceSave(e is InvalidDataException ? "rejected" : "failed");
            Logger.Error($"Failed to save cooperative campaign {_slot}: {e}");
        }
        callback?.Invoke(success);
        if (success && notice != null) UiManager.InternalChatBox?.AddMessage(UiManager.Label(notice));
    }
}
