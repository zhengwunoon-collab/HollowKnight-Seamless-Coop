using System.Collections.Generic;
using Hkmp.Ui;
using UnityEngine;
using UnityEngine.UI;

namespace Hkmp.Game.Client.Entity;

// Bar construction, fill and viewport bounds adapted from HKMultiplayerMOD
// BossBar and HudCanvas (MIT, see THIRD_PARTY.md).
internal sealed class BossHealthBars {
    private bool _enabled;

    // Discovery runs once when the room or wave is built. Only its presentation
    // depends on the local setting, which can change at any point in the fight.
    internal bool Enabled {
        get => _enabled;
        set {
            _enabled = value;
            if (!value) {
                foreach (var bar in _bars) {
                    if (bar.Root) bar.Root.gameObject.SetActive(false);
                }
            }
        }
    }

    private sealed class Bar {
        public Entity Entity;
        public HealthManager Host, Replica;
        public int Maximum;
        public RectTransform Root;
        public Image Fill;
    }

    private readonly List<Bar> _bars = new();

    internal void Track(Entity entity) {
        var health = entity.Object.Host.GetComponent<HealthManager>();
        var bar = new Bar { Entity = entity, Host = health, Replica = entity.Object.Client.GetComponent<HealthManager>(), Maximum = health.hp };
        // While exposed the head supersedes its temporarily refilling shell.
        if (entity.Type == EntityType.FalseKnightHead) _bars.Insert(0, bar);
        else _bars.Add(bar);
    }

    internal void Update(bool host, bool admitted, bool showingSpectatorControls) {
        if (!Enabled) return;
        bool visible = false;
        foreach (var bar in _bars) {
            var hp = host ? bar.Host : bar.Replica;
            var camera = GameCameras.instance ? GameCameras.instance.mainCamera : null;
            // A phase change can leave two active objects in the same frame.
            bool show = admitted && !visible && bar.Entity.Health?.IsTerminal != true &&
                hp && hp.gameObject.activeInHierarchy && !hp.isDead && hp.hp > 0 &&
                camera && !global::GameManager.instance.isPaused && global::GameManager.instance.gameState == GlobalEnums.GameState.PLAYING;
            if (show) {
                var viewport = camera.WorldToViewportPoint(hp.transform.position);
                show = viewport.z > 0 && viewport.x > -0.2f && viewport.x < 1.2f && viewport.y > -0.2f && viewport.y < 1.2f;
            }
            var scaled = bar.Entity.Health?.Maximum ?? 0;
            if (scaled > 0) bar.Maximum = scaled;
            if (show) {
                if (!bar.Root) {
                    bar.Fill = NewBar("HKMP Boss HP " + bar.Entity.Id, UiManager.UiGameObject.transform,
                        new Vector2(900f, 22f), new Color(0.78f, 0.1f, 0.1f), out bar.Root);
                    bar.Root.anchorMin = bar.Root.anchorMax = new Vector2(0.5f, 0f);
                }
                visible = true;
                // Leave the lower band for the spectator name and key bindings.
                bar.Root.anchoredPosition = new Vector2(0, showingSpectatorControls ? 180 : 90);
                if (scaled == 0) bar.Maximum = Mathf.Max(bar.Maximum, hp.hp);
                SetFill(bar.Fill, (float)hp.hp / bar.Maximum);
            }
            if (bar.Root && bar.Root.gameObject.activeSelf != show) bar.Root.gameObject.SetActive(show);
        }
    }

    internal void Clear() {
        foreach (var bar in _bars) {
            if (bar.Root) Object.Destroy(bar.Root.gameObject);
        }
        _bars.Clear();
    }

    public static Image NewImage(string name, Transform parent, Sprite sprite, Vector2 size, Color color) {
        var imageObject = new GameObject(name, typeof(RectTransform), typeof(Image));
        var rect = (RectTransform) imageObject.transform;
        rect.SetParent(parent, false);
        rect.anchorMin = rect.anchorMax = Vector2.zero;
        rect.sizeDelta = size;
        var image = imageObject.GetComponent<Image>();
        image.sprite = sprite;
        image.color = color;
        image.raycastTarget = false;
        image.preserveAspect = sprite != null;
        return image;
    }

    /// <summary>Barra horizontal: fondo y relleno (el relleno se ajusta con <see cref="SetFill"/>).</summary>
    public static Image NewBar(string name, Transform parent, Vector2 size, Color fill, out RectTransform root) {
        var background = NewImage(name, parent, null, size, new Color(0f, 0f, 0f, 0.65f));
        root = background.rectTransform;
        var inner = NewImage("Fondo", root, null, Vector2.zero, new Color(0.25f, 0.25f, 0.25f, 0.9f));
        Stretch(inner.rectTransform, 3f);
        var bar = NewImage("Relleno", root, null, Vector2.zero, fill);
        Stretch(bar.rectTransform, 3f);
        return bar;
    }

    /// <summary>Cuánto se llena una barra (0 a 1).</summary>
    public static void SetFill(Image bar, float fraction) {
        var rect = bar.rectTransform;
        var max = rect.anchorMax;
        max.x = Mathf.Clamp01(fraction);
        rect.anchorMax = max;
    }

    private static void Stretch(RectTransform rect, float margin) {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = new Vector2(margin, margin);
        rect.offsetMax = new Vector2(-margin, -margin);
    }

}
