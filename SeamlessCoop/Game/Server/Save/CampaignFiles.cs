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
    public int CampaignSlot { get; set; }
    public string CampaignOwner { get; set; }
    public bool AllowMatchHost { get; set; }
    public bool AllowPartnerTravel { get; set; }
    public byte FriendlyKnockback { get; set; }
    public SaveGameData Native { get; set; }
    public ModSaveFile Members { get; set; }
    public ModSaveFile.SaveData World { get; set; }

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

internal static class CampaignFiles {
    private const int CoopSlot = -1;
    internal const int Slots = 4;
    private static Guid _id;
    private static bool _recovered;
    private static CampaignHistory.Commit _committed;
    private static int _slot;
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
        _resumeSoul = (pd.MPCharge, pd.MPReserve);
        global::GameManager.instance.OnFinishedEnteringScene += FinishContinue;
    }

    // ContinueGame uses the native death/bench respawn coroutine, which clears Soul.
    // Reapply only this loaded character's saved amounts at the end of its initial entry.
    private static void FinishContinue() {
        if (_resumeSoul is not {} saved) return;
        CancelContinue();
        PlayerData.instance.SetInt("MPCharge", saved.charge);
        PlayerData.instance.SetInt("MPReserve", saved.reserve);
    }

    private static void CancelContinue() {
        if (!_resumeSoul.HasValue) return;
        _resumeSoul = null;
        global::GameManager.instance.OnFinishedEnteringScene -= FinishContinue;
    }

    internal static bool Hosting => _slot != 0;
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
#if HK_MAC
        get => MacGamePaths.SaveDirectory;
#elif HK_UNITY6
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
        if (Hosting || _guest) throw new InvalidOperationException("Campaign already active");
    }

    private static CampaignSave Decode(JObject document) {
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
#if HK_MAC
        Platform.Current.ReadSaveSlot(slot, Preview);
#else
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
#endif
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
        server.PlayerSaveData[owner] = SaveManager.Extract(false, data.playerData, data.sceneData);
        server.EnableFixedLoot();
        var record = new CampaignSave {
            CampaignId = Guid.NewGuid(), CampaignSlot = slot, CampaignOwner = owner,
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
            var record = Decode(document);
            if (record == null) continue;
            if (!CampaignHistory.OwnedBy(document, owner))
                throw new UnauthorizedAccessException("Campaign owner mismatch");
            var player = record.Native.playerData;
            if (!ServerSaveData.SupportsCampaignMode(player.permadeathMode, player.bossRushMode, record.World.PlayerDataEntries))
                throw new NotSupportedException();
            _committed = new CampaignHistory.Commit(text, document);
            _recovered = candidate != path;
            if (_recovered) Logger.Info($"Campaign {slot}: restored committed backup");
            TryCheckpoint(path, text, _recovered ? CampaignHistory.Rescue : "");
            return record;
        }
        throw new InvalidDataException($"No complete record for campaign {slot}");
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
#if HK_UNITY6 && !HK_MAC
        InstallSlotRouting();
#endif
        On.GameManager.SaveGame_int_Action1 += Save;
        ModHooks.BeforePlayerDeadHook += CancelContinue;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += (_, next) => {
            if (next.name != "Menu_Title") return;
            IsolateSlots();
            _slot = 0;
            _guest = false;
            _committed = null;
            CancelContinue();
        };
    }

    internal static void Enter(int slot, CampaignSave record) {
        IsolateSlots();
        var gm = global::GameManager.instance;
        _slot = slot;
        _id = record?.CampaignId ?? Guid.NewGuid();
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
        gm.inputHandler.RefreshPlayerData();
    }

    internal static void EnterGuest() {
        IsolateSlots();
        var gm = global::GameManager.instance;
        _guest = true;
        gm.profileID = CoopSlot;
        gm.playerData.Reset();
        gm.sceneData.Reset();
        gm.inputHandler.RefreshPlayerData();
    }

    private static void Save(On.GameManager.orig_SaveGame_int_Action1 orig, global::GameManager gm,
        int slot, Action<bool> callback) {
        if (!Hosting && !_guest) { orig(gm, slot, callback); return; }
        var success = false;
        string notice = null;
        try {
            gm.SaveLevelState();
            var pd = gm.playerData;
            pd.SetFloat("playTime", gm.PlayTime);
            ResetTimer?.Invoke(gm, null);
            if (Hosting) {
                pd.CountGameCompletion();
                var record = Snapshot(new SaveGameData(pd, gm.sceneData));
                var path = FileFor(_slot);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                record.CampaignSlot = _slot;
                record.CampaignId = _id;
                var text = JsonConvert.SerializeObject(record, Formatting.None, Settings);
                var document = CampaignHistory.Document(text, _slot) ??
                    throw new InvalidDataException("Incomplete campaign snapshot");
                var next = new CampaignHistory.Commit(text, document);
                if (next.LostProgressSince(_committed)) {
                    notice = TryCheckpoint(path, _committed.Text, CampaignHistory.Rescue) ? "rescueSaved" : "rescueFailed";
                }
                SafeFile.Publish(path, text, !_recovered);
                _committed = next;
                _recovered = false;
            }
            success = true;
        } catch (Exception e) {
            Logger.Error($"Failed to save cooperative campaign {_slot}: {e}");
        }
        callback?.Invoke(success);
        if (success && notice != null) UiManager.InternalChatBox?.AddMessage(UiManager.Label(notice));
    }
}
