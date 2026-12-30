using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using UnityEngine;

namespace Hkmp.Game.Client;

// Adapted from HornetEffects and EffectState in Hornet in Hallownest 0.8.0
// (Jakob Hellermann, MIT). A visual sample only. Never instantiate an attack
// prefab, a collider, a projectile controller, or anything from the sender.
internal sealed class VisitorEffect : MonoBehaviour {
    private const int Size = 176;
    // Keep the original seven slots for earlier rc.37 builds. Extended samples
    // identify local sprites by catalog fingerprint and include a bounded channel.
    private const int Extended = Size + 32;
    internal const int Channels = 8;

    internal sealed class Library : System.IDisposable {
        private readonly tk2dSprite[] _legacy;
        private readonly Dictionary<uint, tk2dSpriteCollectionData> _collections = new();
        private readonly tk2dSprite[] _shots = new tk2dSprite[Channels - 2];
        private readonly Transform _body;
        private readonly tk2dSprite[] _attacks;
        private readonly ILHook _enabled;
        private bool _loadedTools;

        internal Library(Component actor) {
            _body = actor.transform;
            _legacy = Find(actor.gameObject);
            var extra = new List<tk2dSprite>();
            foreach (var folder in new[] { "Attacks", "Special Attacks", "Bind Effects", "Tool Effects" }) {
                var root = _body.Find(folder);
                if (!root) continue;
                foreach (var sprite in root.GetComponentsInChildren<tk2dSprite>(true)) {
                    if (System.Array.IndexOf(_legacy, sprite) >= 0) continue;
                    extra.Add(sprite);
                    Remember(sprite.Collection);
                }
            }
            _attacks = extra.ToArray();
            foreach (var sprite in _legacy) if (sprite) Remember(sprite.Collection);
            // The HK1578 projection resolves children once. Tools in 1.5.12620
            // are also pooled roots, so track their actual native activation.
            var enable = actor.GetType().Assembly.GetType("DamageEnemies")?.GetMethod("OnEnable",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, System.Type.EmptyTypes, null);
            if (enable == null || enable.ReturnType != typeof(void)) return;
            try {
                _enabled = new ILHook(enable, il => {
                    var cursor = new ILCursor(il);
                    cursor.Emit(OpCodes.Ldarg_0);
                    cursor.EmitDelegate<System.Action<Component>>(Observe);
                });
            } catch (System.Exception e) when (e is not System.OutOfMemoryException) {
                Logging.Logger.Warn("Tool presentation unavailable: " + e.GetType().Name);
            }
        }

        public void Dispose() => _enabled?.Dispose();

        private void Observe(Component hit) {
            if (!hit || !_body) return;
            if (hit.transform.IsChildOf(_body)) {
                Entity.OwnedDamageSource.BindLocal(hit.gameObject);
                return;
            }
            // The pin owns its damager directly. A saw has an EnemyDamager child
            // and a sibling visual. Resolve the native pooled tool once per activation.
            var root = hit.transform.root;
            if (!root.name.StartsWith("Tool ", System.StringComparison.Ordinal)) return;
            Entity.OwnedDamageSource.BindLocal(hit.gameObject);
            var sprite = root.GetComponentInChildren<tk2dSprite>(true);
            if (!sprite) return;
            for (int i = 0; i < _shots.Length; i++) {
                if (_shots[i] && _shots[i] != sprite && _shots[i].gameObject.activeInHierarchy) continue;
                _shots[i] = sprite;
                break;
            }
        }

        private static uint Fingerprint(tk2dSpriteCollectionData collection) {
            uint hash = 2166136261;
            foreach (char c in collection.name) hash = unchecked((hash ^ c) * 16777619);
            return hash ^ (uint)collection.spriteDefinitions.Length;
        }

        private void Remember(tk2dSpriteCollectionData atlas) {
            if (atlas && atlas.spriteDefinitions != null) _collections[Fingerprint(atlas)] = atlas;
        }

        internal tk2dSpriteCollectionData Collection(bool[] bits, int slot) {
            if (bits.Length == Size)
                return slot >= 0 && slot < _legacy.Length && _legacy[slot] ? _legacy[slot].Collection : null;
            if (slot is < 1 or >= Channels) return null;
            if (!_loadedTools && slot >= 2) {
                _loadedTools = true;
                foreach (var atlas in Resources.FindObjectsOfTypeAll<tk2dSpriteCollectionData>())
                    if (atlas && atlas.name == "Tools Cln") Remember(atlas);
            }
            var key = (uint)(ushort)Read(bits, Size) | ((uint)(ushort)Read(bits, Size + 16) << 16);
            return _collections.TryGetValue(key, out var result) ? result : null;
        }

        internal void Publish(Networking.Client.ClientUpdateManager network, uint visit, uint signature) {
            bool Send(tk2dSprite sprite, int slot, bool extended) {
                var bits = Sample(sprite, _body, visit, signature, slot, extended);
                if (bits == null) return false;
                network.UpdatePlayerAnimation(Animation.AnimationClip.VisitorPose, 0, bits);
                return true;
            }

            for (int i = 0; i < _legacy.Length; i++)
                if (Send(_legacy[i], i, false)) break;
            foreach (var sprite in _attacks)
                if (sprite && sprite.gameObject.activeInHierarchy &&
                    sprite.TryGetComponent<tk2dSpriteAnimator>(out var animator) && animator.Playing &&
                    Send(sprite, 1, true)) break;
            for (int i = 0; i < _shots.Length; i++) {
                var shot = _shots[i];
                if (!shot || !shot.gameObject.activeInHierarchy) { _shots[i] = null; continue; }
                Send(shot, i + 2, true);
            }
        }

        internal static void WriteCollection(bool[] bits, tk2dSpriteCollectionData atlas) {
            var key = Fingerprint(atlas);
            Put(bits, Size, (int)key);
            Put(bits, Size + 16, (int)(key >> 16));
        }
    }
    private tk2dSprite _sprite;
    private float _expire;

    private void Update() {
        if (Time.unscaledTime >= _expire) gameObject.SetActive(false);
    }

    internal static tk2dSprite[] Find(GameObject actor) {
        var list = new tk2dSprite[7];
        int i = 0;
        foreach (var name in new[] { "Slash", "AltSlash", "UpSlash", "DownSlash", "WallSlash", "Dash Stab" })
            list[i++] = actor.transform.Find("Attacks/Default/" + name)?.GetComponent<tk2dSprite>();
        list[i] = actor.transform.Find("Effects/Harpoon Needle")?.GetComponent<tk2dSprite>();
        return list;
    }

    private static void Put(bool[] bits, int offset, int value) {
        for (int i = 0; i < 16; i++) bits[offset+i] = (value & (1 << i)) != 0;
    }

    private static short Read(bool[] bits, int offset) {
        int value = 0;
        for (int i = 0; i < 16; i++) if (bits[offset+i]) value |= 1 << i;
        return (short)value;
    }

    internal static bool[] Sample(tk2dSprite sprite, Transform actor, uint visit, uint signature, int slot, bool extended) {
        if (!sprite || !sprite.gameObject.activeInHierarchy || sprite.GetComponent<Renderer>() is not { enabled: true } ||
            sprite.spriteId is < 0 or > short.MaxValue || !(sprite.color.a > .001f)) return null;
        var t = sprite.transform;
        var p = t.position - actor.position;
        var scale = t.lossyScale;
        var rotation = t.eulerAngles.z;
        if (!(Mathf.Abs(p.x) <= 32 && Mathf.Abs(p.y) <= 32 && Mathf.Abs(scale.x) <= 8 &&
            Mathf.Abs(scale.y) <= 8 && rotation >= 0 && rotation <= 360)) return null;
        if (extended && (!sprite.Collection || sprite.Collection.spriteDefinitions == null)) return null;
        var bits = PlayableHero.Encode(visit, signature, slot, extended ? Extended : Size);
        if (extended) Library.WriteCollection(bits, sprite.Collection);
        Put(bits, 80, sprite.spriteId);
        Put(bits, 96, Mathf.RoundToInt(p.x * 128));
        Put(bits, 112, Mathf.RoundToInt(p.y * 128));
        Put(bits, 128, Mathf.RoundToInt(scale.x * 256));
        Put(bits, 144, Mathf.RoundToInt(scale.y * 256));
        Put(bits, 160, Mathf.RoundToInt(rotation * 64));
        return bits;
    }

    internal static void Render(ClientPlayerData player, bool[] bits, uint signature, Library sources) {
        if (bits.Length != Size && bits.Length != Extended || sources == null || !player.VisitorVisible) return;
        var slot = PlayableHero.Decode(bits, player.RoomVisit, signature);
        var collection = sources.Collection(bits, slot);
        var id = Read(bits, 80);
        var dx = Read(bits, 96) / 128f;
        var dy = Read(bits, 112) / 128f;
        var sx = Read(bits, 128) / 256f;
        var sy = Read(bits, 144) / 256f;
        var rotation = Read(bits, 160) / 64f;
        if (!collection || collection.spriteDefinitions == null || id < 0 || id >= collection.spriteDefinitions.Length ||
            Mathf.Abs(dx) > 32 || Mathf.Abs(dy) > 32 || Mathf.Abs(sx) > 8 || Mathf.Abs(sy) > 8 ||
            rotation < 0 || rotation > 360) return;
        var parent = player.PlayerObject.transform;
        var flip = parent.lossyScale;
        if (!(Mathf.Abs(flip.x) >= .01f && Mathf.Abs(flip.y) >= .01f)) return;
        var index = bits.Length == Size ? 0 : slot;
        var visuals = player.VisitorVisuals ??= new VisitorEffect[Channels];
        var visual = visuals[index];
        if (!visual) {
            var node = new GameObject("Teammate effect");
            node.SetActive(false);
            node.transform.SetParent(parent, false);
            node.layer = parent.gameObject.layer;
            visuals[index] = visual = node.AddComponent<VisitorEffect>();
            visual._sprite = node.AddComponent<tk2dSprite>();
        }
        visual._sprite.SetSprite(collection, id);
        var target = visual.transform;
        target.position = parent.position + new Vector3(dx, dy, -.01f);
        target.eulerAngles = new Vector3(0, 0, rotation);
        target.localScale = new Vector3(sx / flip.x, sy / flip.y, 1);
        visual._expire = Time.unscaledTime + .10f;
        visual.gameObject.SetActive(true);
    }
}
