using System;
using System.Reflection;
using System.IO;
using Hkmp.Game.Server.Save;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.SceneManagement;
using Hkmp.Game.Client.Entity;
using Hkmp.Networking.Client;
using UnityEngine;
using Clip = Hkmp.Animation.AnimationClip;

namespace Hkmp.Game.Client;

// Optional Unity 6 adapter. Adapted from HkmpLink and HeroSwitch in
// HornetInHallownest dadd804 (MIT, Jakob Hellermann). No asset loading here.
// This mod remains responsible for creating, switching and controlling its hero.
internal sealed partial class PlayableHero {
    private readonly Func<bool> _active, _dual;
    private readonly Func<GameObject> _root;
    private readonly Func<Component> _actor;
    internal static PlayableHero Current { get; private set; }
    private tk2dSpriteAnimator _animator;
    private tk2dSpriteAnimation _library;
    private tk2dSpriteAnimationClip _sent;
    private float _refresh;
    private uint _signature;
    private VisitorEffect.Library _effects;
    private float _nextSample;
    private bool _published;
    private Action _sync;
    private Action _switch;
    internal bool IsHornet => _active() && !_dual();
    internal bool CanSwitch => _switch != null && !_dual() && _actor();
    internal void Switch() {
        if (CanSwitch) _switch();
    }
    // Only the allowlisted member projection travels. Upstream settings and assets stay local.
    private SharedShades _wallet;
    private FieldInfo _forwarded;

    // HitBridgeModule sets this only around the real upstream responder call.
    // Visual poses and remote animation events are never attack authorizations.
    internal static bool Forwarded => Current?._ticking == true || Current?._forwarded?.GetValue(null) != null;

    private FieldInfo _corpseMoney;
    private int _lastPool = -1;
    private bool _lastActive;
    private bool _lastDead;
    private uint _checkpointVisit;
    private float _nextCheckpoint;

    internal byte[] CaptureCharacter() {
        if (_loaded == Guid.Empty || _loaded != CampaignFiles.CharacterCampaign || _readFailed || !_actor()) return null;
        try {
            var data = _saveLocal.Invoke(_mod, null);
            return data == null ? null : CharacterRecord.Pack(JObject.FromObject(data));
        } catch (Exception error) when (error is not OutOfMemoryException) {
            Logging.Logger.Warn("Character checkpoint unavailable: " + error.GetType().Name);
            return null;
        }
    }

    // SharedShades can see the native Geo change before our 250 ms equipment
    // sample. Never let that first wallet packet omit the changed cocoon.
    internal bool PrepareWallet(SharedShades wallet) {
        if (!wallet.CharacterEnabled || _loaded == Guid.Empty) return true;
        if (_playerData?.Invoke() is not { } pd || _corpseMoney?.GetValue(pd) is not int pool ||
            pool == _lastPool) return true;
        if (CaptureCharacter() is not { } record) return false;
        wallet.QueueCharacter(record);
        _lastPool = pool;
        return true;
    }

    private object _mod;
    private MethodInfo _loadLocal, _saveLocal;
    private Guid _loaded;
    private bool _readFailed;

    private void RestoreCharacter() {
        var id = CampaignFiles.CharacterCampaign;
        if (id == Guid.Empty || _readFailed || id == _loaded || _loadLocal == null || !_actor()) return;
        // OnLoadLocal can immediately switch heroes. Let native Bench Control
        // finish the Knight's respawn and get-up before replacing its actor.
        if (!IsHornet && (PlayerData.instance.atBench || !HeroController.instance ||
            HeroController.instance.controlReqlinquished)) return;
        try {
            var path = CampaignFiles.CharacterFile(id, CampaignFiles.Hosting);
            var personal = CharacterRecord.Read(CampaignFiles.CharacterBootstrap);
            if (personal != null || File.Exists(path)) {
                // Use this installation's own defaults for upstream-only nested containers.
                var envelope = JObject.FromObject(_saveLocal.Invoke(_mod, null));
                if (File.Exists(path)) {
                    if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException();
                    envelope = JObject.Parse(File.ReadAllText(path));
                }
                if ((int?)envelope["Version"] != 1 || envelope["PlayerData"]?.Type != JTokenType.String)
                    throw new InvalidDataException();
                var pd = JObject.Parse((string)envelope["PlayerData"]);
                if (personal != null) {
                    envelope["HornetActive"] = personal["active"];
                    personal.Remove("active");
                    pd.Remove("HeroCorpseScene");
                    foreach (var pair in personal) pd[pair.Key] = pair.Value;
                }
                // The upstream single-player restore can promote the Knight's max masks.
                // In co-op the committed personal record alone owns that progression.
                pd["maxHealthBase"] = PlayerData.instance.maxHealthBase;
                // DeathModule calls GameManager.PlayerDead (which saves) BEFORE
                // Revive. On a cold login the second half of that coroutine is gone.
                // Only follow the native Knight's completed, living respawn. Do not
                // clear a spectator restriction or convert any cocoon back into Geo.
                if ((int?)pd["health"] == 0) {
                    var knight = HeroController.instance;
                    if (!knight || knight.cState.dead || knight.controlReqlinquished ||
                        PlayerData.instance.health <= 0 || Ui.SessionMenu.Spectator?.ShowingSpectatorControls == true) return;
                    pd["health"] = System.Math.Min(PlayerData.instance.health, PlayerData.instance.maxHealthBase);
                }
                pd["atBench"] = PlayerData.instance.atBench;
                envelope["PlayerData"] = pd.ToString(Formatting.None);
                var data = envelope.ToObject(_saveLocal.ReturnType);
                _loadLocal.Invoke(_mod, new[] { data });
                var room = (string)pd["HeroCorpseScene"];
                if (personal != null) {
                    var applied = JObject.FromObject(_saveLocal.Invoke(_mod, null));
                    var check = JObject.Parse((string)applied["PlayerData"]);
                    if ((int?)check["HeroCorpseMoneyPool"] != (int?)pd["HeroCorpseMoneyPool"] ||
                        (string)check["HeroCorpseScene"] != room ||
                        (bool)applied["HornetActive"] != (bool)envelope["HornetActive"])
                        throw new InvalidDataException();
                }
                RestoreCocoon(room);
            }
            _loaded = id;
            ProtectMovement();
            _refreshProgress = true;
        } catch (Exception e) when (e is not OutOfMemoryException) {
            // Never replace a failed restore with the fresh actor's defaults.
            _readFailed = true;
            Logging.Logger.Warn("Local character load failed: " + e.GetType().Name);
        }
    }

    // The sceneLoaded callback precedes HornetSpawner.OnEnteredScene. Reuse
    // DeathModule's own spawn once if the first room contains the lost cocoon.
    private void RestoreCocoon(string room) {
        if (string.IsNullOrEmpty(room)) return;
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        if (room != scene.name || Array.Exists(scene.GetRootGameObjects(),
            o => o.name == "Hornet Cocoon Corpse(Clone)")) return;
        var spawn = _mod.GetType().Assembly.GetType("HornetInHallownest.Modules.DeathModule")?
            .GetMethod("SpawnCocoon", BindingFlags.Static | BindingFlags.NonPublic, null,
                new[] { typeof(Scene), typeof(LoadSceneMode) }, null);
        spawn?.Invoke(null, new object[] { scene, LoadSceneMode.Single });
    }

    internal void SaveCharacter(Guid id, bool host) {
        if (id == Guid.Empty || _loaded == Guid.Empty || _loaded != CampaignFiles.CharacterCampaign ||
            _readFailed || !_actor()) return;
        try {
            var data = _saveLocal.Invoke(_mod, null);
            if (data == null) return;
            if (_wallet?.CharacterEnabled == true || !host && CampaignFiles.CharacterBootstrap != null) {
                // Do not seed a future login from a guest file newer than the
                // last committed campaign. The old sidecar remains import-only.
                _wallet?.QueueCharacter(CharacterRecord.Pack(JObject.FromObject(data)));
                return;
            }
            var path = CampaignFiles.CharacterFile(id, host);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            SafeFile.Write(path, JsonConvert.SerializeObject(data));
        } catch (Exception e) when (e is not OutOfMemoryException) {
            Logging.Logger.Warn("Local character save failed: " + e.GetType().Name);
        }
    }

    private Func<object> _playerData;
    private FieldInfo _health, _maximum, _blue;
    private FieldInfo _bench;
    private bool _seated;

    // BenchModule mirrors the native atBench flag to the active actor. The
    // inactive Knight does not relinquish control when Hornet sits.
    internal static bool BenchControl(HeroController knight) => Body
        ? Current._playerData?.Invoke() is { } data && Current._bench?.GetValue(data) is true
        : knight.controlReqlinquished;

    // Hornet and the dormant Knight do not share their live health. Read the
    // active resource for the roster only, never rewrite either health pool.
    internal static (int Health, int Maximum, int Blue) Vitals(PlayerData pd) {
        var bridge = Current;
        if (Body && bridge._playerData?.Invoke() is { } data)
            return ((int)bridge._health.GetValue(data), (int)bridge._maximum.GetValue(data),
                (int)bridge._blue.GetValue(data));
        return (pd.health, pd.maxHealth, pd.healthBlue);
    }

    private bool _refreshProgress = true;
    internal void ProgressChanged() => _refreshProgress = true;

    private PlayableHero(Func<bool> active, Func<bool> dual, Func<GameObject> root, Func<Component> actor) {
        _active = active;
        _dual = dual;
        _root = root;
        _actor = actor;
    }

    internal static void Register(EntityManager entities) {
        Clear();
#if HK_UNITY6
        var mod = Modding.ModHooks.GetMod("HornetInHallownest", true);
        if (mod == null) return;
        var type = mod.GetType();
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        if (type.FullName != "HornetInHallownest.HornetInHallownest" ||
            type.GetField("TargetHkVersion", flags) is not { IsLiteral: true } target ||
            target.GetRawConstantValue() as string != "1.5.12620" ||
            type.GetField("initialized", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(mod) is not true ||
            type.Assembly.GetType("HornetInHallownest.Modules.Hkmp.HkmpModule") != null) {
            Logging.Logger.Warn("Character adapter inactive: incompatible or uninitialized HornetInHallownest");
            return;
        }
        Func<T> Read<T>(string owner, string property) {
            var get = type.Assembly.GetType("HornetInHallownest.Modules." + owner)?
                .GetProperty(property, flags)?.GetGetMethod(true);
            return get != null && typeof(T).IsAssignableFrom(get.ReturnType) ?
                (Func<T>) get.CreateDelegate(typeof(Func<T>)) : null;
        }
        var active = Read<bool>("HeroSwitch", "HornetActive");
        var dual = Read<bool>("HeroSwitch", "BothActive");
        var root = Read<GameObject>("HeroSwitch", "ActiveHeroGameObject");
        var actor = Read<Component>("HornetSpawner", "Hornet");
        if (active == null || dual == null || root == null || actor == null) {
            Logging.Logger.Warn("Character adapter inactive: missing hero accessors");
            return;
        }
        Current = new PlayableHero(active, dual, root, actor);
        Current._forwarded = type.Assembly.GetType("HornetInHallownest.Modules.HitBridgeModule")?
            .GetField("ForwardedHit", flags);
        Current.BindStatus(type.Assembly);
        Current.BindControls(type.Assembly);
        var save = type.GetMethod("OnSaveLocal", Type.EmptyTypes);
        if (save != null && save.ReturnType.FullName == "HornetInHallownest.Save.HornetSaveData") {
            Current._loadLocal = type.GetMethod("OnLoadLocal", new[] { save.ReturnType });
            Current._saveLocal = save;
            Current._mod = mod;
        }
        var press = type.Assembly.GetType("HornetInHallownest.Modules.HeroSwitch")?
            .GetMethod("PressSwitchBind", flags, null, Type.EmptyTypes, null);
        if (press != null && press.ReturnType == typeof(void))
            Current.BindSwitch(press, entities);
        var sync = type.Assembly.GetType("HornetInHallownest.Modules.PlayerDataSyncModule")?
            .GetMethod("SyncHkToSs", flags, null, Type.EmptyTypes, null);
        if (sync != null && sync.ReturnType == typeof(void))
            Current._sync = (Action) sync.CreateDelegate(typeof(Action));
#endif
    }

    internal static void Clear() {
        Current?._toolsWithoutL?.AddBinding(new InControl.KeyBindingSource(InControl.Key.L));
        Current?._tickHook?.Dispose();
        Current?._switchHook?.Dispose();
        Current?._inputHook?.Dispose();
        Current?._hurtHook?.Dispose();
        Current?._effects?.Dispose();
        Current = null;
    }

    internal static GameObject Body {
        get {
            var bridge = Current;
            if (bridge == null || !bridge._active() || bridge._dual()) return null;
            var root = bridge._root();
            return root && root.activeInHierarchy ? root : null;
        }
    }

    private bool Resolve() {
        var actor = _actor();
        if (!actor) return false;
        if (!_animator || _animator.gameObject != actor.gameObject) {
            _animator = actor.GetComponent<tk2dSpriteAnimator>();
            _effects?.Dispose();
            _effects = new VisitorEffect.Library(actor);
            var pd = actor.GetType().Assembly.GetType("PlayerData");
            _health = pd?.GetField("health");
            _maximum = pd?.GetField("maxHealth");
            _blue = pd?.GetField("healthBlue");
            _bench = pd?.GetField("atBench");
            _corpseMoney = pd?.GetField("HeroCorpseMoneyPool");
            var getter = pd?.GetProperty("instance", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
            if (_health?.FieldType == typeof(int) && _maximum?.FieldType == typeof(int) &&
                _blue?.FieldType == typeof(int) && getter != null && getter.ReturnType == pd)
                _playerData = (Func<object>)getter.CreateDelegate(typeof(Func<object>));
        }
        if (!_animator || !_animator.Library || _animator.Library.clips == null) return false;
        if (_library != _animator.Library) {
            _library = _animator.Library;
            _signature = 2166136261u;
            foreach (var clip in _library.clips) {
                if (clip?.name != null)
                    foreach (var c in clip.name) _signature = unchecked((_signature ^ c) * 16777619u);
                _signature = unchecked(_signature * 16777619u);
            }
        }
        return true;
    }

    internal void Publish(ClientUpdateManager network, uint visit, SharedShades wallet) {
        RestoreCharacter();
        bool active = Body;
        // A campaign bootstrap or a batched match can bypass the API's individual setters.
        // Let the installed mod apply its own mappings once its actor is ready.
        if (_refreshProgress && _sync != null && _actor()) {
            _refreshProgress = false;
            try { _sync(); }
            catch (Exception error) when (error is not OutOfMemoryException) {
                Logging.Logger.Warn("Character sync unavailable: " + error.GetType().Name);
                _sync = null;
            }
        }
        _wallet = wallet;
        if (wallet.CharacterEnabled && _loaded != Guid.Empty &&
            visit != 0 && (_lastActive != active || Time.unscaledTime >= _nextCheckpoint)) {
            _nextCheckpoint = Time.unscaledTime + .25f;
            var pd = _playerData?.Invoke();
            var pool = pd != null && _corpseMoney?.GetValue(pd) is int value ? value : 0;
            var dead = pd != null && _health?.GetValue(pd) is 0;
            if (pool != _lastPool || _lastActive != active || _lastDead && !dead || _checkpointVisit != visit) {
                if (_checkpointVisit != visit) _tags.Clear();
                _checkpointVisit = visit;
                _lastPool = pool;
                _lastActive = active;
                SaveCharacter(_loaded, CampaignFiles.Hosting);
            }
            _lastDead = dead;
        }
        if (!active) {
            if (_published) {
                network.UpdatePlayerAnimation(Clip.VisitorPose, 0, Pack(visit, 0, ushort.MaxValue));
                network.UpdatePlayerAnimation(Clip.Idle);
            }
            _sent = null;
            _published = false;
            _seated = false;
            return;
        }
        if (visit == 0 || !Resolve()) return;
        // VisitorPose is cosmetic and never sets ServerPlayerData.AnimationId.
        // Publish the existing bench edges so the server can check and revoke offers.
        var seated = PlayerData.instance.atBench && BenchControl(HeroController.instance);
        if (seated != _seated) {
            network.UpdatePlayerAnimation(seated ? Clip.Sit : Clip.Idle);
            _seated = seated;
            _sent = null;
        }
        if (Time.unscaledTime >= _nextSample) {
            _nextSample = Time.unscaledTime + .04f;
            _effects.Publish(network, visit, _signature);
        }
        var clip = _animator.CurrentClip;
        if (clip == null || clip == _sent && Time.unscaledTime < _refresh) return;
        int index = Array.IndexOf(_library.clips, clip);
        if (index is < 0 or >= ushort.MaxValue) return;
        _refresh = Time.unscaledTime + .5f;
        _sent = clip;
        _published = true;
        network.UpdatePlayerAnimation(Clip.VisitorPose, Mathf.Clamp(_animator.CurrentFrame, 0, 255),
            Pack(visit, _signature, index));
    }

    // Use the existing non-combat animation envelope. No session decisions or
    // attack authority depend on this optional entry. Old viewers keep their Knight.
    internal static bool[] Pack(uint visit, uint signature, int index) => Encode(visit, signature, index, 80);

    internal static bool[] Encode(uint visit, uint signature, int index, int length) {
        var bits = new bool[length];
        for (int i = 0; i < 32; i++) {
            bits[i] = (visit & (1u << i)) != 0;
            bits[32 + i] = (signature & (1u << i)) != 0;
        }
        for (int i = 0; i < 16; i++) bits[64 + i] = (index & (1 << i)) != 0;
        return bits;
    }

    internal static int ClipIndex(bool[] bits, uint visit, uint signature) {
        if (bits?.Length != 80) return -1;
        return Decode(bits, visit, signature);
    }

    internal static int Decode(bool[] bits, uint visit, uint signature) {
        if (bits == null || bits.Length < 80 || !KnightFlinch.SameVisit(bits, visit)) return -1;
        for (int i = 0; i < 32; i++)
            if (bits[32 + i] != ((signature & (1u << i)) != 0)) return -1;
        int index = 0;
        for (int i = 0; i < 16; i++) if (bits[64 + i]) index |= 1 << i;
        return index;
    }

    internal static void Show(ClientPlayerData player, bool[] bits, int frame) {
        if (player == null || !player.LiveBody || bits == null || bits.Length < 80 ||
            !KnightFlinch.SameVisit(bits, player.RoomVisit)) return;
        if (bits.Length != 80) {
            if (Current != null) VisitorEffect.Render(player, bits, Current._signature, Current._effects);
            return;
        }
        if (ClipIndex(bits, player.RoomVisit, 0) == ushort.MaxValue) {
            player.PresentVisitor(false);
            return;
        }
        var local = Current;
        var index = local != null && local.Resolve() ? ClipIndex(bits, player.RoomVisit, local._signature) : -1;
        var supported = index >= 0 && index < local._library.clips.Length;
        player.PresentVisitor(true, supported);
        if (!supported) return;
        var clip = local._library.clips[index];
        if (clip?.frames == null || frame < 0 || frame >= clip.frames.Length ||
            !player.PlayerObject.TryGetComponent<tk2dSpriteAnimator>(out var receiver)) return;
        // Do not replace the Knight's library or touch collision, materials or damage.
        if (receiver.CurrentClip != clip) receiver.PlayFromFrame(clip, frame);
    }
}
