using System.Collections.Generic;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using Modding;
using UnityEngine;

namespace Hkmp.Game.Client.Entity.Component;

/// <summary>Native platform and ascent respawns for Radiance and Absolute Radiance.</summary>
internal class HazardRespawnComponent : EntityComponent {
    private readonly PlayMakerFSM _hostControlFsm;
    private readonly GameObject _ascendRespawnsObject;
    private readonly List<(PlayMakerFSM Raise, Collider2D Area, Transform Marker)> _steps = [];
    private bool _lastActiveAscendsRespawns;
    private int _highestRespawn = -1;

    public HazardRespawnComponent(
        NetClient netClient,
        ushort entityId,
        HostClientPair<GameObject> gameObject
    ) : base(netClient, entityId, gameObject) {
        var host = gameObject.Host;
        _hostControlFsm = host.LocateMyFSM("Control");
        _hostControlFsm.InsertMethod("Climb Plats1", 7, () => {
            if (!IsControlled && _highestRespawn < 0) Publish(0);
        });

        _ascendRespawnsObject = host.transform.parent.gameObject.FindGameObjectInChildren("Ascend Respawns");
        foreach (var child in _ascendRespawnsObject.GetChildren()) {
            var raise = child.LocateMyFSM("raise_abyss_pit");
            if (raise && child.TryGetComponent(out HazardRespawnTrigger trigger))
                _steps.Add((raise, child.GetComponent<Collider2D>(), trigger.respawnMarker.transform));
        }
        _steps.Sort((a, b) => a.Marker.position.y.CompareTo(b.Marker.position.y));
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdate;
    }

    // A remote Knight can lead. Only the simulator runs the pit's native
    // tween. Let a living participant operate its real volume just like
    // Phase2 Detector. No camera position, spectator or skipped step counts.
    internal bool CanRaise => !IsControlled && _highestRespawn < _steps.Count &&
        _ascendRespawnsObject.activeInHierarchy;

    // Control.Init deactivates this sibling on promotion and late entry.
    // Restore the replicated parent before a new owner can publish that reset.
    // Advance already disabled the crossed volumes. Never replay their Set.
    internal void RestoreRiseZones() {
        if (_lastActiveAscendsRespawns && _ascendRespawnsObject &&
            !_ascendRespawnsObject.activeSelf) _ascendRespawnsObject.SetActive(true);
    }

    // Only an initial occupied-room snapshot can arm this. A promotion or
    // another Knight reaching a new step must never move an existing climber.
    internal bool ArrivalPending { get; private set; }
    internal void PrepareArrival() => ArrivalPending = _highestRespawn > 0 && _lastActiveAscendsRespawns;

    internal void FinishArrival(bool living) {
        ArrivalPending = false;
        RestoreRiseZones();
        var hero = HeroController.instance;
        if (!living || !hero || hero.cState.dead || !_lastActiveAscendsRespawns) return;
        // Native entry sets the ground-floor marker after the snapshot. Use
        // the actual shared checkpoint only for a Knight left below the climb.
        var marker = _steps[_highestRespawn - 1].Marker;
        FollowAbyssRaise(marker);
        var point = hero.transform.position;
        if (point.y >= _steps[0].Marker.position.y) return;
        hero.transform.position = new Vector3(marker.position.x, marker.position.y, point.z);
        hero.GetComponent<Rigidbody2D>().velocity = Vector2.zero;
        global::GameManager.instance.cameraCtrl.PositionToHero(true);
    }

    internal void ObserveClimber(Collider2D body) {
        for (var i = _steps.Count - 1; i >= Mathf.Max(0, _highestRespawn); i--) {
            var (raise, area, _) = _steps[i];
            if (raise.ActiveStateName == "Idle" && area.isActiveAndEnabled && area.Distance(body).isOverlapped) {
                raise.SendEvent("ENTER");
                break;
            }
        }
    }

    // Reuse the native Set transition for both local and remote contacts,
    // including the real platform offset. Never publish unrelated hazards.
    private void OnUpdate() {
        if (IsControlled || !_ascendRespawnsObject) return;
        var active = _ascendRespawnsObject.activeSelf;
        if (active) {
            for (var i = _steps.Count - 1; i >= Mathf.Max(0, _highestRespawn); i--) {
                if (_steps[i].Raise.ActiveStateName != "Set") continue;
                Publish(i + 1);
                return;
            }
        }
        if (active != _lastActiveAscendsRespawns && _highestRespawn >= 0) Publish(_highestRespawn);
    }

    private void Publish(int step) {
        _lastActiveAscendsRespawns = _ascendRespawnsObject.activeSelf;
        if (step > _highestRespawn) Advance(step);
        var data = new EntityNetworkData { Type = EntityComponentType.HazardRespawn };
        data.Packet.Write((byte) step);
        data.Packet.Write(_lastActiveAscendsRespawns);
        SendData(data);
    }

    private void Advance(int step) {
        if (step == 0) {
            if (IsControlled) {
                var marker = _hostControlFsm.FsmVariables.GetFsmGameObject("P2A Hazard").Value;
                HeroController.instance.SetHazardRespawn(marker.transform.position, true);
            }
        } else {
            // Deactivate the volume, not just HazardRespawnTrigger. Otherwise
            // a skipped lower platform can still send ASCEND and lower the pit.
            for (var i = Mathf.Max(0, _highestRespawn); i < step; i++) _steps[i].Area.enabled = false;
            FollowAbyssRaise(_steps[step - 1].Marker);
        }
        _highestRespawn = step;
    }

    // Adapted from HKMultiplayerMOD FsmStateSync.FollowAbyssRaise (MIT).
    private static void FollowAbyssRaise(Transform marker) {
        var hero = HeroController.instance;
        if (!hero || PlayerData.instance.hazardRespawnLocation.y >= marker.position.y) return;
        hero.SetHazardRespawn(marker.position, hero.cState.facingRight);
    }

    public override void InitializeHost() { }

    public override void Update(EntityNetworkData data, bool alreadyInSceneUpdate) {
        var step = data.Packet.ReadByte();
        var active = data.Packet.ReadBool();
        if (!IsControlled || step < _highestRespawn || step > _steps.Count) return;
        _lastActiveAscendsRespawns = active;
        _ascendRespawnsObject.SetActive(active);
        if (step > _highestRespawn) Advance(step);
    }

    public override void Destroy() {
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdate;
    }
}
