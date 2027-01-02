using System.Collections.Generic;
using HutongGames.PlayMaker;
using UnityEngine;

namespace Hkmp.Game.Client.Entity;

internal sealed class BenchSeating {
    internal const float BenchGap = 1.1f;
    private const float BenchReach = 2.5f;
    private const float WallMargin = 0.45f;
    private const float SettleTime = 0.6f;

    private readonly List<ushort> _seated = new();
    private readonly Dictionary<Transform, Vector3> _labels = new();
    private readonly List<MeshRenderer> _hiddenNames = new();
    private readonly List<SpriteRenderer> _markers = new();
    private readonly List<(ushort Peer, Transform Name, Rect Box)> _names = new();
    private readonly List<Rect> _nameBounds = new(6);
    private float _nextLayout;
    private Transform _bench;
    private RestBenchTilt _tilt;
    private readonly Dictionary<Transform, Quaternion> _rotations = new();
    private Transform _knight;
    private Vector2? _centre;
    private float _settledAt;
    internal bool Resting => _bench && _knight && _bench.gameObject.scene ==
        UnityEngine.SceneManagement.SceneManager.GetActiveScene() && HeroController.instance &&
        HeroController.instance.transform == _knight;

    // Only the actual resting FSM may release the actor. Never replay a rest or
    // write atBench by hand (the visitor uses that edge for tool replenishment).
    private PlayMakerFSM AtRest => Resting ? FSMUtility.LocateFSM(_bench.gameObject, "Bench Control") : null;
    internal bool CanStand => AtRest is { ActiveStateName: "Resting" };
    internal bool Stand() {
        var bench = AtRest;
        if (!bench || bench.ActiveStateName != "Resting") return false;
        bench.SendEvent("GET UP");
        return true;
    }

    internal void EnterState(FsmState state) {
        var bench = state.Fsm.GameObject.transform;
        // Follow the authored Bench Control even while the local Knight is standing.
        if (state.Name == "Tilter?" && bench.TryGetComponent<RestBenchTilt>(out var tilt)) _tilt = tilt;
        if (state.Name == "Resting" && !_bench && HeroController.instance) {
            _bench = bench;
            _knight = HeroController.instance.transform;
            _settledAt = Time.unscaledTime + SettleTime;
        } else if (bench == _bench && state.Name is "Tilt translate" or "Get Off") {
            CentreAndClear(leavingBench: true);
        } else if (bench == _bench && state.Name == "Idle") {
            Clear();
        }
    }

    internal void Update(ushort localPeer, IEnumerable<ClientPlayerData> players) {
        RestoreRotations();
        if (_tilt && _tilt.isActiveAndEnabled) {
            var angle = _tilt.GetTilt();
            foreach (var player in players)
                if (SittingNear(player, _tilt.transform.position))
                    Rotate(player.PlayerObject.transform, angle);
        }

        if (!_bench || !_knight || _bench.gameObject.scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene()) {
            if (_knight || _centre.HasValue) Clear();
            UpdateNames(localPeer, players, ObservationClient.Instance?.Partners.HideWorldNames == true);
            return;
        }

        var hero = HeroController.instance;
        if (!hero || hero.transform != _knight || hero.cState.dead || !PlayerData.instance.atBench ||
            !hero.controlReqlinquished || Time.unscaledTime < _settledAt) return;

        var centre = _centre ??= _knight.position;
        _seated.Clear();
        _seated.Add(localPeer);
        foreach (var player in players)
            if (SittingNear(player, centre)) _seated.Add(player.Id);

        var seatedTilt = _tilt && _bench == _tilt.transform ? _tilt.GetTilt() : 0f;
        _seated.Sort();
        var axis = (Vector2) (Quaternion.Euler(0f, 0f, seatedTilt) * Vector3.right);
        var (start, gap) = Spread(centre, axis, _seated.Count);
        SetSeat(centre + axis * (start + _seated.IndexOf(localPeer) * gap));
        if (ObservationClient.Instance?.Partners.HideWorldNames == true) {
            UpdateNames(localPeer, players, true);
            return;
        }

        RestoreLabels();
        // The physical bench gap is narrower than a player name. Offset only
        // the existing labels while sharing this seat, preserving display settings.
        RaiseLabel(_knight, localPeer, seatedTilt);
        foreach (var player in players)
            if (player.PlayerContainer) RaiseLabel(player.PlayerContainer.transform, player.Id);
    }

    // Closely grouped Knights frequently occupy the same spot during
    // dialogue and cutscenes. Move only overlapping, visible text.
    private void UpdateNames(ushort localPeer, IEnumerable<ClientPlayerData> players, bool hide) {
        if (Time.unscaledTime < _nextLayout) return;
        _nextLayout = Time.unscaledTime + 0.08f;
        RestoreLabels();
        _names.Clear();
        // HKMultiplayerMOD PlayerSync / HudCanvas.GameHudHidden (MIT).
        // The memorial and other centred text slide out the native HUD. Only
        // hide the name mesh, leaving DisplayNames, the Knight and camera alone.
        foreach (var peer in players)
            // The label is a sibling of the body and outlives the death
            // animation. Reuse the temporary mesh hide until M12 revival.
            if (peer.IsInLocalScene && peer.PlayerContainer)
                AddName(peer.PlayerContainer.transform, peer.Id, hide || peer.IsDead);
        if (!hide && _names.Count == 0) return;
        var hero = HeroController.instance;
        if (hero && !hero.cState.dead) AddName(hero.transform, localPeer, hide);
        if (hide) return;
        _names.Sort((a, b) => a.Box.y == b.Box.y ? a.Peer.CompareTo(b.Peer) : a.Box.y.CompareTo(b.Box.y));
        // Lifting a name can put it inside an earlier, already raised label.
        _nameBounds.Clear();
        foreach (var (_, name, box) in _names) {
            var lift = PartnerTools.PlaceLabel(_nameBounds, box, 0.12f);
            if (lift <= 0f) continue;
            _labels[name] = name.localPosition;
            name.position += Vector3.up * lift;
        }
    }

    private void AddName(Transform player, ushort peer, bool hide) {
        var name = player.Find(PlayerManager.UsernameObjectName);
        if (!name || !name.gameObject.activeInHierarchy || !name.TryGetComponent<MeshRenderer>(out var mesh) ||
            !mesh.enabled || mesh.forceRenderingOff) return;
        if (hide) {
            mesh.enabled = false;
            _hiddenNames.Add(mesh);
            return;
        }
        var bounds = mesh.bounds;
        // A crossed-Nail marker projects beyond the opponent's name mesh.
        if (name.childCount > 0) {
            name.GetComponentsInChildren(_markers);
            foreach (var marker in _markers)
                if (marker.enabled && !marker.forceRenderingOff) bounds.Encapsulate(marker.bounds);
            _markers.Clear();
        }
        _names.Add((peer, name, new Rect(bounds.min, bounds.size)));
    }

    private static bool SittingNear(ClientPlayerData player, Vector2 centre) {
        var body = player.PlayerObject;
        if (!player.IsInLocalScene || player.IsDead || !body) return false;
        var pos = body.transform.position;
        if (Mathf.Abs(pos.x - centre.x) > BenchReach || Mathf.Abs(pos.y - centre.y) > 1.5f) return false;
        return body.GetComponent<tk2dSpriteAnimator>().CurrentClip?.name is
            "Sit" or "Sit Idle" or "Sit Lean" or "Sit Fall Asleep" or "Sitting Asleep" or
            "Sit Map Open" or "Sit Map Close" or "Wake To Sit";
    }

    private void Rotate(Transform body, float angle) {
        _rotations[body] = body.localRotation;
        body.localRotation = Quaternion.Euler(0f, 0f, angle);
    }

    private void RestoreRotations() {
        foreach (var pair in _rotations)
            if (pair.Key) pair.Key.localRotation = pair.Value;
        _rotations.Clear();
    }

    private void RaiseLabel(Transform player, ushort id, float tilt = 0f) {
        var row = _seated.IndexOf(id);
        if (row < 0) return;
        var name = player.Find(PlayerManager.UsernameObjectName);
        if (!name) return;
        _labels[name] = name.localPosition;
        // The local name inherits the hero's rotation and facing. Remote
        // names are siblings of the sprite, so they are already upright.
        if (tilt != 0f) Rotate(name, -tilt * Mathf.Sign(player.lossyScale.x));
        // Stack names from the same baseline instead of adding the slope twice.
        var position = player.position;
        position.y = _centre.Value.y + name.localPosition.y + 0.68f * row;
        name.position = position;
    }

    private void RestoreLabels() {
        foreach (var mesh in _hiddenNames)
            if (mesh) mesh.enabled = true;
        _hiddenNames.Clear();
        foreach (var pair in _labels)
            if (pair.Key) pair.Key.localPosition = pair.Value;
        _labels.Clear();
    }

    // Adapted from HKMultiplayerMOD PlayerSync.BenchSpread (MIT).
    private static (float Start, float Gap) Spread(Vector2 centre, Vector2 axis, int count) {
        if (count < 2) return (0f, 0f);
        var mask = LayerMask.GetMask("Terrain");
        var reach = (count - 1) * BenchGap + 1f;
        var left = Physics2D.Raycast(centre, -axis, reach, mask);
        var right = Physics2D.Raycast(centre, axis, reach, mask);
        // Keep the spread inside the same range this bench uses to find seated peers.
        var min = WallMargin - Mathf.Min(BenchReach, left.collider && left.distance > 0.05f ? left.distance : reach);
        var max = Mathf.Min(BenchReach, right.collider && right.distance > 0.05f ? right.distance : reach) - WallMargin;
        if (min >= max) return (0f, 0f);
        var gap = Mathf.Min(BenchGap, (max - min) / (count - 1));
        var span = (count - 1) * gap;
        return (Mathf.Clamp(-span * 0.5f, min, max - span), gap);
    }

    internal void CentreAndClear(bool leavingBench = false) {
        if (_bench && _knight && _centre is { } centre && (leavingBench || PlayerData.instance.atBench)) SetSeat(centre);
        Clear();
    }

    internal void Clear() {
        RestoreLabels();
        RestoreRotations();
        _bench = null;
        _knight = null;
        _centre = null;
    }

    private void SetSeat(Vector2 seat) {
        var position = _knight.position;
        if (((Vector2) position - seat).sqrMagnitude > 0.0001f)
            _knight.position = new Vector3(seat.x, seat.y, position.z);
    }
}
