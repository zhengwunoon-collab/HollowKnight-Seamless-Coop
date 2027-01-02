using System.Linq;
using Hkmp.Networking.Packet.Data;
using UnityEngine;
using UnityEngine.SceneManagement;
using NativeGame = global::GameManager;
using SceneEvents = UnityEngine.SceneManagement.SceneManager;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class BossSpectator {
    private EncounterReturn _return;
    private string _continueScene, _continueGate, _continueField;
    private ulong _returnLogin;
    private uint _vitalsSequence, _vitalsVisit;
    private EncounterVitals _lastVitals;

    internal void LoadReturn(CurrentSave save, ulong login) {
        if (!save.SaveData.Remove(EncounterReturn.Index, out var bytes)) return;
        _returnLogin = login;
        _return = EncounterReturn.Read(bytes);
        if (_return == null || _return.Kind is ReturnKind.Godhome or ReturnKind.GodhomeFallen or ReturnKind.Personal) return;
        if (_return.Kind == ReturnKind.Wake) {
            var gate = _return.Scene switch {
                "GG_Workshop" => "left1", "GG_Atrium" => "top1", "GG_Atrium_Roof" => "bot1",
                _ => "door_dreamReturn"
            };
            ContinueAt(EncounterReturn.WakingRoom(_return.Scene), gate, _return.EntryField);
            _return = null;
        } else ContinueAt(_return.Scene, "dreamGate");
    }

    internal void ContinueAt(string scene, string entryGate, string field = null) {
        if (string.IsNullOrEmpty(scene)) return;
        if (_continueScene == null) On.GameManager.ReadyForRespawn += ContinueEncounter;
        _continueScene = scene;
        _continueGate = entryGate;
        _continueField = field;
    }

    // Only a newer server ticket may move an unconsumed spectator return
    // across stages. Advancing alone does not authorize a revival.
    internal void AdvanceGodhomeReturn(string scene, bool revive) {
        if (_return?.Kind is not (ReturnKind.Godhome or ReturnKind.GodhomeFallen)) return;
        _return = _return with { Scene = scene };
        if (revive) _return = _return with {
            Kind = ReturnKind.Godhome, Vitals = _return.Vitals with { Masks = 1, Blue = 0 }
        };
    }

    internal void CancelGodhomeReturn() {
        if (_return?.Kind is ReturnKind.Godhome or ReturnKind.GodhomeFallen) _return = null;
    }

    internal void CancelReturn() {
        On.GameManager.ReadyForRespawn -= ContinueEncounter;
        On.GameManager.FindEntryPoint -= ReturnPoint;
        SceneEvents.sceneLoaded -= LocateReturnGate;
        if (NativeGame.instance) NativeGame.instance.OnFinishedEnteringScene -= FinishEntry;
        _continueScene = _continueGate = _continueField = null;
        _return = null;
        _returnLogin = _vitalsVisit = _vitalsSequence = 0;
    }

    // PartnerTravel.Travel uses this same native entry. Override one lookup,
    // leaving the personal bench and Dreamgate untouched.
    private Vector2? ReturnPoint(On.GameManager.orig_FindEntryPoint orig, NativeGame gm, string gate, Scene filter) =>
        _return != null && gate == "dreamGate" && gm.entryGateName == gate &&
        (!filter.IsValid() || filter.name == _continueScene)
            ? new Vector2(_return.X, _return.Y) : orig(gm, gate, filter);

    private void ContinueEncounter(On.GameManager.orig_ReadyForRespawn orig, NativeGame gm, bool first) {
        if (!first || !_client.IsConnected) { orig(gm, first); return; }
        On.GameManager.ReadyForRespawn -= ContinueEncounter;
        if (_continueField != null) SceneEvents.sceneLoaded += LocateReturnGate;
        if (_continueGate == "dreamGate") {
            On.GameManager.FindEntryPoint += ReturnPoint;
            if (EncounterReturn.WakingRoom(_continueScene) is { } wake)
                PlayerData.instance.SetString("dreamReturnScene", wake);
        }
        gm.OnFinishedEnteringScene += FinishEntry;
        gm.BeginSceneTransition(new NativeGame.SceneLoadInfo {
            SceneName = _continueScene, EntryGateName = _continueGate,
            IsFirstLevelForPlayer = true, PreventCameraFadeOut = true,
            Visualization = NativeGame.SceneLoadVisualizations.ContinueFromSave,
            AlwaysUnloadUnusedAssets = true
        });
    }

    // Awake appends the owning statue/door name. Resolve the actual gate
    // after Awake, before BossSequenceDoor.Start checks IsEnteringFromGate.
    private void LocateReturnGate(Scene scene, LoadSceneMode mode) {
        if (scene.name != _continueScene) return;
        SceneEvents.sceneLoaded -= LocateReturnGate;
        var roots = scene.GetRootGameObjects();
        var gate = scene.name == "GG_Workshop"
            ? roots.SelectMany(root => root.GetComponentsInChildren<BossStatue>(true))
                .FirstOrDefault(s => s.statueStatePD == _continueField || s.dreamStatueStatePD == _continueField)
                ?.dreamReturnGate
            : roots.SelectMany(root => root.GetComponentsInChildren<BossSequenceDoor>(true))
                .FirstOrDefault(d => d.playerDataString == _continueField)?.dreamReturnGate;
        if (gate && gate.activeInHierarchy) NativeGame.instance.entryGateName = gate.name;
    }

    private void FinishEntry() {
        var gm = NativeGame.instance;
        gm.OnFinishedEnteringScene -= FinishEntry;
        On.GameManager.FindEntryPoint -= ReturnPoint;
        SceneEvents.sceneLoaded -= LocateReturnGate;
        if (gm.sceneName == _continueScene && _continueGate == "dreamGate") {
            var hero = HeroController.instance;
            hero.SetHazardRespawn(hero.transform.position, hero.cState.facingRight);
            gm.cameraCtrl.PositionToHero(true);
        }
        // All ContinueEncounter entries skip Respawn, including door_dreamReturn
        // after a dream ended while away. Clear ContinueFromSave's Start Fade
        // only once the requested scene has actually finished entering.
        if (gm.sceneName == _continueScene) gm.FadeSceneIn();
        _continueScene = _continueGate = _continueField = null;
    }

    internal bool WaitingForReturn(string scene) => _return != null &&
        (_return.Kind == ReturnKind.Personal || _return.Scene == scene);

    private EncounterReturn TakeReturn(string scene, EncounterProgress progress) {
        // A fallen Godhome return requires the active roster's encounter.
        // An overtaken or expired visit carries none. Keep the login until
        // its scoped Resume (possibly NextLife) or Closed reply arrives.
        if (!WaitingForReturn(scene) || _return.Kind == ReturnKind.GodhomeFallen && progress == null) return null;
        var state = _return;
        _return = null;
        return state;
    }

    // Only the first baseline may restore the character. A handover must not
    // replay health, Soul, the death notification, or native Shade generation.
    internal void Resume(string scene, EncounterProgress progress) {
        var hero = HeroController.instance;
        if (!hero || TakeReturn(scene, progress) is not { } state) return;
        var pd = PlayerData.instance;
        var vitals = state.Vitals;
        // An active challenge can leave the foyer before the fade completes.
        // Only its first admitted baseline can finish the login transition.
        if (state.Kind is ReturnKind.Godhome or ReturnKind.GodhomeFallen)
            NativeGame.instance.FadeSceneIn();
        if (state.Kind == ReturnKind.Fallen &&
            (state.RoomGeneration != _client.UpdateManager.Room.Generation || state.RetryLease != progress?.RetryLease)) {
            ReturnFromDefeat(hero, BossRoster.DreamBattle(scene));
            return;
        }
        if (state.Kind == ReturnKind.Victory || state.Kind == ReturnKind.Fallen &&
            progress is { Activated: true, Remaining: 0 } && !BossRoster.DreamBattle(scene)) {
            pd.health = pd.healthBlue = 0;
            hero.AddHealth(BossRoster.Trial(scene) || OrdinaryArenaScenes.HasLocalBattleGates(scene) ? pd.CurrentMaxHealth : 1);
        } else if (state.Kind is ReturnKind.Fallen or ReturnKind.GodhomeFallen) {
            // The roster owns this death. Admitted also gates native closure,
            // target filtering and each challenge's own victory sequence.
            if (progress is not { State.Length: > 0, Activated: false }) {
                ReturnFromDefeat(hero, BossRoster.DreamBattle(scene));
                return;
            }
            // Native sequence setup clears Soul, even on a spectator rejoin.
            // Do not refill health while carrying it to the next stage.
            if (state.Kind == ReturnKind.GodhomeFallen && vitals.Masks + vitals.Blue > 0)
                RestoreSoul(hero, pd, vitals);
            ResumeSpectator(scene);
        } else if (vitals.Masks + vitals.Blue > 0) {
            pd.health = Mathf.Min(vitals.Masks, pd.CurrentMaxHealth);
            pd.healthBlue = vitals.Blue;
            RestoreSoul(hero, pd, vitals);
            hero.proxyFSM.SendEvent("HeroCtrl-Healed");
        }
    }

    private static void RestoreSoul(HeroController hero, PlayerData pd, EncounterVitals vitals) {
        hero.SetMPCharge(Mathf.Min(vitals.Soul, pd.maxMP));
        var reserve = Mathf.Min(vitals.Reserve, pd.MPReserveMax);
        if (reserve == pd.MPReserve) return;
        var increased = reserve > pd.MPReserve;
        pd.SetInt("MPReserve", reserve);
        var vessel = NativeGame.instance.soulVessel_fsm;
        if (vessel) vessel.SendEvent(increased ? "MP RESERVE UP" : "MP RESERVE DOWN");
    }

    private void ResumeSpectator(string scene) {
        var pd = PlayerData.instance;
        pd.health = pd.healthBlue = 0;
        _client.UpdateManager.ResumeDeath();
        if (_trial != null) _trialEntered = true;
        var gm = NativeGame.instance;
        gm.StartCoroutine(ObserveDeath(null, gm, BossRoster.DreamBattle(scene)));
    }

    private void ReturnFromDefeat(HeroController hero, bool dream) {
        _client.UpdateManager.ResetArenaParticipation();
        if (dream) {
            // No deferred iterator survives a relaunch. Start the native
            // non-real-death animation once, with no active admission.
            PlayerData.instance.health = 0;
            hero.StartCoroutine("Die");
        } else NativeGame.instance.ReadyForRespawn(false);
    }

    // Coalesce the admitted Knight's changed values on the existing game
    // update and reliable save queue. Zero health never proves a death.
    private void ReportVitals() {
        var updates = _client.UpdateManager;
        if (_returnLogin == 0 || _return != null || updates.Room.Lease == 0 || !updates.Admitted &&
            !BossSequenceController.IsInSequence || NativeGame.instance.IsInSceneTransition ||
            !HeroController.instance || HeroController.instance.cState.dead) return;
        var pd = PlayerData.instance;
        static byte Value(int amount) => (byte) Mathf.Clamp(amount, 0, 255);
        var next = new EncounterVitals(Value(pd.health), Value(pd.healthBlue), Value(pd.MPCharge), Value(pd.MPReserve));
        if (_vitalsVisit == updates.Room.Visit && next == _lastVitals || next.Masks + next.Blue == 0) return;
        _vitalsVisit = updates.Room.Visit;
        _lastVitals = next;
        updates.SetSaveUpdate(EncounterReturn.Index, next.Report(_returnLogin, _vitalsVisit, checked(++_vitalsSequence)));
    }
}
