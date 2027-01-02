// HKMultiplayerMOD 09e8ae3, PartnerTravel.LocalAnswer, Harmful, Place and
// SceneTravel.Begin (MIT, Yesid Robayo). Reuse the authenticated visit channel,
// not the upstream session or temporary writes to the personal Dreamgate.
using System;
using System.Collections;
using System.IO;
using Hkmp.Networking.Packet.Data;
using Hkmp.Game.Client.Save;
using Hkmp.Util;
using UnityEngine;
using UnityEngine.SceneManagement;
using NativeGame = global::GameManager;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class KnightCombat {
    private uint _travelRevision, _request, _destinationVisit;
    private float _until, _resumeBy;
    private bool _asked;
    private ClientPlayerData _destination;
    internal bool? TravelEnabled { get; private set; }

    private void ResetTravel() {
        _destination = null;
        _request = _travelRevision = 0;
        TravelEnabled = null;
        _asked = false;
    }

    private uint TravelPacket(Move op, uint key, Action<BinaryWriter> write) {
        var serial = ++_sequence;
        _send(Combat.Packet(op, Login, _visit, serial, key, write));
        return serial;
    }

    internal void ToggleTravel() {
        if (Host && Supported && TravelEnabled is bool current)
            TravelPacket(Move.TravelToggle, _travelRevision, w => w.Write(!current));
    }

    internal static bool Harmful(Vector2 center, Vector2 size) {
        foreach (var hit in Physics2D.OverlapBoxAll(center + new Vector2(0f, -.3f), size + new Vector2(.4f, .6f), 0f)) {
            var damage = hit.GetComponent<DamageHero>();
            if (damage && damage.isActiveAndEnabled && damage.damageDealt > 0) return true;
        }
        return false;
    }

    internal uint CurrentVisit => _visit;
    private bool _departHornet, _stand, _leavingSeat;
    private float _finishAction;

    private static bool CanTravelHere(string scene) {
        if (!OrdinaryArenaScenes.Exploration(scene)) return false;
        if (OrdinaryArenaScenes.HasLocalBattleGates(scene))
            return SaveDataMapping.BattleCleared(SaveDataMapping.WaveKey(scene));
        if (!BossRoster.SupportsAdmission(scene)) return true;
        if (BossRoster.Repeatable(scene)) return false;
        if (SaveDataMapping.BattleKey(scene) is { } battle) return SaveDataMapping.BattleCleared(battle);
        var field = BossRoster.ClearFlag(scene);
        return BossRoster.Warrior(scene) ? PlayerData.instance.GetInt(field) > 0 : PlayerData.instance.GetBool(field);
    }

    // Keep the path on the target's side of the nearest wall. Search only
    // from their own height, down to static ground within a normal jump.
    private static bool Landing(BoxCollider2D box, Vector2 origin, out Vector3 point, bool exact = false) {
        point = default;
        var size = (Vector2) box.bounds.size;
        var offset = box.bounds.center - box.transform.position;
        var terrain = LayerMask.GetMask("Terrain");
        if (size.x <= 0 || size.y <= 0 || terrain == 0) return false;
        for (var i = 0; i < (exact ? 1 : 5); i++) {
            var start = origin + Vector2.right * (i switch { 1 => -.65f, 2 => .65f, 3 => -1.25f, 4 => 1.25f, _ => 0 });
            var floor = Physics2D.Raycast(start, Vector2.down, 5.75f, terrain);
            if (!floor.collider || floor.collider.isTrigger || floor.collider.attachedRigidbody || floor.normal.y < .66f)
                continue;
            // Lift the uphill corner on a slope, not the centre of a flat tile.
            var rise = Mathf.Abs(floor.normal.x) / floor.normal.y * size.x * .5f;
            var center = floor.point + Vector2.up * (.02f + size.y * .5f + rise);
            var to = center - (Vector2) offset;
            if (exact && Mathf.Abs(to.y - origin.y) > .55f) continue;
            if (Physics2D.Linecast(origin, to, terrain).collider) continue;
            // Use the same contact skin as BossSpectator.SafeGround. An exact
            // box also reports the supporting tile at some world coordinates.
            var blocked = false;
            foreach (var hit in Physics2D.OverlapBoxAll(center, size * .98f, 0)) {
                if ((!hit.isTrigger && ((terrain >> hit.gameObject.layer) & 1) != 0) ||
                    hit.gameObject.layer == (int)GlobalEnums.PhysLayers.WATER ||
                    hit.TryGetComponent<TransitionPoint>(out _) ||
                    FSMUtility.ContainsFSM(hit.gameObject, "damages_hero")) {
                    blocked = true;
                    break;
                }
            }
            if (blocked || Harmful(center, size)) continue;
            point = new Vector3(to.x, to.y, box.transform.position.z);
            return true;
        }
        return false;
    }

    internal MoveBlock RequestTravel(ClientPlayerData player) {
        var entry = ObservationClient.Instance.Partners.Get(player);
        if (entry == null || entry.Visit == 0 || _destination != null) return MoveBlock.Loading;
        var reason = ActorCheck(true, false, false, out _);
        if (reason is not (MoveBlock.None or MoveBlock.Action)) return reason;
        _destination = player;
        _destinationVisit = entry.Visit;
        _departHornet = PlayableHero.Body;
        _stand = PlayerData.instance.atBench;
        _leavingSeat = false;
        _finishAction = 0;
        _resumeBy = Time.unscaledTime + 1f;
        _until = Time.unscaledTime + 6;
        var gm = NativeGame.instance;
        gm.StartCoroutine(gm.PauseGameToggle());
        return MoveBlock.None;
    }

    private void Refused(MoveBlock reason) {
        _destination = null;
        _request = 0;
        Explain(reason, false);
    }

    private void UpdateTravel() {
        if (!_asked && Supported) {
            _asked = true;
            Send(Move.TravelHello);
        }
        if (_destination == null) return;
        if (Time.unscaledTime > _until) { Refused(MoveBlock.Expired); return; }
        if (TravelEnabled != true) { Refused(MoveBlock.Disabled); return; }
        if (ObservationClient.Instance.Partners.Get(_destination)?.Visit != _destinationVisit ||
            _departHornet != (bool)PlayableHero.Body) { Refused(MoveBlock.Loading); return; }
        var gm = NativeGame.instance;
        if (gm.isPaused) {
            if (_finishAction != 0 || Time.unscaledTime > _resumeBy) Refused(MoveBlock.Expired);
            return;
        }
        if (_request != 0) return;
        if (_finishAction == 0) _finishAction = Time.unscaledTime + (_stand ? 1.6f : .55f);
        if (_stand && !_leavingSeat) {
            var check = ActorCheck(false, false, false, out _);
            if (check != MoveBlock.None || !_travelRoom.Seat.Stand()) {
                Refused(check == MoveBlock.None ? MoveBlock.Control : check);
                return;
            }
            _leavingSeat = true;
            return;
        }
        var reason = ActorCheck(false, false, false, out _);
        if (reason == MoveBlock.None && PlayerData.instance.atBench) reason = MoveBlock.Control;
        if (reason is MoveBlock.Action or MoveBlock.Control && Time.unscaledTime < _finishAction) return;
        if (reason != MoveBlock.None) { Refused(reason); return; }
        _request = TravelPacket(Move.TravelAsk, _travelRevision, w => {
            w.Write(_destination.Id);
            w.Write(_destinationVisit);
        });
    }

    private void OnTravel(Move op, uint key, BinaryReader reader) {
        if (op == Move.TravelSetting && key >= _travelRevision) {
            _travelRevision = key;
            TravelEnabled = reader.ReadBoolean();
        } else if (op == Move.TravelQuery) {
            var from = reader.ReadUInt16();
            var check = ActorCheck(NativeGame.instance.isPaused, false, true, out var box);
            var point = default(Vector3);
            if (check == MoveBlock.None && !Landing(box, box.transform.position, out point)) check = MoveBlock.Landing;
            if (check != MoveBlock.None) _travelRoom?.NoteBlock("travel-target", check);
            TravelPacket(Move.TravelAnswer, key, w => {
                w.Write(from);
                w.Write(check == MoveBlock.None ? point.x : float.MaxValue);
                w.Write(check == MoveBlock.None ? point.y : (float)check);
            });
        } else if (op == Move.TravelResult && _destination != null && _request != 0 && key == _request) {
            var gm = NativeGame.instance;
            var check = ActorCheck(false, false, false, out var box);
            if (check != MoveBlock.None) { Refused(check); return; }
            if (Time.unscaledTime > _until || _departHornet != (bool)PlayableHero.Body || PlayerData.instance.atBench ||
                ObservationClient.Instance.Partners.Get(_destination)?.Visit != _destinationVisit) {
                Refused(MoveBlock.Expired);
                return;
            }
            var index = reader.ReadUInt16();
            var target = new Vector2(reader.ReadSingle(), reader.ReadSingle());
            if (index == ushort.MaxValue) {
                Refused(target.x is > 0 and <= (byte)MoveBlock.Expired ? (MoveBlock)(byte)target.x : MoveBlock.PartnerBusy);
                return;
            }
            if (!EncodeUtil.TryGetStringName(index, out var scene) || !CanTravelHere(scene)) {
                Refused(MoveBlock.Restricted);
                return;
            }
            _request = 0;
            _destination = null;
            if (!(Mathf.Abs(target.x) < 2048 && Mathf.Abs(target.y) < 2048)) { Refused(MoveBlock.Landing); return; }
            if (gm.sceneName == scene) {
                if (!Landing(box, target, out var ground, true)) { Refused(MoveBlock.Landing); return; }
                box.transform.position = ground;
                if (box.attachedRigidbody) box.attachedRigidbody.linearVelocity = Vector2.zero;
                PlayableHero.TravelRespawn(ground);
                gm.cameraCtrl.PositionToHero(true);
            } else gm.StartCoroutine(Travel(gm, scene, target));
        }
    }

    // The native dreamGate branch reads FindEntryPoint before the scene fade.
    // Override this one lookup, never edit dreamGateScene/X/Y or the bench.
    private static IEnumerator Travel(NativeGame gm, string scene, Vector2 point) {
        Vector2? EntryPoint(On.GameManager.orig_FindEntryPoint orig, NativeGame self, string gate, Scene filter) =>
            self == gm && gate == "dreamGate" && self.entryGateName == gate &&
            (!filter.IsValid() || filter.name == scene)
                ? point : orig(self, gate, filter);

        On.GameManager.FindEntryPoint += EntryPoint;
        try {
            gm.BeginSceneTransition(new NativeGame.SceneLoadInfo {
                SceneName = scene,
                // LeaveScene(null) keeps the previous doorway's transition_vel.
                // Use the native zero-velocity departure for a fixed entry point.
                HeroLeaveDirection = GlobalEnums.GatePosition.bottom,
                EntryGateName = "dreamGate",
                EntryDelay = 0f,
                PreventCameraFadeOut = false,
                WaitForSceneTransitionCameraFade = true,
                AlwaysUnloadUnusedAssets = true
            });
            yield return null;
            while (gm && gm.IsInSceneTransition) yield return null;
        } finally {
            On.GameManager.FindEntryPoint -= EntryPoint;
        }
        var hero = HeroController.UnsafeInstance;
        if (gm && hero && gm.sceneName == scene && gm.entryGateName == "dreamGate" && !hero.cState.dead) {
            PlayableHero.TravelRespawn(PlayableHero.Body ? PlayableHero.Body.transform.position : hero.transform.position);
            gm.cameraCtrl.PositionToHero(true);
            // DoEnterSceneDreamGate completes entry and control, but relies on
            // its caller for the fade. As in HKMultiplayerMOD SceneTravel.Update.
            gm.FadeSceneIn();
        }
    }
}
