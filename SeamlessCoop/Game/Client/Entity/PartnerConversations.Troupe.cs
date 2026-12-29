// Adapted from HKMultiplayerMOD f982e76b FsmStateSync.PrepareCopy,
// TargetsHeroOrDialogue and PartnerConversations (MIT). See THIRD_PARTY.md.
using System;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Packet.Data;
using Hkmp.Ui;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class PartnerTools {
    internal PlayMakerFSM Tent;
    private PlayMakerFSM _ritual, _approach;
    private Collider2D _range;
    private string _sentStage, _seenStage;
    private ClientPlayerData _performer;
    private float _repeatStage, _stageUntil;

    // The first meeting uses this very trigger, but Check sends later
    // visitors to Absent. Leave the performance and every world flag alone.
    private void CollectGrimmchild(EntityManager manager, HeroController hero, PlayerData pd) {
        if (!GrimmchildGift.StageOpen(pd.metGrimm, pd.troupeInTown, pd.grimmChildLevel,
                pd.defeatedNightmareGrimm, pd.destroyedNightmareLantern) ||
            _performer != null || !Tent.isActiveAndEnabled || Tent.ActiveStateName != "Absent" ||
            manager.Boss.ActiveEncounter || SessionMenu.Spectator?.Watching != null ||
            !SaveManager.CanSettleReward() || !hero.acceptingInput || hero.controlReqlinquished ||
            !Tent.TryGetComponent<Collider2D>(out var stage) || !stage.isActiveAndEnabled ||
            !hero.TryGetComponent<Collider2D>(out var body) || !body.isActiveAndEnabled ||
            !stage.Distance(body).isOverlapped) return;

        GrimmchildGift.Grant(pd);
        UiManager.InternalChatBox?.AddMessage(CharmName(40, 0));
    }

    internal void WatchRitual(PlayMakerFSM control) {
        _ritual = control;
        _approach = PlayMakerFSM.FindFsmOnGameObject(control.gameObject, "Approach");
        _range = control.transform.Find("Approach Range")?.GetComponent<Collider2D>();
    }

    // Approach only reveals the NPC. Trigger it with the same native range
    // for a real Knight, never from a page, notification or observed body.
    private void Approach() {
        if (!_range || !_range.isActiveAndEnabled || !_approach || _approach.ActiveStateName != "Idle" ||
            _ritual.ActiveStateName != "Idle") return;
        foreach (var member in _members.Values) {
            if (member.LiveBody is not { } body || !_range.Distance(body).isOverlapped) continue;
            _approach.SendEvent("HERO ENTER");
            return;
        }
    }

    // These two automatic introductions are already playing if another
    // living speaker is inside this same native trigger. Never intercept
    // a choice, a personal conversation or Battle Ready / admission.
    internal bool WatchingIntroduction(Trigger2dEvent action) =>
        Tent && action.Fsm == Tent.Fsm && action.State.Name is "Meet Ready" or "1st Ready" &&
        action.sendEvent?.Name == "ENTER" && _performer?.LiveBody is { } speaker &&
        Tent.TryGetComponent<Collider2D>(out var trigger) && trigger.Distance(speaker).isOverlapped;

    // Share a compact view of the live performance, including the opening
    // before the first line. Existing page delivery and its visit checks take
    // priority. A late listener can catch up without starting another scene.
    private void UpdateStage(float now) {
        var stage = Tent ? Tent : _ritual;
        if (_performer != null && (!stage || !stage.isActiveAndEnabled || !_performer.IsInLocalScene ||
            Player(_performer.Id) != _performer || now >= _stageUntil || _ritual && !Listening(_ritual))) ClearStage();
        if (!stage || !stage.isActiveAndEnabled || now < _nextPage || _pendingPage != null) return;
        if (_ritual) Approach();
        var state = stage.ActiveStateName;
        if (state == _sentStage && (now < _repeatStage || state is "End" or "Battle Start" or "Retreat")) return;
        var cue = Array.IndexOf(Tent ? PartnerData.TentCues : PartnerData.RitualCues, state);
        if (cue < 0) return;
        if (_ritual) cue += PartnerData.TentCues.Length;
        if (_performer != null) ClearStage();
        _sentStage = state;
        _repeatStage = now + 2f;
        _nextPage = now + .08f;
        Send(ObservationId.Dialogue, [PartnerData.Stage, (byte) cue]);
    }

    private void ShowStage(ClientPlayerData from, string state) {
        if (!Tent || !Tent.isActiveAndEnabled || _performer != null && _performer != from ||
            Tent.ActiveStateName is not ("Meet Ready" or "1st Ready" or "Battle Ready" or "Absent")) return;
        if (state is "End" or "Battle Start" or "Tele Poof") {
            ClearStage();
            return;
        }
        _stageUntil = Time.unscaledTime + 6f;
        if (_seenStage == state) return;
        _performer = from;
        _seenStage = state;
        if (state is not ("Spotlight Anim" or "Sting" or "Tele SFX" or "Tele SFX 2" or
            "Tele SFX 3" or "Tele SFX 4" or "Tele Out Anim") &&
            !state.StartsWith("Grimm Appear", StringComparison.Ordinal) &&
            Tent.transform.Find("Grimm NPC") is { } actor && !actor.gameObject.activeSelf)
            PlayStage("Grimm Appear");
        PlayStage(state);
    }

    // The visiting Knight keeps their own access to Jiji. Project only
    // her performance, never Yes, the camera, the Shade, a collider or a
    // retreat that would hide their personal service.
    private void ShowRitual(ClientPlayerData from, string name) {
        if (!Listening(_ritual) || _performer != null && _performer != from ||
            !_approach || _approach.ActiveStateName != "Activate") return;
        if (name == "Retreat") {
            ClearStage();
            return;
        }
        _stageUntil = Time.unscaledTime + 6f;
        if (_seenStage == name || _ritual.Fsm.GetState(name) is not { } state) return;
        _performer = from;
        _seenStage = name;
        PlayLineVoice(_ritual, state);
        PlayActorParticles(_ritual, state);
        foreach (var cue in state.Actions) {
            if (!cue.Enabled) continue;
            switch (cue) {
                case Tk2dPlayAnimation play:
                    Action.EntityFsmActions.PlayRemoteClip(_ritual.gameObject, play.clipName.Value);
                    break;
                case Tk2dPlayAnimationWithEvents anim:
                    Action.EntityFsmActions.PlayRemoteClip(_ritual.gameObject, anim.clipName.Value);
                    break;
            }
        }
    }

    private void ClearStage() {
        if (_performer != null && _ritual && _ritual.gameObject.activeInHierarchy) {
            foreach (var source in _ritual.GetComponentsInChildren<ParticleSystem>())
                if (source.name is "Pt Floor" or "Pt Trail" && source.isPlaying) source.Stop();
            if (Listening(_ritual)) Action.EntityFsmActions.PlayRemoteClip(_ritual.gameObject, "Idle");
        }
        if (_performer != null && Tent && Tent.gameObject.activeInHierarchy &&
            Tent.ActiveStateName is "Meet Ready" or "1st Ready" or "Battle Ready" or "Absent") {
            PlayStage("Tele Poof");
            Tent.transform.Find("Grimm NPC").gameObject.SetActive(false);
            Tent.transform.Find("Grimm Hand").gameObject.SetActive(false);
            foreach (var source in Tent.GetComponentsInChildren<AudioSource>())
                if (source.name is "Loop Drumroll" or "Loop Rumble") source.Stop();
        }
        _performer = null;
        _seenStage = null;
    }

    // Use the scene's sprites, spotlights and audio. Never enter another
    // player's FSM, run its dialogue, change gates or control the Knight.
    private void PlayStage(string name) {
        var state = Array.Find(Tent.FsmStates, s => s.Name == name);
        if (state == null) return;
        foreach (var action in state.Actions) {
            if (!action.Enabled) continue;
            switch (action) {
                case Tk2dPlayAnimation anim when Tent.Fsm.GetOwnerDefaultTarget(anim.gameObject) is { } target &&
                    target.transform.IsChildOf(Tent.transform):
                    Action.EntityFsmActions.PlayRemoteClip(target, anim.clipName.Value);
                    break;
                case Tk2dPlayAnimationWithEvents play when Tent.Fsm.GetOwnerDefaultTarget(play.gameObject) is { } actor &&
                    actor.transform.IsChildOf(Tent.transform):
                    Action.EntityFsmActions.PlayRemoteClip(actor, play.clipName.Value);
                    break;
                case ActivateGameObject activate when Tent.Fsm.GetOwnerDefaultTarget(activate.gameObject) is { } prop &&
                    prop.name is "Grimm NPC" or "Grimm Hand" or "Grimm_teleport_effect" or "Grimm_teleport_effect2":
                case SendEventByName send when send.sendEvent.Value is "UP" or "DOWN":
                case ActivateAllChildren when name == "Spotlight Anim":
                case AudioPlaySimple when name == "Spotlight Anim":
                case AudioStop:
                case AudioPlayerOneShotSingle:
                    action.OnEnter();
                    break;
            }
        }
    }
}
