// HKMultiplayerMOD f982e76b, TramWaits and StagTogether (MIT, see THIRD_PARTY.md).
// Native prompts, controls and passenger transitions stay local. Reconcile
// only the vehicle with the position committed by a caller or passenger.
using UnityEngine;

namespace Hkmp.Game.Client.Entity;

internal static class TramWaits {
    private const float CheckInterval = 0.25f;

    private const float LostConvoGrace = 0.5f;

    private const float StationGrace = 0.5f;

    private const float ConsoleGrace = 1.5f;

    private const string ArriveEvent = "TRAM ARRIVE";
    private const string ConvoEndEvent = "CONVO END";
    private const string PromptFsm = "npc_control";
    private const string PromptWaiting = "Convo Start";
    private const string CallBoxName = "Tram Call Box";
    private const string CallBoxFsm = "Conversation Control";
    private const string CallBoxWaiting = "Stop Shake";
    private const string CallBoxCalled = "Tram Called";
    private const string StationTramName = "Tram Main";
    private const string StationTramFsm = "Tram Control";
    private const string InsideTramName = "Tram Control";
    private const string InsideTramFsm = "Control";
    private const string InsideTramIdle = "Idle";
    private const string ConsoleFsm = "Control";
    private const string ConsoleWaiting = "Send Event";

    private static readonly string[] Stations = { "Crossroads_46", "Crossroads_46b", "Abyss_03", "Abyss_03_b", "Abyss_03_c" };
    private static readonly string[] Insides = { "Room_Tram", "Room_Tram_RG" };
    private static readonly string[] ConsolePaths = { "Tram Console L/Inspect Region", "Tram Console R/Inspect Region" };

    private static readonly string[] TramHereStates = { "Closed", "Opened", "Door Open", "Arrived" };

    private sealed class Talker {
        public string Path;
        public string ConvoFsm;
        public PlayMakerFSM Prompt;
        public PlayMakerFSM Convo;

        public string LastConvoState;

        public bool WasAsking;

        public float LostSince = -1f;
    }

    private const float DepartGrace = 1.5f;

    private const float ArriveDelay = 3.5f;


    private const float DoorShift = 3.47f;

    private const float DoorTime = 0.6f;
    private const float DepartTime = 4f;

    private const float DepartDistance = 40f;

    private const string CallTramEvent = "CALL TRAM";
    private const string TramAwayState = "Away";
    private const string CallBoxAway = "Tram Away";
    private const string CallBoxHere = "Tram Here";

    private static string _scene;
    private static bool _station;
    private static bool _inside;
    private static float _nextCheck;
    private static PlayMakerFSM _tram;
    private static Talker[] _talkers = { };
    private static float _waitingSince = -1f;

    private static float _mismatchSince = -1f;
    private static float _departStart = -1f;

    private static float _departDir;
    private static Vector3 _departFrom;
    private static Transform _door;
    private static Vector3 _doorFrom;

    private static PlayMakerFSM _stag, _exit, _arriving;

    private static PlayMakerFSM _console;
    private static bool _expired;

    // All five station gates are children of Tram Main. Away moves the car
    // and deactivates door_tram, which makes EnterHero's child lookup fail.
    // Let the arriving Knight finish using that gate before Init reads the
    // shared position. Never delay another visitor or write a position here.
    internal static bool DeferStation(HutongGames.PlayMaker.Fsm fsm) {
        if (fsm.Name != StationTramFsm || fsm.ActiveStateName != "Pause" ||
            fsm.GameObject.name != StationTramName || System.Array.IndexOf(Stations, fsm.GameObject.scene.name) < 0)
            return false;
        if (_arriving == fsm.FsmComponent) return true;
        var gm = global::GameManager.instance;
        if (!gm || gm.entryGateName != "door_tram" ||
            !gm.IsInSceneTransition && gm.gameState != GlobalEnums.GameState.ENTERING_LEVEL) return false;
        var pd = PlayerData.instance;
        var vars = fsm.FsmComponent.FsmVariables;
        if (pd.GetInt(vars.FindFsmString("PD Position Int").Value) == vars.FindFsmInt("Station Position").Value &&
            pd.GetBool(vars.FindFsmString("PD Opened Bool").Value)) return false;
        _arriving = fsm.FsmComponent;
        gm.OnFinishedEnteringScene += Arrived;
        gm.UnloadingLevel += CancelArrival;
        return true;
    }

    private static void CancelArrival() {
        var gm = global::GameManager.instance;
        gm.OnFinishedEnteringScene -= Arrived;
        gm.UnloadingLevel -= CancelArrival;
        _arriving = null;
    }

    private static void Arrived() {
        var tram = _arriving;
        CancelArrival();
        if (tram && tram.isActiveAndEnabled && tram.ActiveStateName == "Pause") tram.SetState("Init");
    }

    private enum Cabin { Wait, AtStation, Depart }

    // A door which already accepted this Knight owns the exit. Otherwise
    // the received destination commits the ride even before the next poll.
    private static Cabin ActionFor(string door, string tram, int shown, int position) {
        if (door is "WP Door?" or "Audio Snapshots" or "Send Compass Event" or "Enter Anim?" or
            "Enter" or "Change Scene" || tram != InsideTramIdle) return Cabin.Wait;
        return shown == position ? Cabin.AtStation : Cabin.Depart;
    }

    private static Cabin CabinAction(out int direction) {
        direction = 0;
        var gm = global::GameManager.instance;
        if (!_tram || !gm || gm.IsInSceneTransition || PlayerData.instance == null) return Cabin.Wait;
        var shown = _tram.FsmVariables.FindFsmInt("Tram Position");
        if (shown == null) return Cabin.Wait;
        var position = PlayerData.instance.GetInt(PositionField);
        direction = position - shown.Value;
        return ActionFor(_exit ? _exit.ActiveStateName : null, _tram.ActiveStateName, shown.Value, position);
    }

    internal static bool Intercept(HutongGames.PlayMaker.FsmState state) {
        // Tram Door destroys its prompt marker in Init. A return to the
        // same loaded platform must reuse the prompt at its original point.
        if (_station && state.Name == "Init" && state.Fsm.Name == "Tram Door" &&
            state.Fsm.GameObject.name == "Door Inspect" && state.Fsm.GameObject.scene.name == _scene &&
            state.Fsm.FsmComponent.FsmVariables.FindFsmGameObject("Prompt").Value) {
            state.Fsm.FsmComponent.SetState("Out Of Range");
            return true;
        }
        if (!_inside) return false;
        if (state.Name == "Can Enter?" && state.Fsm.Name == "Door Control" &&
            state.Fsm.GameObject.name == "door1" && state.Fsm.GameObject.scene.name == _scene) {
            _exit = state.Fsm.FsmComponent;
            if (CabinAction(out _) != Cabin.AtStation) {
                _exit.SetState("Cancel Frame");
                return true;
            }
            // Door Target reads PlayerData a frame after load, while the car
            // waits for entry. Refresh its own mapping if admission raced it.
            var target = PlayMakerFSM.FindFsmOnGameObject(state.Fsm.GameObject, "Door Target");
            if (target && target.FsmVariables.FindFsmInt("Tram Position")?.Value != PlayerData.instance.GetInt(PositionField))
                target.SendEvent(ArriveEvent);
            return false;
        }

        // The native increment is relative to PlayerData. Never commit a
        // second journey from a confirmation belonging to an earlier stop.
        if (state.Fsm.Name != ConsoleFsm || state.Fsm.GameObject.name != "Inspect Region") return false;
        if (state.Name == "Prompt") {
            _console = state.Fsm.FsmComponent;
            _expired = false;
        }
        if (_console != state.Fsm.FsmComponent || state.Name != ConsoleWaiting) return false;
        _console = null;
        if (!_expired && CabinAction(out _) == Cabin.AtStation) return false;
        state.Fsm.FsmComponent.SetState("Convo End");
        return true;
    }

    private static string PositionField => _scene == "Room_Tram" ? "tramLowerPosition" : "tramRestingGroundsPosition";

    internal static void Enter(HutongGames.PlayMaker.FsmState state) {
        if (_inside && !_tram && state.Name == InsideTramIdle && state.Fsm.Name == InsideTramFsm &&
            state.Fsm.GameObject.name == InsideTramName && state.Fsm.GameObject.scene.name == _scene)
            _tram = state.Fsm.FsmComponent;
        if (_console && state.Fsm.Name == InsideTramFsm && state.Name == "Shake" &&
            state.Fsm.GameObject.name == InsideTramName) _expired = true;
        if (state.Fsm.Name != "Stag Control") return;
        // Only track a station the native gate has already opened here.
        if (state.Name is "Station Opened" or "Arrive Anim" or "Activate") _stag = state.Fsm.FsmComponent;
        if (state.Name == "Fade") {
            // Travel accepted on this Knight's own map. The final native write is
            // immediately before LoadLevel, after the last ordinary save poll.
            var destination = state.Fsm.Variables.FindFsmInt("To Position");
            if (destination != null) PlayerData.instance.SetInt("stagPosition", destination.Value);
        }
    }

    private static void ReconcileStag() {
        if (!_stag || !_stag.isActiveAndEnabled || PlayerData.instance == null) return;
        var station = _stag.FsmVariables.FindFsmInt("Station Position Number");
        if (station == null) return;
        var here = PlayerData.instance.stagPosition == station.Value;
        var state = _stag.ActiveStateName;
        // Do not interrupt dialogue, native destination selection or a rider's fade.
        if (here && state == "Set Can Talk") _stag.SetState("Check Position");
        if (!here && state is "Idle" or "In Range") {
            if (state == "In Range") _stag.SendEvent("OUT OF RANGE");
            _stag.SetState("Away");
        }
    }

    public static void Update(string scene) {
        if (scene == null) _stag = null;
        else ReconcileStag();
        if (scene != _scene) {
            _scene = scene;
            _console = _exit = null;
            _station = System.Array.IndexOf(Stations, scene) >= 0;
            _inside = System.Array.IndexOf(Insides, scene) >= 0;
            _tram = null;
            _waitingSince = -1f;
            _mismatchSince = -1f;
            _departStart = -1f;
            _door = null;
            _talkers = _station ? new[] { NewTalker(CallBoxName, CallBoxFsm) }
                : _inside ? new[] { NewTalker(ConsolePaths[0], ConsoleFsm), NewTalker(ConsolePaths[1], ConsoleFsm) }
                : new Talker[0];
        }

        if (!_station && !_inside) {
            return;
        }

        var now = Time.unscaledTime;
        var hero = HeroController.instance;
        var stuck = hero != null && hero.controlReqlinquished;
        foreach (var talker in _talkers) {
            CheckLostConvo(talker, stuck, now);
        }

        if (_departStart >= 0f) {
            AnimateDeparture(now);
            return;
        }

        if (now < _nextCheck) {
            return;
        }

        _nextCheck = now + CheckInterval;

        if (_station) {
            HideCalledBox();
            CheckStation(stuck, now);
            ReconcileStation(stuck, now);
        } else {
            CheckInside(stuck, now);
            ReconcileInside();
        }
    }

    private static Talker NewTalker(string path, string convoFsm) => new() { Path = path, ConvoFsm = convoFsm };

    private static void CheckLostConvo(Talker talker, bool stuck, float now) {
        if (talker.Prompt == null || talker.Convo == null) {
            talker.Prompt = Find(talker.Path, PromptFsm);
            talker.Convo = Find(talker.Path, talker.ConvoFsm);
            talker.LastConvoState = null;
            talker.LostSince = -1f;
            if (talker.Prompt == null || talker.Convo == null) {
                return;
            }

            talker.WasAsking = talker.Prompt.ActiveStateName == PromptWaiting;
        }

        var convoState = talker.Convo.ActiveStateName;
        var asking = talker.Prompt.ActiveStateName == PromptWaiting;
        if (asking && !talker.WasAsking && talker.LastConvoState != null && convoState == talker.LastConvoState) {
            talker.LostSince = now;
        } else if (!asking) {
            talker.LostSince = -1f;
        }

        talker.WasAsking = asking;
        talker.LastConvoState = convoState;
        if (talker.LostSince < 0f || now - talker.LostSince < LostConvoGrace) {
            return;
        }

        talker.LostSince = -1f;
        if (!stuck) {
            return;
        }

        talker.Prompt.SendEvent(ConvoEndEvent);
    }

    private static void HideCalledBox() {
        var box = _talkers.Length > 0 ? _talkers[0].Convo : null;
        if (box == null || box.ActiveStateName != CallBoxCalled) {
            return;
        }

        var prompt = _talkers[0].Prompt;
        if (prompt && prompt.ActiveStateName == PromptWaiting) prompt.SendEvent(ConvoEndEvent);
        var collider = box.GetComponent<Collider2D>();
        if (collider != null && collider.enabled) {
            collider.enabled = false;
        }
    }

    private static void CheckStation(bool stuck, float now) {
        var callBox = _talkers.Length > 0 ? _talkers[0].Convo : null;
        if (_tram == null) {
            _tram = Find(StationTramName, StationTramFsm);
        }

        if (!stuck || callBox == null || _tram == null || callBox.ActiveStateName != CallBoxWaiting ||
            System.Array.IndexOf(TramHereStates, _tram.ActiveStateName) < 0) {
            _waitingSince = -1f;
            return;
        }

        if (_waitingSince < 0f) {
            _waitingSince = now;
        }

        if (now - _waitingSince < StationGrace) {
            return;
        }

        _waitingSince = -1f;
        callBox.SendEvent(ArriveEvent);
    }

    private static void CheckInside(bool stuck, float now) {
        if (_tram == null) {
            _tram = Find(InsideTramName, InsideTramFsm);
        }

        PlayMakerFSM waiting = null;
        foreach (var talker in _talkers) {
            if (talker.Convo != null && talker.Convo.ActiveStateName == ConsoleWaiting) {
                waiting = talker.Convo;
            }
        }

        if (!stuck || waiting == null || _tram == null || _tram.ActiveStateName != InsideTramIdle) {
            _waitingSince = -1f;
            return;
        }

        if (_waitingSince < 0f) {
            _waitingSince = now;
        }

        if (now - _waitingSince < ConsoleGrace) {
            return;
        }

        _waitingSince = -1f;
        waiting.SendEvent(ArriveEvent);
    }

    private static void ReconcileStation(bool stuck, float now) {
        var box = _talkers.Length > 0 ? _talkers[0] : null;
        if (_tram == null || box?.Convo == null || PlayerData.instance == null) {
            return;
        }

        var pdName = _tram.FsmVariables.FindFsmString("PD Position Int")?.Value;
        var station = _tram.FsmVariables.FindFsmInt("Station Position");
        if (string.IsNullOrEmpty(pdName) || station == null) {
            return;
        }

        var position = PlayerData.instance.GetInt(pdName);
        var here = position == station.Value;
        var tramState = _tram.ActiveStateName;
        var tramHere = System.Array.IndexOf(TramHereStates, tramState) >= 0;
        var tramAway = tramState == TramAwayState;
        var boxState = box.Convo.ActiveStateName;
        var calling = boxState != CallBoxAway && boxState != CallBoxHere && boxState != CallBoxCalled;
        ReconcileCallBox(box, here, tramHere, tramAway, boxState, stuck);

        var depart = !here && tramHere && !calling;
        var arrive = here && tramAway && !calling;
        if (!depart && !arrive) {
            _mismatchSince = -1f;
            return;
        }

        if (_mismatchSince < 0f) {
            _mismatchSince = now;
        }

        if (now - _mismatchSince < (depart ? DepartGrace : ArriveDelay)) {
            return;
        }

        _mismatchSince = -1f;
        if (depart) {
            // Do not switch off the FSM returning control after insertion.
            if (!stuck && !global::GameManager.instance.IsInSceneTransition)
                StartDeparture(position > station.Value ? 1f : -1f, now);
        } else {
            var tram = _tram;
            // CALL TRAM opens the door unconditionally for the caller.
            // A bystander must still inspect the door and present their own pass.
            var opened = tram.FsmVariables.FindFsmString("PD Opened Bool")?.Value;
            if (!string.IsNullOrEmpty(opened) && !PlayerData.instance.GetBool(opened)) {
                // Set Left / Set Right disabled inspection. Closed only
                // disables Door Region and expects the original active prompt.
                tram.transform.position = tram.FsmVariables.FindFsmVector3("Start Pos").Value;
                tram.FsmVariables.FindFsmGameObject("Door Inspect").Value.SetActive(true);
                tram.SetState("Init");
            } else {
                tram.SendEvent(CallTramEvent);
            }
        }
    }

    private static void ReconcileCallBox(Talker box, bool here, bool tramHere, bool tramAway, string boxState, bool stuck) {
        var convo = box.Convo;
        if (!here && tramAway && (boxState == CallBoxHere || boxState == CallBoxCalled)) {
            convo.SetState(CallBoxAway);
            boxState = convo.ActiveStateName;
        }

        if (here && tramHere && boxState == CallBoxAway) {
            convo.SetState(CallBoxHere);
            return;
        }

        if (here || boxState != CallBoxAway) {
            return;
        }

        var collider = convo.GetComponent<Collider2D>();
        if (collider != null && !collider.enabled) {
            collider.enabled = true;
        }

        if (!stuck && box.Prompt != null && box.Prompt.ActiveStateName == PromptWaiting) {
            box.Prompt.SendEvent(ConvoEndEvent);
        }
    }

    private static void StartDeparture(float direction, float now) {
        _departStart = now;
        _departDir = direction;
        _departFrom = _tram.transform.position;

        // Inserting a pass at a stationary car opens the actual door while
        // Tram Main still says Closed. Reverse that movement on departure too.
        var variables = _tram.FsmVariables;
        var region = variables.FindFsmGameObject("Door Region").Value;
        _door = region.activeSelf ? variables.FindFsmGameObject("Door").Value.transform : null;
        if (_door != null) {
            _doorFrom = _door.position;
        }

        ClosePrompt(region, "Door Control");
        ClosePrompt(variables.FindFsmGameObject("Door Inspect").Value, "Tram Door");
    }

    private static void ClosePrompt(GameObject owner, string name) {
        if (!owner.activeSelf) return;
        var fsm = PlayMakerFSM.FindFsmOnGameObject(owner, name);
        if (fsm && fsm.ActiveStateName == "In Range") fsm.SendEvent("OUT OF RANGE");
        owner.SetActive(false);
    }

    private static void AnimateDeparture(float now) {
        if (_tram == null) {
            _departStart = -1f;
            return;
        }

        var t = now - _departStart;
        if (_door != null) {
            var k = Mathf.Clamp01(t / DoorTime);
            _door.position = _doorFrom + new Vector3(DoorShift * (1f - (1f - k) * (1f - k)), 0f, 0f);
        }

        var move = Mathf.Clamp01((t - DoorTime) / DepartTime);
        if (t >= DoorTime) {
            _tram.transform.position = _departFrom + new Vector3(_departDir * DepartDistance * move * move * move, 0f, 0f);
        }

        if (move < 1f) {
            return;
        }

        _departStart = -1f;
        _tram.transform.position = _departFrom;
        var tram = _tram;
        var state = _departDir > 0f ? "Set Right" : "Set Left";
        tram.SetState(state);
    }

    private static void ReconcileInside() {
        if (CabinAction(out var direction) != Cabin.Depart) return;

        var tram = _tram;
        var vector = tram.FsmVariables.FindFsmVector3("BG Tween Vector");
        if (vector != null) vector.Value = new Vector3(direction > 0 ? -30f : 30f, 0f, 0f);
        // Set L/R would increment the shared destination a second time.
        tram.SetState("Shake");
    }

    private static PlayMakerFSM Find(string path, string fsmName) {
        var go = GameObject.Find(path);
        return go != null ? PlayMakerFSM.FindFsmOnGameObject(go, fsmName) : null;
    }
}
