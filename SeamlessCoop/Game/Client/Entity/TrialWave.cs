using System;
using System.Collections.Generic;
using Hkmp.Util;
using HutongGames.PlayMaker.Actions;
using Modding;
using UnityEngine;

namespace Hkmp.Game.Client.Entity;

// The arena's one-shot PlayMaker bodies do not have Deepnest's BigCentipede
// driver. The Battle Control state names its group and owns its launch clock.
internal sealed class TrialWave {
    private sealed record Runner(PlayMakerFSM Control, Rigidbody2D Body, Vector2 Origin, Vector2 Direction,
        float Speed, float Delay, float Exit);

    private readonly Dictionary<string, List<Runner>> _groups = new();
    private string _aligned;

    internal TrialWave(GameObject controller) {
        var waves = controller.transform.Find("Waves");
        if (!waves) return;
        foreach (Transform group in waves) {
            if (!IsWave(group.name)) continue;
            var runners = new List<Runner>();
            foreach (Transform child in group) {
                var fsm = child.gameObject.LocateMyFSM("Big Centipede");
                if (!fsm || !child.TryGetComponent<Rigidbody2D>(out var body)) continue;
                // The root is scaled. The native GetPosition, comparisons and
                // velocity all use world units. Keep the moving tail until End.
                var speed = fsm.FsmVariables.FindFsmFloat("Move Speed").Value;
                var exit = Vector2.Distance(child.position, child.Find("Exit").position);
                var burrow = fsm.GetFirstAction<FloatCompare>("Burrowing Right").tolerance.Value +
                    speed * fsm.FsmVariables.FindFsmFloat("Burrow Time").Value;
                runners.Add(new Runner(fsm, body, child.position, child.right, speed,
                    fsm.FsmVariables.FindFsmFloat("Delay").Value, exit + burrow));
            }
            _groups.Add(group.name, runners);
        }

        // Garpedes 2 is still moving when Battle Control launches Garpedes 3.
        // On admission into a consecutive group, advance its predecessor too.
        var battle = controller.LocateMyFSM("Battle Control");
        foreach (var group in _groups) {
            var next = battle.GetState(group.Key).Transitions[0].ToState;
            if (!_groups.TryGetValue(next, out var following)) continue;
            var lead = battle.GetFirstAction<Wait>(group.Key).time.Value;
            foreach (var runner in group.Value) following.Add(runner with { Delay = runner.Delay - lead });
        }
    }

    internal static bool IsWave(string state) => state?.StartsWith("Garpedes ", StringComparison.Ordinal) == true;

    // Inspired by HKMultiplayerMOD HazardSync.SetPhase (206fa68, MIT).
    // Seek a cold copy once. A body past its exit must never start again.
    internal static bool Travel(float elapsed, float delay, float speed, float exit, out float distance) {
        distance = System.Math.Max(0, elapsed - delay) * speed;
        return elapsed >= 0 && speed > 0 && distance < exit;
    }

    internal void Resume(string state, NativeWaitSnapshot clock) {
        if (state == null || state == _aligned || clock.Single is not { Finished: false } sample ||
            !_groups.TryGetValue(state, out var runners)) return;
        var elapsed = sample.Elapsed;
        if (!(elapsed >= 0 && elapsed < sample.Duration)) return;
        var ready = true;
        foreach (var runner in runners) {
            var fsm = runner.Control;
            if (!Travel(elapsed, runner.Delay, runner.Speed, runner.Exit, out var distance)) {
                // Native activation can include a body that had already ended
                // when the new owner took over. Do not restart it at the entry.
                if (fsm.gameObject.activeSelf) fsm.gameObject.SetActive(false);
                continue;
            }
            if (!fsm.gameObject.activeSelf) fsm.gameObject.SetActive(true);
            // Init binds and samples Entry and Exit from the original pose.
            // Never move before the authored start actions have finished.
            var current = fsm.ActiveStateName;
            if (current == "Delay") {
                var delay = fsm.GetFirstAction<Wait>("Delay");
                ReflectionHelper.SetField(delay, "timer", Mathf.Min(elapsed, delay.time.Value));
                if (elapsed <= runner.Delay) continue;
                // Init already sent START to the segments. Seek before the first
                // native movement step, then check once more at full velocity.
                ready = false;
            } else if (current is null or "" or "Init") {
                ready = false;
                continue;
            } else if (current == "Check Dir") {
                ready = false;
            } else if (!current.StartsWith("Moving ", StringComparison.Ordinal)) {
                continue;
            }
            var target = runner.Origin + runner.Direction * distance;
            if (Vector2.Distance(target, runner.Body.position) > 2 * runner.Speed * Time.fixedDeltaTime)
                runner.Body.position = target;
        }
        if (ready) _aligned = state;
    }
}
