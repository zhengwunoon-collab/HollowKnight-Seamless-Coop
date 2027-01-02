using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Hkmp.Api.Client;
using Hkmp.Api.Client.Networking;
using Hkmp.Networking.Packet.Data;
using Hkmp.Support;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Hkmp.Game.Client.Entity;

// This is a camera subscription. No room join, native scene load or simulation
// component is created for the subject. Only draw calls use the second origin.
internal sealed class ObservationClient : ClientAddon {
    protected override string Name => "Seamless.View";
    protected override string Version => "9";
    public override bool NeedsNetwork => true;
    internal static ObservationClient Instance { get; private set; }
    private IClientAddonNetworkSender<ObservationId> _sender;
    internal readonly Skin.Cloaks Cloaks;
    private byte[] _palette;
    private int _announced = -1;
    private bool? _installed;

    internal readonly PartnerTools Partners;

    internal ObservationClient(Settings.ModSettings settings) {
        Cloaks = new Skin.Cloaks(settings);
        Partners = new PartnerTools(settings, Send);
        KnightCombat.Instance.Bind(packet => {
            if (Negotiated && ClientApi.NetClient.IsConnected) _sender.SendCollectionData(ObservationId.Combat, packet);
        }, () => ClientApi.ClientManager.Username);
    }

    private Observation _latest;
    private ClientPlayerData _target;
    private uint _serial, _sequence, _received;
    private float _last, _next, _renew;
    private long _requested;
    private string _sent;
    private const float PoseInterval = .066f;

    public override void Initialize(IClientApi api) {
        var receive = api.NetClient.GetNetworkReceiver<ObservationId>(this,
            kind => kind >= ObservationId.Vitals ? new PacketDataCollection<Observation>() : new Observation());
        receive.RegisterPacketHandler<Observation>(ObservationId.Combat, KnightCombat.Instance.Receive);
        receive.RegisterPacketHandler<Observation>(ObservationId.Request, _ =>
            System.Threading.Interlocked.Exchange(ref _requested, Stopwatch.GetTimestamp() + Stopwatch.Frequency));
        receive.RegisterPacketHandler<Observation>(ObservationId.Frame, frame =>
            System.Threading.Interlocked.Exchange(ref _latest, frame));
        receive.RegisterPacketHandler<Observation>(ObservationId.Cloak, packet =>
            System.Threading.Interlocked.Exchange(ref _palette, packet.Data));
        receive.RegisterPacketHandler<Observation>(ObservationId.Outfit, packet => Cloaks.Outfits.Table(packet.Data));
        receive.RegisterPacketHandler<Observation>(ObservationId.Ask, Cloaks.Outfits.Ask);
        receive.RegisterPacketHandler<Observation>(ObservationId.Piece, Cloaks.Outfits.Reply);
        foreach (var kind in new[] { ObservationId.Vitals, ObservationId.Pins, ObservationId.Quick, ObservationId.Dialogue, ObservationId.Companions, ObservationId.Gate, ObservationId.Hazards })
            receive.RegisterPacketHandler<Observation>(kind, packet => Partners.Receive(kind, packet));
        _sender = api.NetClient.GetNetworkSender<ObservationId>(this);
        api.ClientManager.DisconnectEvent += () => {
            System.Threading.Interlocked.Exchange(ref _requested, 0);
            _latest = null;
            _announced = -1;
            _palette = null;
            ClearSources();
            Cloaks.Reset();
            Partners.Clear();
            KnightCombat.Instance.Detach();
        };
        Instance = this;
    }

    internal bool Negotiated => Id.HasValue;
    internal bool Available => Negotiated && ClientApi.NetClient.IsConnected && (_installed ??= File.Exists(IndexPath));
    private void Send(ObservationId id, Observation packet) {
        if (Id.HasValue && ClientApi.NetClient.IsConnected) _sender.SendSingleData(id, packet);
    }

    private void ClearSources() {
        _actors = Array.Empty<tk2dBaseSprite>();
        _movingRoots = Array.Empty<Rigidbody2D>();
        _shots.Clear();
        _sent = null;
        _slashes = null;
        _halo = null;
    }

    internal void Publish(IEnumerable<ClientPlayerData> players, EntityManager manager) {
        if (!Id.HasValue || !ClientApi.NetClient.IsConnected || manager.LocalVisit == 0) return;
        var palette = System.Threading.Interlocked.Exchange(ref _palette, null);
        if (palette != null) Cloaks.Receive(palette);
        if (_announced != Cloaks.Local) {
            _announced = Cloaks.Local;
            Send(ObservationId.Cloak, new Observation { Reliable = true, Data = new[] { Cloaks.Local } });
        }
        Cloaks.Outfits.Update(Send, ClientApi.ClientManager is ClientManager { SkinsAllowed: true });
        Cloaks.Update(players);
        Partners.Update(players, manager);
        if (Negotiated) KnightCombat.Instance.Tick(players, manager);
        if (Stopwatch.GetTimestamp() >= System.Threading.Interlocked.Read(ref _requested)) {
            if (_sent != null) ClearSources();
            return;
        }
        var now = Time.realtimeSinceStartup;
        if (now < _next) return;
        _next = now + PoseInterval;
        var gm = global::GameManager.instance;
        var hero = HeroController.instance;
        if (!hero || !gm || gm.IsInSceneTransition || !GameCameras.instance || !GameCameras.instance.mainCamera) return;
        SendPose(hero);
    }

    internal void Stop() {
        if (_target == null) return;
        Send(ObservationId.Request, new Observation());
        _target = null;
        _latest = null;
        _index = null;
        if (_view) {
            _view.enabled = false;
            Object.Destroy(_view.gameObject);
        }
        _view = null;
        if (_showing != null && _showing.Root) _showing.Root.SetActive(false);
        _showing = null;
        Release();
    }

    internal enum ViewStatus { Waiting, Live, Lost, Unsupported }

    internal ViewStatus Present(ClientPlayerData target, HeroController hero) {
        var now = Time.realtimeSinceStartup;
        if (_target != target) {
            if (++_serial == 0) _serial++;
            _target = target;
            _received = 0;
            _last = now;
            _renew = 0;
            if (_showing != null) _showing.Root.SetActive(false);
            _showing = null;
            if (_view) _view.enabled = false;
            if (_loading != null) Release();
        }
        if (now >= _renew) {
            Send(ObservationId.Request, new Observation { Peer = target.Id, Token = _serial });
            _renew = now + .35f;
        }
        if (now - _last > 8) return ViewStatus.Lost;
        if (now - _last > .5f && _showing != null) {
            _showing.Root.SetActive(false);
            _showing = null;
            _view.enabled = false;
        }
        var update = System.Threading.Interlocked.Exchange(ref _latest, null);
        byte[] data = null;
        if (update != null && update.Peer == target.Id && update.Token == _serial && update.Sequence > _received) {
            _received = update.Sequence;
            _last = now;
            data = update.Data;
            if (data.Length == 2) return ViewStatus.Lost;
            if (data.Length < 51) return ViewStatus.Unsupported;
        }
        try {
            if ((data != null || _loading != null) && !Render(data ?? _frame, hero, now))
                return ViewStatus.Unsupported;
            if (_showing == null) return ViewStatus.Waiting;
            AdvanceView(now);
            return ViewStatus.Live;
        } catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException) {
            Logger.Warn("Observation view unavailable: " + e.GetType().Name);
            return ViewStatus.Unsupported;
        }
    }

    // Same roots as Modding.ModLoader. Asset offsets belong to this installation.
    private static string DataRoot => Application.platform == RuntimePlatform.OSXPlayer
        ? Path.Combine(Application.dataPath, "Resources", "Data") : Application.dataPath;
    private static string IndexPath => Path.Combine(DataRoot, "Managed", ViewIndex.FileName);
    private Dictionary<string, (long Offset, int Size)> _index;

    private BinaryReader Open(string name) {
        using var file = new BinaryReader(File.OpenRead(IndexPath));
        _index ??= ViewIndex.Read(file);
        if (!_index.TryGetValue(name, out var range)) return null;
        file.BaseStream.Position = range.Offset;
        return new BinaryReader(new MemoryStream(file.ReadBytes(range.Size)));
    }

    // Transport carries the installed build ordinal. Paths always come from
    // the local build settings. Only explicitly prepared rooms can render.
    private static string Local => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
    private static readonly Vector3 Offset = Vector3.right * 4096;
    private sealed class SceneArt {
        internal GameObject Root;
        internal Transform Focus;
        internal MeshFilter Knight, Slash;
        internal SpriteRenderer Shadow, Glow, Halo;
        internal Color? LampColor;
        internal readonly MeshFilter[] Actors = new MeshFilter[5];
        internal readonly Dictionary<uint, List<(Transform,Vector2)>> Motion = new();
    }
    private readonly Dictionary<string,SceneArt> _cache = new();
    private SceneArt _showing;
    private Camera _view;
    private float _sampleAt, _span;
    private Vector3 _knightDelta, _cameraDelta, _cameraGoal;

    // The pose stream is ~15 Hz. Move the read-only Knight, its effects and
    // the camera on one clock. Never project past the last received pose.
    private void AdvanceView(float now) {
        var remaining = _span > 0 ? 1f - Mathf.Clamp01((now - _sampleAt) / _span) : 0f;
        _showing.Focus.localPosition = _knightDelta * remaining;
        _view.transform.position = _cameraGoal + _cameraDelta * remaining;
    }

    // Only the subscribed Knight has a live identity in reconstructed scenery.
    internal bool RemoteView => _target != null;
    internal Transform Presented(ClientPlayerData peer, out Camera camera) {
        camera = _view;
        return peer == _target && camera && camera.enabled && _showing != null && _showing.Knight
            ? _showing.Knight.transform : null;
    }

    private tk2dBaseSprite[] _slashes;
    private SpriteRenderer _halo;

    private static MeshFilter Part(GameObject root, string name) {
        var go = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer));
        go.transform.SetParent(root.transform, false);
        go.layer = 30;
        return go.GetComponent<MeshFilter>();
    }
    // No game scene is instantiated. The private installation cache contains
    // only numeric mesh data. Texture bytes are read from this installation.

    private readonly Dictionary<(int,long), Material> _atlas = new();
    private readonly List<UnityEngine.Object> _owned = new();
    // RGBA32 is stored per pixel. Only the block-compressed formats need a 4x4 minimum.
    private static bool ValidAtlas(int format, int width, int height, int size) {
        var minimum = format == 4 ? 1 : 4;
        return format is 4 or 12 or 25 && width >= minimum && width <= 4096 && height >= minimum &&
               height <= 4096 && size == width * height * (format == 4 ? 4 : 1);
    }

    private Material Sheet(BinaryReader input, bool optionalPose = false) {
        int file = input.ReadInt32(), format = input.ReadInt32();
        long offset = input.ReadInt64();
        int size = input.ReadInt32(), width = input.ReadInt32(), height = input.ReadInt32();
        if (_atlas.TryGetValue((file, offset), out var existing)) return existing;
        var path = file == -1 ? "resources.assets.resS" : $"sharedassets{file}.assets.resS";
        using var game = new BinaryReader(File.OpenRead(Path.Combine(DataRoot, path)));
        if (!ValidAtlas(format, width, height, size)) {
            // Some optional pose sheets in existing indexes exceed the allocation budget.
            if (optionalPose && (width > 4096 || height > 4096)) return null;
            throw new InvalidDataException();
        }
        if (offset < 0 || offset > game.BaseStream.Length - size) throw new InvalidDataException();
        game.BaseStream.Position = offset;
        var texture = new Texture2D(width, height, format == 4 ? TextureFormat.RGBA32 :
            format == 12 ? TextureFormat.DXT5 : TextureFormat.BC7, false);
        _owned.Add(texture);
        texture.LoadRawTextureData(game.ReadBytes(size));
        texture.Apply(false, true);
        var mat = new Material(Shader.Find("Sprites/Default")) { mainTexture = texture };
        _owned.Add(mat);
        _atlas.Add((file, offset), mat);
        return mat;
    }

    private static Mesh MeshFrom(BinaryReader input, Matrix4x4 matrix, Color color) {
        int n = input.ReadInt32(), m = input.ReadInt32();
        if (n is < 0 or > 4096 || m is < 0 or > 24576 || m % 3 != 0) throw new InvalidDataException();
        var positions = new Vector3[n];
        var uv = new Vector2[n];
        var indices = new int[m];
        for (var j = 0; j < n; j++) {
            positions[j] = matrix.MultiplyPoint3x4(new Vector3(input.ReadSingle(), input.ReadSingle(), 0));
            uv[j] = new Vector2(input.ReadSingle(), input.ReadSingle());
        }
        for (var j = 0; j < m; j++) {
            indices[j] = input.ReadUInt16();
            if (indices[j] >= n) throw new InvalidDataException();
        }
        if (n < 3 || m < 3) return null;
        var mesh = new Mesh { vertices = positions, uv = uv, colors = Enumerable.Repeat(color, n).ToArray(), triangles = indices };
        mesh.UploadMeshData(true);
        return mesh;
    }

    private static uint Key(string name) {
        uint hash = 2166136261;
        foreach (char c in name) hash = unchecked((hash ^ c) * 16777619);
        return hash;
    }

    private readonly Dictionary<uint,(Mesh[] Frames, Material Material)> _poses = new();
    private bool Actor(BinaryReader reader, MeshFilter dst) {
        var key = reader.ReadUInt32();
        int frame = Pose(reader, dst);
        if (!_poses.TryGetValue(key, out var art)) {
            if (_poses.Count >= 32) { dst.gameObject.SetActive(false); return false; }
            using var input = Open($"{key}.pose");
            if (input != null && Sheet(input, optionalPose: true) is { } mat) {
                int count = input.ReadInt32();
                if (count is < 1 or > 4096) throw new InvalidDataException();
                var frames = new Mesh[count];
                for (int i = 0; i < count; i++) {
                    frames[i] = MeshFrom(input, Matrix4x4.identity, Color.white);
                    if (frames[i]) _owned.Add(frames[i]);
                }
                art = (frames,mat);
            }
            _poses[key] = art;
        }
        var visible = art.Frames != null && frame < art.Frames.Length && art.Frames[frame];
        dst.gameObject.SetActive(visible);
        if (!visible) return false;
        if (dst.sharedMesh == art.Frames[frame]) return false;
        dst.sharedMesh = art.Frames[frame];
        var renderer = dst.GetComponent<MeshRenderer>();
        renderer.sharedMaterial = art.Material;
        renderer.sortingOrder = 70;
        return true;
    }

    private IEnumerator<bool> _loading;
    private string _pending;
    private byte[] _frame;

    // Pump one slice per real frame, independently of the pose packet rate.
    private IEnumerable<bool> Prepare(string room) {
        if (_cache.Count == 2) {
            if (_showing != null) _showing.Root.SetActive(false);
            _showing = null;
            FreeArt();
            yield return true;
        }
        using var input = Open(room + ".view") ?? throw new InvalidDataException();
        using var game = new BinaryReader(File.OpenRead(Path.Combine(DataRoot, "resources.assets.resS")));
        if (input.ReadUInt32() != 0x4232324d || input.ReadInt64() != game.BaseStream.Length)
            throw new InvalidDataException("Mismatched local art index");
        var count = input.ReadInt32();
        var pieces = input.ReadInt32();
        if (count is < 1 or > 64 || pieces is < 1 or > 4096) throw new InvalidDataException();
        var sheets = new Material[count];
        var slice = Stopwatch.StartNew();
        for (var i = 0; i < count; i++) {
            sheets[i] = Sheet(input);
            if (slice.Elapsed.TotalMilliseconds >= 2) {
                yield return true;
                slice.Restart();
            }
        }
        var art = new SceneArt { Root = new GameObject(room) };
        _cache.Add(room, art);
        art.Root.SetActive(false);
        art.Root.transform.position = Offset;
        Vector3 Vector() => new(input.ReadSingle(), input.ReadSingle(), input.ReadSingle());
        for (var i = 0; i < pieces; i++) {
            var key = input.ReadUInt32();
            var origin = new Vector2(input.ReadSingle(), input.ReadSingle());
            var mat = sheets[input.ReadInt32()];
            int order = input.ReadInt32();
            var color = new Color(input.ReadSingle(), input.ReadSingle(), input.ReadSingle(), input.ReadSingle());
            int depth = input.ReadInt32();
            if (depth is < 1 or > 32) throw new InvalidDataException();
            var matrix = Matrix4x4.identity;
            while (depth-- > 0)
                matrix *= Matrix4x4.TRS(Vector(), new Quaternion(input.ReadSingle(), input.ReadSingle(),
                    input.ReadSingle(), input.ReadSingle()), Vector());
            var mesh = MeshFrom(input, matrix, color);
            if (!mesh) continue;
            _owned.Add(mesh);
            var dst = Part(art.Root, "Art");
            if (key != 0) {
                if (!art.Motion.TryGetValue(key, out var parts)) art.Motion[key] = parts = new();
                parts.Add((dst.transform,origin));
            }
            dst.sharedMesh = mesh;
            var renderer = dst.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = mat;
            renderer.sortingOrder = order;
            if (slice.Elapsed.TotalMilliseconds >= 2) {
                yield return true;
                slice.Restart();
            }
        }
        // The original cache ends at the last mesh. Current installations
        // also carry this room's authored SceneManager.heroLightColor.
        if (input.BaseStream.Length - input.BaseStream.Position == 16)
            art.LampColor = new Color(Scalar(input), Scalar(input), Scalar(input), Scalar(input));
        var focus = new GameObject("View focus") { layer = 30 };
        art.Focus = focus.transform;
        art.Focus.SetParent(art.Root.transform, false);
        art.Knight = Part(focus, "Knight view");
        for (int i=0; i<art.Actors.Length; i++) art.Actors[i] = Part(art.Root, "Actor view");
        SpriteRenderer Light(string name) {
            var go = new GameObject(name, typeof(SpriteRenderer)) { layer = 30 };
            go.transform.SetParent(art.Focus, false);
            var renderer = go.GetComponent<SpriteRenderer>();
            renderer.enabled = false;
            return renderer;
        }
        art.Shadow = Light("Native vignette");
        art.Shadow.sortingOrder = 90;
        art.Glow = Light("Knight light");
        art.Halo = Light("Knight halo");
        art.Slash = Part(focus, "Nail view");
    }

    private void Release() {
        _loading?.Dispose();
        _loading = null;
        _pending = null;
        _frame = null;
        FreeArt();
    }

    private void FreeArt() {
        _showing = null;
        foreach (var art in _cache.Values) {
            foreach (var part in new[] { art.Knight, art.Slash })
                if (part && part.sharedMesh) Object.Destroy(part.sharedMesh);
            Object.Destroy(art.Root);
        }
        foreach (var resource in _owned) Object.Destroy(resource);
        _cache.Clear();
        _atlas.Clear();
        _poses.Clear();
        _owned.Clear();
    }

    private static bool ValidPose(int frame, float x, float y, float sx, float sy, float angle) =>
        frame is >= 0 and <= ushort.MaxValue && InRange(x) && InRange(y) && InRange(sx) && InRange(sy) && InRange(angle);

    private static bool Write(BinaryWriter writer, tk2dBaseSprite sprite, bool actor = false) {
        var t = sprite.transform;
        var position = t.position;
        // tk2dBaseSprite.SetPositions applies its own signed scale (including
        // FlipX/Y) to the vertices. The local index only stores the raw mesh.
        var scale = Vector3.Scale(t.lossyScale, sprite.scale);
        var angle = t.eulerAngles.z;
        if (!ValidPose(sprite.spriteId, position.x, position.y, scale.x, scale.y, angle)) return false;
        if (actor) {
            var collection = sprite.Collection.spriteCollectionName;
            if (string.IsNullOrEmpty(collection)) return false;
            writer.Write(Key(collection));
        }
        writer.Write((ushort)sprite.spriteId);
        writer.Write(position.x);
        writer.Write(position.y);
        writer.Write(scale.x);
        writer.Write(scale.y);
        writer.Write(angle);
        return true;
    }

    // A pooled projectile can begin and end between two actor scans. Reuse
    // the existing spawn hook only while another room watches this one.
    private readonly HashSet<tk2dBaseSprite> _shots = new();
    internal void TrackShot(GameObject shot) {
        if (_sent != null && shot && shot.TryGetComponent<DamageHero>(out _) &&
            !shot.GetComponent<HealthManager>() && shot.TryGetComponent<tk2dBaseSprite>(out var sprite))
            _shots.Add(sprite);
    }

    private Rigidbody2D[] _movingRoots = Array.Empty<Rigidbody2D>();
    private tk2dBaseSprite[] _actors = Array.Empty<tk2dBaseSprite>();
    private float _scanAt;
    private static T[] Find<T>() where T : Object {
#if HK_UNITY6
        return Object.FindObjectsByType<T>(FindObjectsSortMode.None);
#else
        return Object.FindObjectsOfType<T>();
#endif
    }

    private void SendPose(HeroController hero) {
        var room = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;
        if (room < 0 || hero.cState.dead) {
            Send(ObservationId.Frame, new Observation { Data = new byte[2], Sequence = ++_sequence });
            return;
        }
        var sprite = hero.GetComponent<tk2dBaseSprite>();
        if (!sprite || !sprite.Collection) return;
        if (_sent != Local || Time.realtimeSinceStartup >= _scanAt) {
            _sent = Local;
            _scanAt = Time.realtimeSinceStartup + 1;
            var scenery = Find<FlipPlatform>()
                .Where(f => f.gameObject.scene.name == Local)
                .OrderBy(f => (f.transform.position - hero.transform.position).sqrMagnitude)
                .Take(3).Select(f => f.transform.Find("Sprite")?.GetComponent<tk2dBaseSprite>())
                .Where(s => s && s.Collection);
            _actors = scenery.Concat(Find<HealthManager>()
                .Where(h => h.gameObject.scene.name == Local || h.gameObject.scene.name == Local + "_boss")
                .Select(h => h.GetComponent<tk2dBaseSprite>()).Where(s => s && s.Collection)
                .OrderByDescending(s => s.GetComponent<HealthManager>().hp)
                .ThenBy(s => (s.transform.position-hero.transform.position).sqrMagnitude)).ToArray();
            // Reuse the platform scan for in-flight shots at subscription and
            // retire stale pooled references on the same bounded scan interval.
            var bodies = Find<Rigidbody2D>();
            _shots.Clear();
            foreach (var body in bodies) TrackShot(body.gameObject);
            _movingRoots = bodies
                .Where(b => b.gameObject.scene.name == Local && !b.transform.parent && !b.GetComponent<HealthManager>() &&
                    b.GetComponentInChildren<SpriteRenderer>() && b.GetComponent<PlayMakerFSM>())
                .OrderBy(b => (b.transform.position-hero.transform.position).sqrMagnitude).Take(3).ToArray();
        }
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        writer.Write(checked((ushort)room));
        if (!Write(writer, sprite)) return;
        var camera = GameCameras.instance.mainCamera;
        var position = camera.transform.position;
        writer.Write(position.x); writer.Write(position.y); writer.Write(position.z);
        // HKMultiplayerMOD PartnerDarkness.Update (MIT). Sample the native
        // vignette without hiding or mutating the observer's real lighting.
        var vignette = hero.vignette;
        var lit = vignette && vignette.enabled && vignette.gameObject.activeInHierarchy && vignette.sprite;
        writer.Write(lit ? vignette.color.a : 0f);
        writer.Write(lit ? vignette.transform.lossyScale.x : 0f);
        writer.Write(lit ? vignette.transform.lossyScale.y : 0f);
        // Never displace a visible encounter actor with a shot. Use the same
        // five v9 pose slots and omit invalid or recycled objects altogether.
        var countAt = (int)ms.Position;
        writer.Write((byte)0);
        byte count = 0;
        foreach (var s in _actors.Concat(_shots)) {
            if (!s || !s.gameObject.activeInHierarchy || !s.Collection || !s.TryGetComponent<Renderer>(out var renderer) ||
                !renderer.enabled || !renderer.isVisible || s.transform.position.x <= -1) continue;
            if (Write(writer, s, true) && ++count == 5) break;
        }
        ms.GetBuffer()[countAt] = count;
        var moving = _movingRoots.Where(b => b).ToArray();
        writer.Write((byte)moving.Length);
        foreach (var b in moving) {
            writer.Write(Key(b.name.Replace("(Clone)", "")));
            writer.Write(b.transform.position.x); writer.Write(b.transform.position.y);
        }
        var blades = Blades(hero);
        int slot = Array.FindIndex(blades, blade => blade && blade.gameObject.activeInHierarchy &&
            blade.GetComponent<Renderer>() && blade.GetComponent<Renderer>().enabled);
        writer.Write((byte)(slot + 1));
        if (slot >= 0 && !Write(writer, blades[slot])) return;
        Send(ObservationId.Frame, new Observation { Data = ms.ToArray(), Sequence = ++_sequence });
    }
    private tk2dBaseSprite[] Blades(HeroController hero) {
        if (_slashes == null || _slashes.Any(s => !s)) {
            _slashes = hero.GetComponentsInChildren<tk2dBaseSprite>(true)
                .Where(s => s.name.IndexOf("slash", StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(s => s.name, StringComparer.Ordinal).ToArray();
        }
        return _slashes;
    }

    private static int Pose(BinaryReader reader, MeshFilter mesh) {
        int id = reader.ReadUInt16();
        var t = mesh.transform;
        t.localPosition = new Vector3(Scalar(reader),Scalar(reader),-.5f);
        t.localScale = new Vector3(Scalar(reader),Scalar(reader),1f);
        t.localRotation = Quaternion.Euler(0,0,Scalar(reader));
        return id;
    }

    private static bool Read(BinaryReader reader, MeshFilter mesh, tk2dSpriteCollectionData collection) {
        int id = Pose(reader, mesh);
        if (!collection || id >= collection.spriteDefinitions.Length) throw new InvalidDataException();
        if (!mesh.sharedMesh) mesh.sharedMesh = new Mesh();
        var m = mesh.sharedMesh;
        if (m.name == id.ToString()) return false;
        var d = collection.spriteDefinitions[id];
        m.name = id.ToString();
        m.Clear();
        m.vertices = d.positions;
        m.uv = d.uvs;
        m.triangles = d.indices;
        m.colors = Enumerable.Repeat(Color.white, m.vertexCount).ToArray();
        m.RecalculateBounds();
        var r = mesh.GetComponent<MeshRenderer>();
        r.sharedMaterial = d.materialInst ? d.materialInst : d.material;
        r.sortingOrder = 80;
        return true;
    }

    private static bool InRange(float value) => value is >= -2048 and <= 2048;

    private static float Scalar(BinaryReader reader) {
        var value = reader.ReadSingle();
        if (!InRange(value)) throw new InvalidDataException();
        return value;
    }

    private bool Render(byte[] data, HeroController hero, float now) {
        using var reader = new BinaryReader(new MemoryStream(data));
        var route = reader.ReadUInt16();
        var room = route < UnityEngine.SceneManagement.SceneManager.sceneCountInBuildSettings
            ? Path.GetFileNameWithoutExtension(SceneUtility.GetScenePathByBuildIndex(route)) : null;
        if (string.IsNullOrEmpty(room) || room == Local) return false;

        if (_loading != null && _pending != room) {
            if (_view) _view.enabled = false;
            _showing = null;
            Release();
        }
        if (_loading != null || !_cache.ContainsKey(room)) {
            if (_loading == null) {
                if (_showing != null) _showing.Root.SetActive(false);
                _showing = null;
                if (_view) _view.enabled = false;
                _pending = room;
                _loading = Prepare(room).GetEnumerator();
            }
            _frame = data;
            if (_loading.MoveNext()) return true;
            _loading.Dispose();
            _loading = null;
            _frame = null;
        }
        var scene = _cache[room];
        var continuous = _showing == scene && now - _sampleAt < .2f;
        // Finish the previous segment up to this render instant. Starting
        // from last frame's position would repeat a frame on every arrival.
        if (continuous) AdvanceView(now);
        if (_showing != scene) {
            if (_showing != null) _showing.Root.SetActive(false);
            _showing = scene;
            if (!_view) {
                var go = new GameObject("View camera", typeof(Camera));
                _view = go.GetComponent<Camera>();
                _view.orthographic = false;
                _view.fieldOfView = GameCameras.instance.mainCamera.fieldOfView;
                _view.cullingMask = 1 << 30;
                _view.clearFlags = CameraClearFlags.SolidColor;
                _view.backgroundColor = new Color(.05f,.09f,.15f);
                _view.depth = GameCameras.instance.mainCamera.depth + .5f;
            }
            _view.enabled = true;
            scene.Root.SetActive(true);
            _pending = null;
        }
        var previous = scene.Knight.transform.localPosition + scene.Focus.localPosition;
        Read(reader, scene.Knight, hero.GetComponent<tk2dBaseSprite>().Collection);
        Cloaks.Observe(scene.Knight, _target.Id);
        var cameraPosition = new Vector3(Scalar(reader), Scalar(reader), Scalar(reader));
        var alpha = Scalar(reader);
        var scale = new Vector3(Scalar(reader), Scalar(reader), 1);
        // Mirror only the art of the native light. No Knight behaviours,
        // colliders, camera volumes or lighting controllers in the read-only view.
        var at = scene.Knight.transform.localPosition;
        if (!_halo) _halo = BossSpectator.Halo(hero);
        void Mirror(SpriteRenderer source, SpriteRenderer copy, Color? color) {
            copy.enabled = source && source.sprite && source.enabled && source.gameObject.activeInHierarchy;
            if (!copy.enabled) return;
            copy.sprite = source.sprite;
            copy.sharedMaterial = source.sharedMaterial;
            copy.color = color ?? source.color;
            copy.sortingLayerID = source.sortingLayerID;
            copy.sortingOrder = source.sortingOrder;
            copy.transform.localScale = source.transform.lossyScale;
            copy.transform.localPosition = at + source.transform.position - hero.transform.position;
        }
        Mirror(hero.heroLight, scene.Glow, scene.LampColor);
        Mirror(_halo, scene.Halo, null);
        scene.Shadow.enabled = alpha > 0 && hero.vignette && hero.vignette.sprite;
        if (scene.Shadow.enabled) {
            scene.Shadow.sprite = hero.vignette.sprite;
            scene.Shadow.color = new Color(0,0,0,alpha);
            scene.Shadow.transform.localScale = scale;
            scene.Shadow.transform.localPosition = at + hero.vignette.transform.position - hero.transform.position;
        }
        var count = reader.ReadByte();
        if (count > 5) return false;
        for (int i=0; i<scene.Actors.Length; i++) {
            if (i >= count) scene.Actors[i].gameObject.SetActive(false);
            else Actor(reader, scene.Actors[i]);
        }
        var roots = reader.ReadByte();
        if (roots > 3) return false;
        for (int i=0; i<roots; i++) {
            var key = reader.ReadUInt32();
            var pos = new Vector2(Scalar(reader), Scalar(reader));
            if (!scene.Motion.TryGetValue(key, out var parts)) continue;
            foreach (var (t,origin) in parts) {
                Vector3 delta = pos-origin;
                t.localPosition = delta;
            }
        }
        var slot = reader.ReadByte() - 1;
        var blades = Blades(hero);
        var slash = slot >= 0 && slot < blades.Length;
        scene.Slash.gameObject.SetActive(slash);
        if (slash) Read(reader, scene.Slash, blades[slot].Collection);
        _cameraGoal = Offset + cameraPosition;
        _cameraDelta = _view.transform.position - _cameraGoal;
        _knightDelta = previous - at;
        // Cut on a new subscription, a room change or a discontinuous jump.
        _span = continuous && _knightDelta.sqrMagnitude < 16f && _cameraDelta.sqrMagnitude < 16f
            ? Mathf.Clamp(now - _sampleAt, PoseInterval, .1f) : 0f;
        _sampleAt = now;
        return reader.BaseStream.Position == reader.BaseStream.Length;
    }
}
