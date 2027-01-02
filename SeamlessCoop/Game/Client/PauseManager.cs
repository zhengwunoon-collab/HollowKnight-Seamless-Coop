using System;
using System.Collections;
using GlobalEnums;
using Hkmp.Api.Client;
using Hkmp.Networking.Client;
using Hkmp.Ui;
using Modding;
using UnityEngine;

namespace Hkmp.Game.Client;

/// <summary>
/// Handles pause related things to prevent player being invincible in pause menu while connected to a server.
/// </summary>
internal class PauseManager : IPauseManager {
    /// <summary>
    /// The net client instance.
    /// </summary>
    private readonly NetClient _netClient;
    
    /// <inheritdoc />
    public event Action<float> SetTimeScaleEvent;

    public PauseManager(NetClient netClient) {
        _netClient = netClient;
    }

    /// <summary>
    /// Registers the required method hooks.
    /// </summary>
    public void RegisterHooks() {
        On.GameManager.SetPausedState += GameManagerOnSetPausedState;

        On.HeroController.TakeDamage += AfterImpact;
        On.HeroController.Pause += HeroControllerOnPause;
        On.HeroController.FixedUpdate += HeroControllerOnFixedUpdate;
        On.TransitionPoint.TryDoTransition += TransitionPointOnTryDoTransition;
        On.HeroController.DieFromHazard += HeroControllerOnDieFromHazard;

        ModHooks.BeforePlayerDeadHook += OnDeath;
    }

    /// <summary>
    /// Deregisters the required method hooks.
    /// </summary>
    public void DeregisterHooks() {
        On.GameManager.SetPausedState -= GameManagerOnSetPausedState;

        On.HeroController.TakeDamage -= AfterImpact;
        On.HeroController.Pause -= HeroControllerOnPause;
        On.HeroController.FixedUpdate -= HeroControllerOnFixedUpdate;
        On.TransitionPoint.TryDoTransition -= TransitionPointOnTryDoTransition;
        On.HeroController.DieFromHazard -= HeroControllerOnDieFromHazard;

        ModHooks.BeforePlayerDeadHook -= OnDeath;
    }

    // Adapted from HKMultiplayerMOD PauseKeepsRunning (999e9563, MIT, Yesid Robayo).
    // The native menu coroutine can pause after the initiating input callback has returned.
    private void GameManagerOnSetPausedState(On.GameManager.orig_SetPausedState orig, global::GameManager self, bool value) {
        orig(self, value);
        if (value && _netClient.IsConnected) {
            SetTimeScale(1f);
        }
    }

    /// <summary>
    /// Callback method for when the player dies.
    /// If we are paused while the player dies, the game enters a state where the cursor is visible
    /// while not in the pause menu, but not being able to give any input apart from opening the pause menu.
    /// Therefore, we unpause immediately before dying to prevent this.
    /// </summary>
    private void OnDeath() {
        ImmediateUnpauseIfPaused();
    }

    /// <summary>
    /// Callback method for the HeroController#DieFromHazard method.
    /// If we have a hazard respawn while in the pause menu it soft-locks the menu, so we unpause it first.
    /// </summary>
    /// <param name="orig">The original method.</param>
    /// <param name="self">The HeroController instance.</param>
    /// <param name="hazardType">The type of hazard the player dies from.</param>
    /// <param name="angle">The angle of entering the hazard.</param>
    /// <returns>An enumerator for the coroutine.</returns>
    private IEnumerator HeroControllerOnDieFromHazard(On.HeroController.orig_DieFromHazard orig,
        HeroController self, HazardType hazardType, float angle) {
        ImmediateUnpauseIfPaused();

        return orig(self, hazardType, angle);
    }

    // PauseKeepsRunning (HKMultiplayerMOD a0957f8, MIT, Yesid Robayo). Both Enter
    // and Stay call this. Only the real hero may dismiss a live pause at an exit.
    private void TransitionPointOnTryDoTransition(On.TransitionPoint.orig_TryDoTransition orig,
        TransitionPoint self, Collider2D obj) {
        if (!self.isADoor && obj.gameObject.layer == 9 && _netClient.IsConnected &&
            global::GameManager.instance.isPaused && obj.attachedRigidbody &&
            obj.attachedRigidbody.gameObject == HeroController.instance.gameObject) {
            ImmediateUnpauseIfPaused();
        }

        orig(self, obj);
    }

    private void AfterImpact(On.HeroController.orig_TakeDamage orig, HeroController hero, GameObject source,
        GlobalEnums.CollisionSide side, int damage, int hazard) {
        var data = PlayerData.instance;
        var health = data.health + data.healthBlue;
        orig(hero, source, side, damage, hazard);
        if (_netClient.IsConnected && hero == HeroController.UnsafeInstance && !PlayableHero.Body &&
            damage > 0 && data.health + data.healthBlue < health)
            Entity.KnightCombat.Instance.Damaged();
    }

    private void HeroControllerOnPause(On.HeroController.orig_Pause orig, HeroController self) {
        // Retain native PauseInput, audio, JumpReleased and the saved direction for UnPauseInput.
        orig(self);
        if (!_netClient.IsConnected || self.controlReqlinquished) return;
        self.move_input = 0f;
        self.vertical_input = 0f;
        StopHorizontalInput(self);
    }

    private void HeroControllerOnFixedUpdate(On.HeroController.orig_FixedUpdate orig, HeroController self) {
        orig(self);

        // Pausing retains run velocity. Dash also writes it back every physics step.
        if (self.cState.dashing && _netClient.IsConnected &&
            (global::GameManager.instance.isPaused || UiManager.InternalChatBox.HoldsMovement)) {
            StopHorizontalInput(self);
        }
    }

    private static void StopHorizontalInput(HeroController self) {
        var state = self.cState;
        if (self.controlReqlinquished || state.dead || state.transitioning || state.recoiling ||
            state.recoilingLeft || state.recoilingRight) return;
        var body = self.GetComponent<Rigidbody2D>();
        var velocity = body.linearVelocity;
        if (velocity.x != 0f) body.linearVelocity = new Vector2(0f, velocity.y);
    }

    /// <summary>
    /// Unpauses the game immediately if it was paused.
    /// </summary>
    private static void ImmediateUnpauseIfPaused() {
        if (UIManager.instance != null) {
            if (UIManager.instance.uiState.Equals(UIState.PAUSED)) {
                var gm = global::GameManager.instance;

                ReflectionHelper.GetField<global::GameManager, GameCameras>(gm, "gameCams").ResumeCameraShake();
                gm.inputHandler.PreventPause();
                gm.actorSnapshotUnpaused.TransitionTo(0f);
                gm.isPaused = false;
                gm.ui.AudioGoToGameplay(0.2f);
                gm.ui.SetState(UIState.PLAYING);
                gm.SetState(GameState.PLAYING);
                if (HeroController.instance != null) {
                    HeroController.instance.UnPause();
                }

                MenuButtonList.ClearAllLastSelected();
                gm.inputHandler.AllowPause();
            }
        }
    }

    /// <summary>
    /// Sets the time scale similarly to the method GameManager#SetTimeScale.
    /// </summary>
    /// <param name="timeScale">The new time scale.</param>
    public void SetTimeScale(float timeScale) {
        timeScale = timeScale > 0.00999999977648258 ? timeScale : 0.0f;
        TimeController.GenericTimeScale = timeScale;
        SetTimeScaleEvent?.Invoke(timeScale);
    }
}
