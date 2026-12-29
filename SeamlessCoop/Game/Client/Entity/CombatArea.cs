using System.Collections.Generic;
using UnityEngine;

namespace Hkmp.Game.Client.Entity;

// HKMultiplayerMOD af1e0ef0 FsmStateSync.GateExtent, ArenaCenter and
// HeroOutsideClosedArena (MIT, see THIRD_PARTY.md). Our gates stay open
// locally until entry. Use their authored planes, including disabled boxes.
internal sealed class CombatArea {
    private readonly List<(Vector2 Center, bool Vertical, int InsideSign)> _planes = new();
    private readonly Collider2D _native;
    private readonly Bounds _span;
    private readonly bool _vertical, _horizontal;

    // A solid plug can be wider than the passage is high. Its arena
    // boundary is the face nearest the interior, not its longest axis.
    internal CombatArea(BoxCollider2D plug, Vector2 interior) {
        _span = Extent(plug);
        Vector2 face = _span.ClosestPoint(interior);
        var inward = interior - face;
        _vertical = Mathf.Abs(inward.x) > Mathf.Abs(inward.y);
        _horizontal = !_vertical;
        _planes.Add((face, _vertical, System.Math.Sign(_vertical ? inward.x : inward.y)));
    }

    // An assembled cage has several solid boxes on one child and no BG Control.
    // Project the authored closed position, even when the colliders are inactive.
    internal CombatArea(IEnumerable<BoxCollider2D> sides, Vector2 center, Vector2 travel) {
        foreach (var side in sides) {
            var box = Extent(side);
            var vertical = box.size.y >= box.size.x;
            Vector2 plane = (Vector2)box.center + travel;
            var delta = vertical ? center.x - plane.x : center.y - plane.y;
            if (Mathf.Approximately(delta, 0)) continue;
            _planes.Add((plane, vertical, System.Math.Sign(delta)));
            if (vertical) {
                _span = new Bounds(new Vector3(center.x, plane.y), box.size);
                _vertical = true;
            } else _horizontal = true;
        }
    }

    // A procession of gates (Nosk's approach) and parallel floor hatches
    // both point inward to the combat space, not the mean of the gate bank.
    internal CombatArea(Collider2D native, IEnumerable<PlayMakerFSM> gates, Vector2 anchor, bool interiorAnchor = false) {
        _native = native;
        _span = native is BoxCollider2D region ? Extent(region) : native ? native.bounds : default;
        var candidates = new List<(Vector2 Center, bool Vertical, float HalfDepth)>();
        foreach (var fsm in gates) {
            if (!fsm.TryGetComponent(out BoxCollider2D gate)) continue;
            var box = Extent(gate);
            var vertical = box.size.y >= box.size.x;
            // A lower passage can listen to the very same BG CLOSE broadcast.
            if (native && !interiorAnchor && (vertical
                ? box.max.y < _span.min.y || box.min.y > _span.max.y
                : box.max.x < _span.min.x || box.min.x > _span.max.x)) continue;
            candidates.Add((box.center, vertical, gate.isTrigger ? 0 : vertical ? box.extents.x : box.extents.y));
        }
        foreach (var (center, vertical, halfDepth) in candidates) {
            var inside = 0f;
            var count = 0;
            foreach (var other in candidates) {
                if (other.Vertical != vertical) continue;
                inside += vertical ? other.Center.x : other.Center.y;
                count++;
            }
            var axis = vertical ? center.x : center.y;
            var side = interiorAnchor ? (vertical ? anchor.x : anchor.y) - axis : inside / count - axis;
            if (Mathf.Approximately(side, 0)) side = (vertical ? anchor.x : anchor.y) - axis;
            if (Mathf.Approximately(side, 0)) continue;
            // Keep the gate center for orientation. A solid gate must be
            // safe to close behind the Knight over its entire thickness.
            var sign = side > 0 ? 1 : -1;
            var face = center;
            if (vertical) face.x += sign * halfDepth;
            else face.y += sign * halfDepth;
            _planes.Add((face, vertical, sign));
            _vertical |= vertical;
            _horizontal |= !vertical;
        }
    }

    internal static bool Encloses(BoxCollider2D region, Vector3 point) {
        var span = Extent(region);
        point.z = span.center.z;
        return span.Contains(point);
    }

    internal static Bounds Extent(BoxCollider2D gate) {
        var across = gate.transform.TransformVector(new Vector3(gate.size.x, 0f, 0f));
        var up = gate.transform.TransformVector(new Vector3(0f, gate.size.y, 0f));
        return new Bounds(gate.transform.TransformPoint(gate.offset),
            new Vector3(Mathf.Abs(across.x) + Mathf.Abs(up.x), Mathf.Abs(across.y) + Mathf.Abs(up.y)));
    }

    // Preserve the authored trigger even when its parent actor moves or
    // switches to the replica. Render depth is irrelevant to Physics2D.
    internal bool OverlapsFootprint(Collider2D body) {
        if (!body || !body.isActiveAndEnabled) return false;
        var box = body.bounds;
        return box.max.x >= _span.min.x && box.min.x <= _span.max.x &&
            box.max.y >= _span.min.y && box.min.y <= _span.max.y;
    }

    internal bool Contains(Collider2D body) {
        if (!body || !body.isActiveAndEnabled) return false;
        var bounds = body.bounds;
        // Retired introductions lose their Unity collider but not the captured
        // footprint. An approach above the gates is still outside the arena.
        if (_native is null && _vertical && bounds.center.y < _span.min.y) return false;
        if (_planes.Count == 0) return _native is not null && (_native && _native.isActiveAndEnabled
            ? _native.Distance(body).isOverlapped : OverlapsFootprint(body));
        if (_native is not null && (!_horizontal && (bounds.center.y < _span.min.y || bounds.center.y > _span.max.y) ||
                        !_vertical && (bounds.center.x < _span.min.x || bounds.center.x > _span.max.x))) return false;
        foreach (var (center, vertical, sign) in _planes) {
            var along = vertical ? bounds.center.x - center.x : bounds.center.y - center.y;
            // Do not close on a Knight still straddling the threshold.
            if (along * sign < (vertical ? bounds.extents.x : bounds.extents.y)) return false;
        }
        return true;
    }
}
