using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Entity.Action;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client.Entity; 

/// <summary>
/// Class that manages initializing client-side entities to ensure they have correct references within FSM actions
/// to game objects (such as child objects).
/// </summary>
internal static class EntityInitializer {
    /// <summary>
    /// Array of state names that indicates that it is a initializing state.
    /// </summary>
    private static readonly string[] InitStateNames = {
        "init",
        "initiate",
        "initialise",
        "initialize",
        "dormant",
        "pause",
        "init pause",
        "deparents",
        "opened" // For battle gates
    };

    internal static bool IsInitState(string name) => InitStateNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Array of types that should be removed from client-side enemies so it doesn't interfere with remote behaviour.
    /// </summary>
    private static readonly Type[] ToRemoveTypes = {
        // Crawler.Start sets gravity and SpinSelfSimple.DoSpin reads velocity.
        // These drivers belong to the simulator together with the removed body.
        typeof(Crawler),
        typeof(SpinSelfSimple),
        typeof(Walker),
        typeof(Rigidbody2D),
        typeof(BigCentipede)
    };

    /// <summary>
    /// Array of types of actions that should be skipped during initialization. 
    /// </summary>
    private static readonly Type[] ToSkipTypes = {
        typeof(Tk2dPlayAnimation),
        typeof(ActivateAllChildren),
        // Initialization has no action payload. Only the live action supplies these values.
        typeof(SetFsmBool),
        typeof(SetVelocity2d),
        typeof(SetCollider) // TODO: test whether this has effects on other entities during host transfer (this was added for battle gates)
    };

    // Adapted from HKMultiplayerMOD EnemySync.FillStartLookups (MIT).
    // Idle can be the start state. Restore only local references there,
    // never its timers or attack entry. See Galien Hammer/Attack/Self.
    internal static void FillStartLookups(PlayMakerFSM fsm) {
        if (IsInitState(fsm.Fsm.StartState)) return;
        var start = fsm.Fsm.GetState(fsm.Fsm.StartState);
        if (start != null) FillLookups(fsm, start);
    }

    private static void FillLookups(PlayMakerFSM fsm, FsmState start) {
        foreach (var action in start.Actions) {
            if (action == null || !action.Enabled) continue;
            switch (action) {
                case GetOwner owner when owner.storeGameObject != null && !owner.storeGameObject.Value:
                    owner.storeGameObject.Value = fsm.gameObject;
                    break;
                case GetParent parent when parent.storeResult != null && !parent.storeResult.Value:
                case GetChild child when child.storeResult != null && !child.storeResult.Value:
                case FindChild find when find.storeResult != null && !find.storeResult.Value:
                    action.Init(start);
                    EntityFsmActions.ApplyNetworkDataFromAction(null, action);
                    break;
            }
        }
    }

    // A scripted entrance may also be named Init. Corpse Zote Boss, for example,
    // freezes the game and takes the Knight's controls until Land. Only the real
    // state transition may start that sequence, never construction or promotion.
    private static bool TakesHeroControl(FsmState state) {
        foreach (var action in state.Actions) {
            if (action is SendMessage { Enabled: true } send && send.gameObject.GameObject?.Name == "Hero" &&
                send.functionCall.FunctionName == nameof(HeroController.RelinquishControl)) return true;
        }
        return false;
    }

    /// <summary>
    /// Initialize the FSM of a client entity by finding initialize states and executing the actions in those states.
    /// </summary>
    /// <param name="fsm">The FSM to initialize.</param>
    public static void InitializeFsm(PlayMakerFSM fsm, bool restoreComponentBindings = false, GameObject detachedOwner = null) {
        // Create a list of states to initialize later
        var statesToInit = new List<FsmState>();
        // Keep track of the indices where the individual initialization states begin in our final list
        var indices = new int[InitStateNames.Length];

        CheckPreProcessFsm(fsm);

        // Go over each state in the FSM
        foreach (var state in fsm.FsmStates) {
            var stateName = state.Name.ToLower();
            var index = Array.IndexOf(InitStateNames, stateName);
            // Check if it is a "init" state
            if (index == -1) {
                continue;
            }

            // Then insert it at the correct index according to our tracked indices
            statesToInit.Insert(indices[index], state);
            // Increase all indices that come after, since we inserted something before
            for (var i = index; i < indices.Length; i++) {
                indices[i]++;
            }
        }

        // Now we can loop over the states in the same order as our "InitStateNames" array
        foreach (var state in statesToInit) {
            if (TakesHeroControl(state)) {
                FillLookups(fsm, state);
                continue;
            }
            Logger.Debug($"Found initialization state: {state.Name}, executing actions");

            // Go over each action and try to execute it by applying empty data to it
            foreach (var action in state.Actions) {
                if (!action.Enabled) {
                    continue;
                }

                // The orbit is an independent registered spawn. Its owner and
                // its promoted copy both receive that same slot from SpawnEntity.
                if (fsm.FsmName == "Shield Attack" && action is CreateObject or SetParent) continue;
                if (ToSkipTypes.Contains(action.GetType())) {
                    continue;
                }

                if (!(restoreComponentBindings && action is GetComponent) && !EntityFsmActions.SupportedActionTypes.Contains(action.GetType())) {
                    continue;
                }

                if (action.Fsm == null) {
                    Logger.Error($"FSM in action for state '{state.Name}', action '{action.GetType()}' is null");
                    continue;
                }

                Logger.Debug($"  Executing action {action.GetType()} for initialization");

                // GetComponent.OnUpdate performs only the native object binding.
                // Object references belong to this instance and aren't in the wire snapshot.
                // HKMultiplayerMOD EnemySync.FillStartLookups (MIT). The
                // parent can already have been detached before promotion.
                // The following native GetChild needs its original Home.
                if (detachedOwner && action is GetParent parent && parent.storeResult != null) {
                    var child = fsm.Fsm.GetOwnerDefaultTarget(parent.gameObject);
                    parent.storeResult.Value = !child ? null :
                        child.transform.parent ? child.transform.parent.gameObject : detachedOwner;
                } else if (action is GetComponent binding) {
                    binding.OnUpdate();
                } else {
                    EntityFsmActions.ApplyNetworkDataFromAction(null, action);
                }
            }
        }
    }

    /// <summary>
    /// Remove all types that should be removed from a client-side entity object.
    /// </summary>
    /// <param name="gameObject">The game object on which to remove the types.</param>
    public static void RemoveClientTypes(GameObject gameObject) {
        foreach (var type in ToRemoveTypes) {
            var component = gameObject.GetComponent(type);
            if (component != null) {
                UnityEngine.Object.Destroy(component);
            }
        }
    }

    /// <summary>
    /// Check whether the given FSM needs to be pre-processed by doing a loop over all states and actions to see if
    /// any references to the FSM are missing, which causes issues if we want to hook or initialize the FSM.
    /// </summary>
    /// <param name="fsm">The PlayMaker FSM to check and potentially pre-process.</param>
    public static void CheckPreProcessFsm(PlayMakerFSM fsm) {
        foreach (var state in fsm.FsmStates) {
            if (state.Fsm == null) {
                Logger.Debug($"Reference to FSM in state '{state.Name}' was null, pre-processing FSM...");
                fsm.Preprocess();
                break;
            }

            var wasPreProcessed = false;
            foreach (var action in state.Actions) {
                if (action.Fsm == null) {
                    Logger.Debug($"Reference to FSM in action '{action.GetType()}' in state '{state.Name}' was null, pre-processing FSM...");
                    fsm.Preprocess();
                    wasPreProcessed = true;
                    break;
                }
            }

            if (wasPreProcessed) {
                break;
            }
        }
    }
}
