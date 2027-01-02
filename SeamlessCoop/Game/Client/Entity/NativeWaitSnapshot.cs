using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Hkmp.Game.Client.Entity.Action;
using Hkmp.Networking.Packet.Data;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using Modding;
using UnityEngine;

namespace Hkmp.Game.Client.Entity;

/// <summary>The sampled progress of native waits in one authored FSM state.</summary>
internal sealed class NativeWaitSnapshot {
    private FsmState _state;
    private ushort[] _slots = Array.Empty<ushort>();
    private NativeWaitSample[] _samples = Array.Empty<NativeWaitSample>();
    private uint _revision;
    private float _nextSample;
    private static Dictionary<FsmStateAction, NativeWaitSample> _restoring;

    // PlayMaker owns and cancels these handles. A cancelled event never publishes a cue.
    private static readonly ConditionalWeakTable<DelayedEvent, SendEventByName> Pending = new();

    private static SendEventByName _delivering;

    // Adapted from HKMultiplayerMOD EnemySync.OwnMoveBy, RunningMoveBy and
    // ResumeOwnTween (f982e76b, MIT). Only the actor's own timed, unlooped
    // movement. Never re-enter the surrounding spawn or attack setup.
    private static bool OwnMoveBy(FsmStateAction action) =>
        action is iTweenMoveBy { Enabled: true } move && move.speed.IsNone &&
        !move.time.IsNone && move.time.Value > 0f && move.loopType == iTween.LoopType.none &&
        (move.delay.IsNone || move.delay.Value <= 0f) &&
        move.Fsm.GetOwnerDefaultTarget(move.gameObject) == move.Fsm.GameObject;

    private static iTween RunningMoveBy(GameObject owner) {
        foreach (var tween in owner.GetComponents<iTween>()) {
            if (tween && tween.type == "move" && tween.method == "by") return tween;
        }
        return null;
    }

    private sealed record MoveClock(float Duration, float Elapsed, Vector3? Travel = null);
    private static readonly ConditionalWeakTable<iTween, MoveClock> Resuming = new();

    // Like DetachedFlight.ResumeTween, resume the engine's original easing
    // and clock. MoveBy translates by the difference from vector3s[3], so
    // seed that previous sample too. The transferred pose is already there.
    private static void ResumeMoveBy(On.iTween.orig_GenerateMoveByTargets orig, iTween tween) {
        orig(tween);
        if (!Resuming.TryGetValue(tween, out var sample)) return;
        Resuming.Remove(tween);
        var done = Mathf.Clamp01(sample.Elapsed / sample.Duration);
        var targets = ReflectionHelper.GetField<iTween, Vector3[]>(tween, "vector3s");
        if (sample.Travel is { } travel) {
            targets[3] = targets[0] + travel;
        } else {
            var ease = ReflectionHelper.GetField<iTween, Delegate>(tween, "ease");
            var eased = (float)ease.DynamicInvoke(0f, 1f, done);
            targets[3] = Vector3.LerpUnclamped(targets[0], targets[1], eased);
        }
        tween.time = sample.Duration;
        ReflectionHelper.SetField(tween, "runningTime", sample.Elapsed);
        ReflectionHelper.SetField(tween, "percentage", done);
    }

    internal static bool StateBoundSender(FsmStateAction action) =>
        action is SendEventByName send && !send.everyFrame && !send.delay.UsesVariable &&
        send.delay.Value >= .001f && !send.Fsm.KeepDelayedEventsOnStateExit;

    private static DelayedEvent Clock(SendEventByName send) =>
        ReflectionHelper.GetField<SendEventByName, DelayedEvent>(send, "delayedEvent");

    internal static bool AwaitNativeDelivery(SendEventByName send) {
        if (_delivering == send) return false;
        var clock = Clock(send);
        if (clock != null && !clock.Finished) Pending.GetValue(clock, _ => send);
        return true;
    }

    private static void UpdateEvent(On.HutongGames.PlayMaker.DelayedEvent.orig_Update orig, DelayedEvent clock) {
        orig(clock);
        if (clock.Finished && Pending.TryGetValue(clock, out var send)) {
            Pending.Remove(clock);
            var previous = _delivering;
            _delivering = send;
            try { FsmActionHooks.Notify(send); }
            finally { _delivering = previous; }
        }
    }

    internal NativeWaitSample? Single => _samples.Length == 1 ? _samples[0] : null;

    internal bool HasPendingEvent(int slot) =>
        _samples.Any(sample => sample.ActionIndex == slot && !sample.Finished);

    internal static void Register() {
        On.iTween.GenerateMoveByTargets += ResumeMoveBy;
        On.HutongGames.PlayMaker.DelayedEvent.Update += UpdateEvent;
        On.HutongGames.PlayMaker.Actions.SendEventByName.OnEnter += EnterSender;
        On.HutongGames.PlayMaker.Actions.WaitRandom.OnEnter += EnterRandom;
        On.HutongGames.PlayMaker.Actions.Wait.OnEnter += EnterFixed;
    }

    internal static void Deregister() {
        On.iTween.GenerateMoveByTargets -= ResumeMoveBy;
        On.HutongGames.PlayMaker.DelayedEvent.Update -= UpdateEvent;
        On.HutongGames.PlayMaker.Actions.SendEventByName.OnEnter -= EnterSender;
        On.HutongGames.PlayMaker.Actions.WaitRandom.OnEnter -= EnterRandom;
        On.HutongGames.PlayMaker.Actions.Wait.OnEnter -= EnterFixed;
    }

    internal void Capture(PlayMakerFSM fsm, EntityHostFsmData data, bool counterChanged = false) {
        var state = fsm.Fsm.ActiveState;
        var changed = _state != state || data.Types.Contains(EntityHostFsmData.Type.State);
        if (changed) {
            _state = state;
            var slots = new List<ushort>();
            if (state != null)
                for (var i = 0; i < state.Actions.Length; i++)
                    if (state.Actions[i] is Wait or WaitRandom || StateBoundSender(state.Actions[i]) ||
                        OwnMoveBy(state.Actions[i])) slots.Add(checked((ushort)i));
            _slots = slots.ToArray();
        }

        var publishCounters = counterChanged && state != null;
        if (!publishCounters && _slots.Length == 0 && (!changed || _revision == 0)) return;
        if (!publishCounters && !changed && Time.unscaledTime < _nextSample) return;
        _nextSample = Time.unscaledTime + 1f / 30;
        var waits = new List<NativeWaitSample>(_slots.Length);
        foreach (var index in _slots) {
            var action = state.Actions[index];
            if (!action.Enabled || !action.Entered) continue;
            if (action is iTweenMoveBy && RunningMoveBy(fsm.gameObject) is { } tween) {
                var elapsed = ReflectionHelper.GetField<iTween, float>(tween, "runningTime");
                waits.Add(new NativeWaitSample(index, tween.time, elapsed, elapsed >= tween.time));
            } else if (action is WaitRandom random) {
                waits.Add(new NativeWaitSample(index, ReflectionHelper.GetField<WaitRandom, float>(random, "time"),
                    ReflectionHelper.GetField<WaitRandom, float>(random, "timer"), action.Finished));
            } else if (action is SendEventByName send && Clock(send) is { } clock) {
                var duration = send.delay.Value;
                waits.Add(new NativeWaitSample(index, duration, duration - Mathf.Max(0, clock.Timer), clock.Finished));
            } else if (action is Wait fixedWait) {
                waits.Add(new NativeWaitSample(index, fixedWait.time.Value,
                    ReflectionHelper.GetField<Wait, float>(fixedWait, "timer"), action.Finished));
            }
        }
        if (!publishCounters && !changed && waits.SequenceEqual(_samples)) return;
        Publish(fsm, data, waits.ToArray());
    }

    // A disabled or transitioning FSM can have no active authored state.
    // Never narrow IndexOf's -1 to 255. Slot 255 itself is a valid wire index.
    internal static bool TryCaptureState(FsmState[] states, FsmState state, EntityHostFsmData data) {
        if (state == null) return false;
        var index = Array.IndexOf(states, state);
        if (index < 0 || index > byte.MaxValue) return false;
        data.Types.Add(EntityHostFsmData.Type.State);
        data.CurrentState = (byte)index;
        return true;
    }

    private void Publish(PlayMakerFSM fsm, EntityHostFsmData data, NativeWaitSample[] samples) {
        if (!TryCaptureState(fsm.FsmStates, fsm.Fsm.ActiveState, data)) return;
        _samples = samples;
        data.Types.Add(EntityHostFsmData.Type.Waits);
        data.WaitRevision = ++_revision;
        data.Waits = _samples;
    }

    // A selective clock must not sample the next state's unrelated timer.
    internal void End(PlayMakerFSM fsm, EntityHostFsmData data) =>
        Publish(fsm, data, Array.Empty<NativeWaitSample>());

    // The timed action belongs to the emitter, but the position and the
    // clock must follow the same pooled child. Use the emitter's authored
    // action index in that child's clock. No extra IDs or spawn-order guess.
    private int _launchSlot = -1;

    internal void BindLaunch(FsmStateAction spawn, GameObject projectile) {
        _nextSample = 0;
        _launchSlot = Array.FindIndex(spawn.State.Actions, action =>
            action is iTweenMoveBy { Enabled: true } move &&
            spawn.Fsm.GetOwnerDefaultTarget(move.gameObject) == projectile);
    }

    internal void CaptureLaunch(PlayMakerFSM fsm, EntityHostFsmData data) {
        if (_launchSlot < 0 || Time.unscaledTime < _nextSample) return;
        _nextSample = Time.unscaledTime + 1f / 30;
        if (fsm.ActiveStateName == "Orbiting" && RunningMoveBy(fsm.gameObject) is { } tween) {
            var elapsed = ReflectionHelper.GetField<iTween, float>(tween, "runningTime");
            Publish(fsm, data, new[] { new NativeWaitSample((ushort)_launchSlot, tween.time, elapsed, false) });
        } else if (_samples.Length != 0) {
            End(fsm, data);
            _launchSlot = -1;
        }
    }

    internal void ResumeLaunch(FsmState source, GameObject child) {
        if (_samples.Length != 1) return;
        var sample = _samples[0];
        if (sample.ActionIndex >= source.Actions.Length ||
            source.Actions[sample.ActionIndex] is not iTweenMoveBy { Enabled: true } move ||
            !(sample.Elapsed >= 0f && sample.Elapsed < move.time.Value) ||
            sample.Duration != move.time.Value || move.loopType != iTween.LoopType.none) return;
        // The replicated position can be one native tick ahead of or
        // behind the sampled timer. The emitter is the zero of this move.
        var travel = child.transform.position - child.transform.parent.position;
        travel.z = 0;
        if (move.space == Space.Self) travel = child.transform.InverseTransformDirection(travel);
        _launchSlot = sample.ActionIndex;
        iTween.MoveBy(child, iTween.Hash("amount", move.vector.Value, "time", sample.Duration,
            "space", move.space, "easetype", move.easeType));
        if (RunningMoveBy(child) is { } tween)
            Resuming.Add(tween, new MoveClock(sample.Duration, sample.Elapsed, travel));
    }

    internal bool Accept(EntityHostFsmData data) {
        if (data.WaitRevision <= _revision) return false;
        _revision = data.WaitRevision;
        _samples = data.Waits;
        return true;
    }

    internal void Restore(PlayMakerFSM fsm, FsmState state, FsmStateAction[] authored) {
        if (_samples.Length == 0 && fsm.Fsm.Started) {
            fsm.SetState(state.Name);
            return;
        }
        var outer = _restoring;
        _restoring = new Dictionary<FsmStateAction, NativeWaitSample>();
        foreach (var sample in _samples)
            if (sample.ActionIndex < authored.Length) _restoring[authored[sample.ActionIndex]] = sample;
        try {
            if (fsm.Fsm.Started) {
                fsm.SetState(state.Name);
            } else {
                // Start with the filtered actions. A later Unity Start would enter
                // the unfiltered state again and repeat its one-shot effects.
                ReflectionHelper.SetProperty(fsm.Fsm, nameof(fsm.Fsm.ActiveState), state);
                fsm.Fsm.Start();
            }
            foreach (var sample in _samples) {
                if (sample.Finished || sample.ActionIndex >= authored.Length ||
                    !OwnMoveBy(authored[sample.ActionIndex]) || !(sample.Duration > 0f) ||
                    !(sample.Elapsed > 0f && sample.Elapsed < sample.Duration)) continue;
                if (RunningMoveBy(fsm.gameObject) is { } tween) {
                    Resuming.Add(tween, new MoveClock(sample.Duration, sample.Elapsed));
                    break;
                }
            }
        } finally {
            _restoring = outer;
        }
    }

    private static void EnterSender(On.HutongGames.PlayMaker.Actions.SendEventByName.orig_OnEnter orig, SendEventByName send) {
        orig(send);
        if (_restoring == null || !_restoring.Remove(send, out var sample)) return;
        var clock = Clock(send);
        ReflectionHelper.SetField(clock, "timer", sample.Duration - sample.Elapsed);
        AwaitNativeDelivery(send);
    }

    private static void EnterRandom(On.HutongGames.PlayMaker.Actions.WaitRandom.orig_OnEnter orig, WaitRandom action) {
        if (_restoring == null || !_restoring.Remove(action, out var wait)) { orig(action); return; }
        ReflectionHelper.SetField(action, "time", wait.Duration);
        RestoreClock(action, wait);
    }

    private static void EnterFixed(On.HutongGames.PlayMaker.Actions.Wait.orig_OnEnter orig, Wait action) {
        if (_restoring == null || !_restoring.Remove(action, out var wait)) { orig(action); return; }
        // Wait reads its authored time variable on each native update.
        RestoreClock(action, wait);
    }

    private static void RestoreClock<T>(T action, NativeWaitSample wait) where T : FsmStateAction {
        ReflectionHelper.SetField(action, "timer", wait.Elapsed);
        ReflectionHelper.SetField(action, "startTime", FsmTime.RealtimeSinceStartup - wait.Elapsed);
        if (wait.Finished) action.Finish();
    }
}
