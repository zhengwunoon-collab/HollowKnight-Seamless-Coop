using System;
using System.Linq;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace Hkmp.Game.Client.Entity; 

/// <summary>
/// Snapshot of FSM that includes current state and current values for all FSM variables.
/// Used to check for any changes in state/variables to network with the server.
/// </summary>
internal class FsmSnapshot {
    internal bool Stagger { get; set; }
    internal bool Resample { get; set; }

    // HKMultiplayerMOD EnemySync.Reference / Resolve (f982e76b, MIT).
    // The controller's FindChild actions enumerate the fixed local roles.
    // Never put instance IDs, object paths, or a peer's Hero on the wire.
    private GameObject[] _children;
    internal bool TracksChildren => _children != null;
    internal bool HasExtraInts => Stagger || TracksChildren;

    internal int BindChildren(PlayMakerFSM fsm) {
        var children = fsm.FsmStates.SelectMany(state => state.Actions)
            .OfType<FindChild>().Where(find => find.Enabled)
            .Select(find => fsm.transform.Find(find.childName.Value)?.gameObject).ToArray();
        if (children.Length == 0) return 0;
        _children = children;
        return fsm.FsmVariables.GameObjectVariables.Length;
    }

    internal bool CaptureChildren(PlayMakerFSM fsm) {
        var slots = fsm.FsmVariables.GameObjectVariables;
        var offset = fsm.FsmVariables.IntVariables.Length;
        var changed = false;
        for (var i = 0; i < slots.Length; i++) {
            var obj = slots[i].Value;
            // Zero leaves a local binding (e.g. Self) alone. A null is
            // significant after death, even when the local copy still exists.
            var value = obj ? Array.IndexOf(_children, obj) + 1 : -1;
            if (Ints[offset + i] == value) continue;
            Ints[offset + i] = value;
            changed = true;
        }
        return changed;
    }

    internal void RestoreChildren(PlayMakerFSM fsm) {
        var slots = fsm.FsmVariables.GameObjectVariables;
        var offset = fsm.FsmVariables.IntVariables.Length;
        for (var i = 0; i < slots.Length; i++) {
            var value = Ints[offset + i];
            if (value == -1) slots[i].Value = null;
            if (value > 0 && value <= _children.Length) slots[i].Value = _children[value - 1];
        }
    }

    internal NativeWaitSnapshot Waits { get; } = new();

    /// <summary>
    /// The name of the current (or last) state of the FSM.
    /// </summary>
    public string CurrentState { get; set; }
    
    /// <summary>
    /// Dictionary of names of float variables and corresponding (current/last) value.
    /// </summary>
    public float[] Floats { set; get; }
    /// <summary>
    /// Dictionary of names of int variables and corresponding (current/last) value.
    /// </summary>
    public int[] Ints { set; get; }
    /// <summary>
    /// Dictionary of names of bool variables and corresponding (current/last) value.
    /// </summary>
    public bool[] Bools { set; get; }
    /// <summary>
    /// Dictionary of names of string variables and corresponding (current/last) value.
    /// </summary>
    public string[] Strings { set; get; }
    /// <summary>
    /// Dictionary of names of vector2 variables and corresponding (current/last) value.
    /// </summary>
    public Vector2[] Vector2s { set; get; }
    /// <summary>
    /// Dictionary of names of vector3 variables and corresponding (current/last) value.
    /// </summary>
    public Vector3[] Vector3s { set; get; }
}
