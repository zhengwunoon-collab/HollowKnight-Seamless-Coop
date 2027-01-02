using System.Collections.Generic;
using Hkmp.Networking.Transport;
using UnityEngine;

namespace Hkmp.Fsm;

/// <summary>
/// Always apply the received pose for gameplay. Only distant proxies on an
/// uneven stream need a separate draw pose, restored like riders after cull.
/// </summary>
internal sealed class PositionInterpolation : MonoBehaviour {
    private static readonly List<PositionInterpolation> Active = new();
    private Vector3 _shown;
    private float _last;
    private bool _drawing, _enemy;
    private SteamTiming _timing;

    public void SetNewPosition(Vector3 newPosition, bool smooth, bool enemy = false, SteamTiming timing = null) {
        var body = transform;
        if (smooth && isActiveAndEnabled && (body.localPosition - newPosition).sqrMagnitude < 16f) {
            if (!_drawing) {
                _shown = body.position;
                _drawing = true;
                _enemy = enemy;
                Active.Add(this);
            }
            _last = Time.unscaledTime;
            _timing = timing;
        } else StopDrawing();
        body.localPosition = newPosition;
    }

    private void OnDisable() => StopDrawing();

    private void StopDrawing() {
        if (!_drawing) return;
        _drawing = false;
        _timing = null;
        Active.Remove(this);
    }

    internal static bool Pending => Active.Count != 0;

    internal static void Draw(List<(Transform Body, Vector3 Position)> restore) {
        var hero = HeroController.UnsafeInstance;
        for (var i = Active.Count - 1; i >= 0; i--) {
            var proxy = Active[i];
            var body = proxy.transform;
            var at = body.position;
            var delta = proxy._shown - at;
            // Keep contact and close attacks aligned with their real hitboxes.
            // Cut on teleports, long stalls and stale samples. No prediction.
            if (!hero || Time.unscaledTime - proxy._last > .15f || delta.sqrMagnitude >= 16f ||
                (hero.transform.position - at).sqrMagnitude < (proxy._enemy ? 64f : 25f)) {
                proxy.StopDrawing();
                continue;
            }
            var offset = Vector3.ClampMagnitude(delta * (1f - Mathf.Clamp01(Time.unscaledDeltaTime / .05f)),
                proxy._enemy ? .35f : .6f);
            if (offset.sqrMagnitude < .000001f) {
                proxy.StopDrawing();
                continue;
            }
            offset.z = 0;
            restore.Add((body, at));
            body.position = proxy._shown = at + offset;
            proxy._timing?.Drawn(offset.magnitude);
        }
    }
}
