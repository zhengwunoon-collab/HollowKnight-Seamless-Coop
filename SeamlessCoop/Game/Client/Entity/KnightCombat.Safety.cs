using GlobalEnums;
using Hkmp.Networking.Packet.Data;
using Hkmp.Ui;
using UnityEngine;
using NativeGame = global::GameManager;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class KnightCombat {
    private EntityManager _travelRoom;
    private float _hitUntil;

    // Called after a real TakeDamage reduced the active actor's health.
    // Share the window across characters and scene visits, never across logins.
    internal void Damaged() {
        _hitUntil = Time.unscaledTime + 3f;
        if (_destination != null) Refused(MoveBlock.Hit3);
    }

    private void ClearTravelSession() {
        _travelRoom = null;
        _hitUntil = 0;
    }

    internal MoveBlock ActorCheck(bool menu, bool switching, bool target, out BoxCollider2D box) {
        box = null;
        var gm = NativeGame.instance;
        var pd = PlayerData.instance;
        var room = _travelRoom;
        var knight = HeroController.UnsafeInstance;
        if (!gm || !knight || pd == null || room == null || !room.IsSceneHostDetermined ||
            _visit == 0 || room.LocalVisit != _visit || !gm.HasFinishedEnteringScene || gm.IsInSceneTransition)
            return MoveBlock.Loading;
        var scene = gm.sceneName;
        if (room.Boss.Watching != null || room.Boss.ShowingSpectatorControls) return MoveBlock.Watching;
        if (Playing || Eliminated || Countdown > 0) return MoveBlock.Duel;
        if (room.Boss.LocalParticipation || room.Boss.Participant(_id, _visit) && !room.Boss.Resolved ||
            room.Arena is { Fighting: true } arena && arena.Participates(null) ||
            BossRoster.Trial(scene) || BossRoster.Godhome(scene)) return MoveBlock.Encounter;
        if (gm.isPaused != menu || gm.gameState is not (GameState.PLAYING or GameState.PAUSED) ||
            pd.disablePause || InGameCutsceneInfo.IsInCutscene || room.StorySeat?.Sitting == true)
            return MoveBlock.Control;
        var seconds = Mathf.CeilToInt(_hitUntil - Time.unscaledTime);
        if (seconds > 0) return seconds >= 3 ? MoveBlock.Hit3 : seconds == 2 ? MoveBlock.Hit2 : MoveBlock.Hit1;
        if (!switching) {
            if (!Supported || TravelEnabled != true) return MoveBlock.Disabled;
            if (!target && pd.hasXunFlower && !pd.xunFlowerBroken) return MoveBlock.Flower;
            if (!CanTravelHere(scene)) return MoveBlock.Restricted;
        }
        if (pd.atBench && !room.Seat.CanStand) return MoveBlock.Control;
        var visitor = PlayableHero.Current;
        var hornet = visitor?.IsHornet == true;
        var root = hornet ? PlayableHero.Body : knight.gameObject;
        if (!root) return MoveBlock.Loading;
        box = root.GetComponent<BoxCollider2D>();
        if (!box || !box.enabled || !root.activeInHierarchy) return MoveBlock.Control;
        var hp = PlayableHero.Vitals(pd);
        if (hp.Health + hp.Blue <= 0) return MoveBlock.Control;
        if (hornet) return visitor.VisitorCheck(menu, switching, target, pd.atBench);

        var s = knight.cState;
        if (!knight.isActiveAndEnabled || s.dead || s.transitioning || s.hazardDeath || s.hazardRespawning ||
            knight.transitionState != HeroTransitionState.WAITING_TO_TRANSITION ||
            knight.IsEnteringDream || KnightContacts.DreamReturning(knight)) return MoveBlock.Control;
        if (pd.atBench) return knight.controlReqlinquished ? MoveBlock.None : MoveBlock.Control;
        if (s.recoiling || s.recoilFrozen || s.focusing || s.spellQuake || s.casting || s.castRecoiling ||
            s.superDashing || s.superDashOnWall || s.swimming || s.inAcid) return MoveBlock.Action;
        if (knight.controlReqlinquished || !menu && !knight.acceptingInput) return MoveBlock.Control;
        if (target) return MoveBlock.None;
        if (s.attacking || s.nailCharging || s.dashing || s.shadowDashing || s.backDashing ||
            switching && (!s.onGround || KnightContacts.Invulnerable())) return MoveBlock.Action;
        return MoveBlock.None;
    }

    internal string Explain(MoveBlock reason, bool switching, bool notify = true) {
        _travelRoom?.NoteBlock(switching ? "switch-block" : "travel-block", reason);
        var label = reason switch {
            MoveBlock.Hit1 or MoveBlock.Hit2 or MoveBlock.Hit3 =>
                UiManager.Label("actionHit", 1 + (int) reason - (int) MoveBlock.Hit1),
            MoveBlock.Encounter => UiManager.Label("actionBattle"),
            MoveBlock.PartnerBattle => UiManager.Label("travelBattle"),
            MoveBlock.PartnerHit => UiManager.Label("travelHit"),
            MoveBlock.PartnerBusy => UiManager.Label("travelBusy"),
            MoveBlock.Duel => UiManager.Label("actionDuel"),
            MoveBlock.Watching => UiManager.Label("actionWatching"),
            MoveBlock.Loading => UiManager.Label("actionLoading"),
            MoveBlock.Disabled => UiManager.Label("travelOffReason"),
            MoveBlock.Landing => UiManager.Label("travelGround"),
            MoveBlock.Restricted => UiManager.Label("travelArea"),
            MoveBlock.Expired => UiManager.Label("travelExpired"),
            MoveBlock.Flower => UiManager.Label("travelFlower"),
            MoveBlock.Action => UiManager.Label("actionWait"),
            _ => UiManager.Label("actionControl")
        };
        if (notify) UiManager.InternalChatBox?.AddMessage(label);
        return label;
    }
}
