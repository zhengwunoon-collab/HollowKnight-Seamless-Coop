using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Save;
using Logger = Hkmp.Logging.Logger;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using UnityEngine;
using Object = UnityEngine.Object;
using Actions = HutongGames.PlayMaker.Actions;

namespace Hkmp.Game.Client.Entity;

internal sealed class ShadeBinding : MonoBehaviour {
    internal ShadeAppearance Data;
    internal Entity Entity;
}

internal sealed class SharedShades {
    private readonly NetClient _net;
    private readonly EntityManager _entities;
    private readonly Dictionary<ushort, Entity> _actors = new();
    private uint _revision, _generation, _sequence;
    private bool _ready, _birthDue;
    private ShadeRoster _deferred;
    private Entity _own;
    private readonly HashSet<Entity> _nearby = new();

    internal bool Multiple => _actors.Count > 1;
    internal Transform OwnBody {
        get {
            if (!_ready || _own == null) return null;
            var body = _own.Object.Host;
            if (!body || !body.activeInHierarchy) body = _own.Object.Client;
            return body && body.activeInHierarchy ? body.transform : null;
        }
    }
    private uint _pendingGeneration;
    private int _wallet;
    internal bool CharacterEnabled;
    private byte[] _character;
    private uint _characterSent;
    private bool _characterPending;

    internal void QueueCharacter(byte[] record) {
        if (_character != null && _character.SequenceEqual(record)) return;
        _character = record;
        _characterSent = 0;
        _characterPending = true;
    }

    internal void AcceptCharacter(byte[] receipt) {
        // Stop piggybacking only after the same login accepted a command
        // containing this exact checkpoint. This is not a durable-save notice.
        if (receipt.Length == 12 && _characterSent != 0 && BitConverter.ToUInt64(receipt, 0) == Gifts.Login &&
            BitConverter.ToUInt32(receipt, 8) >= _characterSent) _characterPending = false;
    }
    private Coroutine _recovery;
    private GameObject _pendingActor;
    private PlayMakerFSM _summoner;
    internal FixedLoot Loot { get; } = new();
    internal NailPurchase Purchase { get; } = new();
    internal PartyActions Gifts { get; }

    internal SharedShades(NetClient net, EntityManager entities, IEnumerable<ClientPlayerData> players) {
        _net = net;
        _entities = entities;
        Gifts = new PartyActions(net, players, Purchase);
    }

    internal void Register() {
        if (!_net.ShadeRecovery) return;
        _generation = _revision = _sequence = _characterSent = 0;
        _character = null;
        _characterPending = false;
        CustomHooks.TransitionToAudioSnapshotFromFsmAction += ObserveMusic;
        Loot.Register();
        Purchase.Register();
        On.SceneManager.Start += NativeSceneStart;
        On.HutongGames.PlayMaker.Actions.GetPlayerDataInt.OnEnter += Stat;
        On.HutongGames.PlayMaker.Actions.GetPlayerDataString.OnEnter += MapZone;
        On.HutongGames.PlayMaker.Actions.SetPlayerDataString.OnEnter += OnShadeScene;
        On.HutongGames.PlayMaker.Actions.CreateObject.OnEnter += DeathEffect;
        MonoBehaviourUtil.Instance.OnUpdateEvent += Update;
    }

    internal void Unregister() {
        CustomHooks.TransitionToAudioSnapshotFromFsmAction -= ObserveMusic;
        _nearby.Clear();
        Loot.Unregister();
        Purchase.Unregister();
        Gifts.Detach();
        On.SceneManager.Start -= NativeSceneStart;
        On.HutongGames.PlayMaker.Actions.GetPlayerDataInt.OnEnter -= Stat;
        On.HutongGames.PlayMaker.Actions.GetPlayerDataString.OnEnter -= MapZone;
        On.HutongGames.PlayMaker.Actions.SetPlayerDataString.OnEnter -= OnShadeScene;
        On.HutongGames.PlayMaker.Actions.CreateObject.OnEnter -= DeathEffect;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= Update;
        StopRecovery();
        _summoner = null;
        _ready = _birthDue = false;
    }

    private void StopRecovery() {
        if (_recovery != null) MonoBehaviourUtil.Instance.StopCoroutine(_recovery);
        if (_pendingActor) Object.Destroy(_pendingActor);
        _pendingActor = null;
        _recovery = null;
        _pendingGeneration = 0;
    }

    // Start immediately unparents its private Shade. Limit the native scene-marker
    // lookup to this invocation; room materialization supplies that actor instead.
    private void NativeSceneStart(On.SceneManager.orig_Start orig, global::SceneManager scene) {
        if (!_net.ShadeRecovery) { orig(scene); return; }
        Modding.ModHooks.GetPlayerStringHook += SceneMarker;
        try { orig(scene); }
        finally { Modding.ModHooks.GetPlayerStringHook -= SceneMarker; }
    }

    private static string SceneMarker(string name, string value) => name == "shadeScene" ? "None" : value;

    private void Stat(On.HutongGames.PlayMaker.Actions.GetPlayerDataInt.orig_OnEnter orig, Actions.GetPlayerDataInt action) {
        if (action.Fsm.Name == "Hero Death Anim" && action.State.Name == "Check MP" && action.intName.Value == "MPReserveMax")
            MonoBehaviourUtil.Instance.StartCoroutine(AfterShadeMarker());
        var binding = action.Fsm.GameObject.GetComponentInParent<ShadeBinding>();
        var index = binding && binding.Data != null ? Array.IndexOf(ShadeAppearance.StatNames, action.intName.Value) : -1;
        if (index < 0) { orig(action); return; }
        action.storeValue.Value = binding.Data.Stats[index];
        action.Finish();
    }

    private static void MapZone(On.HutongGames.PlayMaker.Actions.GetPlayerDataString.orig_OnEnter orig, Actions.GetPlayerDataString action) {
        var binding = action.Fsm.GameObject.GetComponentInParent<ShadeBinding>();
        if (!binding || binding.Data == null || action.stringName.Value != "shadeMapZone") { orig(action); return; }
        action.storeValue.Value = binding.Data.MapZone;
        action.Finish();
    }

    private IEnumerator AfterShadeMarker() {
        // Both native death prefabs reach Check MP after the final scene/marker override.
        // Keep the death across a delayed first roster, even after an earlier generation.
        _birthDue = true;
        yield return null;
        if (_net.IsConnected && _ready && _birthDue) Birth();
    }

    internal static bool IsSharedPayout(Actions.CreateObject action) =>
        action.Fsm.Name == "Shade Control" && action.State.Name == "Killed" && action.Fsm.GameObject.GetComponent<ShadeBinding>();

    // HKMultiplayerMOD ShadeSync.ReportOwnShade (MIT) also follows the
    // existing owner's marker when it moves. In Full Sync the host must
    // retire the old slot before Jiji's ritual produces a hittable actor.
    private static bool Ritual(HutongGames.PlayMaker.FsmStateAction action, string state) =>
        action.Fsm.Name == "Conversation Control" && action.State.Name == state &&
        action.Fsm.GameObject.scene.name == ShadeRoster.RitualRoom;

    private void OnShadeScene(On.HutongGames.PlayMaker.Actions.SetPlayerDataString.orig_OnEnter orig,
        Actions.SetPlayerDataString action) {
        orig(action);
        if (action.stringName.Value == "shadeScene" && Ritual(action, "Yes") &&
            PlayerData.instance.shadeScene == ShadeRoster.RitualRoom) {
            _summoner = action.Fsm.FsmComponent;
            RitualEdge(ShadeChangeKind.Summon);
        }
    }

    private void RitualEdge(ShadeChangeKind kind) {
        _net.UpdateManager.AddRoomCommand(new ShadeChange {
            Kind = kind, GiftLogin = Gifts.Login, Sequence = checked(++_sequence), Generation = _generation
        });
    }

    private void DeathEffect(On.HutongGames.PlayMaker.Actions.CreateObject.orig_OnEnter orig, Actions.CreateObject action) {
        // Jiji's Spawn has exactly one CreateObject. The ritual must not create
        // a second private payout if the scene prefab is temporarily unavailable.
        if (Ritual(action, "Spawn") && action.Fsm.GameObject.name == "Jiji NPC") {
            RitualEdge(ShadeChangeKind.Reveal);
            action.Finish();
            return;
        }
        if (IsSharedPayout(action)) {
            action.Fsm.GameObject.GetComponent<ShadeBinding>().Entity?.Health?.FinishScriptedDeath();
            action.Finish();
            return;
        }
        orig(action);
    }

    internal void LeaveRoom() {
        _own = null;
        _nearby.Clear();
        _actors.Clear();
        _summoner = null;
        _deferred = null;
        _ready = false;
    }

    internal void Apply(ShadeRoster roster) {
        if (!_net.ShadeRecovery || roster.Revision <= _revision) return;
        _revision = roster.Revision;
        _sequence = System.Math.Max(_sequence, roster.OwnerSequence);
        _generation = System.Math.Max(_generation, roster.OwnerGeneration);
        var pd = PlayerData.instance;
        if (!_ready) { _wallet = pd.geo; Purchase.Observe(); }
        _ready = true;
        // Legacy personal saves have the vanilla entitlement but no recorded generation.
        if (_birthDue || _generation == 0) Birth();
        foreach (var old in _actors.Keys.Where(id => roster.Actors.All(a => a.Id != id)).ToArray()) {
            var actor = _actors[old];
            _actors.Remove(old);
            RestoreMusic(actor);
            // Destroy runs at frame end. Retiring a generation must also
            // close its body and every active child attack immediately.
            if (actor.Object.Host) actor.Object.Host.SetActive(false);
            if (actor.Object.Client) actor.Object.Client.SetActive(false);
            _entities.RetireShade(actor);
        }
        Materialize(roster);
        if (roster.Pending && roster.OwnerGeneration == _generation && _pendingGeneration != _generation) {
            StopRecovery();
            _pendingGeneration = _generation;
            _recovery = MonoBehaviourUtil.Instance.StartCoroutine(Recover(_generation));
        }
    }

    // Adapted from HKMultiplayerMOD ShadeSync.Update (09e8ae3, MIT). A roster
    // supersedes its predecessor immediately, even if the native scene is not
    // ready to create its actors. Never replay the personal or retirement edges.
    private void Materialize(ShadeRoster roster) {
        _own = null;
        _deferred = null;
        foreach (var actor in roster.Actors) {
            if (!_actors.TryGetValue(actor.Id, out var entity)) {
                var gm = global::GameManager.instance;
                if (!_entities.IsSceneHostDetermined || !gm || !gm.sm || !gm.sm.hollowShadeObject ||
                    gm.sm.gameObject.scene.name != actor.Appearance.Scene) {
                    _deferred = roster;
                    continue;
                }
                entity = Spawn(actor, gm.sm.hollowShadeObject);
            }
            if (actor.Owner == roster.Owner && actor.Generation == _generation) _own = entity;
        }
    }

    // Remember actual local mixer transitions across host/replica swaps. A terminal
    // snapshot can disable the child before its roster removal, losing its EXIT.
    private void ObserveMusic(Actions.TransitionToAudioSnapshot action) {
        if (action.Fsm.Name is not ("Music Control" or "Shade Control")) return;
        var actor = action.Fsm.GameObject.GetComponentInParent<ShadeBinding>()?.Entity;
        if (actor == null) return;
        if (action.State.Name == "Shade") _nearby.Add(actor);
        else if (action.State.Name is "Return" or "Killed") _nearby.Remove(actor);
    }

    // Adapted from HKMultiplayerMOD ShadeSync.RestoreMusic (09e8ae3, MIT).
    // Preserve the native mixer and fade without replaying death or paying Geo.
    private void RestoreMusic(Entity actor) {
        if (!_nearby.Remove(actor) || _nearby.Count != 0) return;
        var body = actor.Object.Host;
        if (!body || !body.activeInHierarchy && actor.Object.Client) body = actor.Object.Client;
        if (!body) return;
        var music = body.transform.Find("Music Control")?.GetComponent<PlayMakerFSM>();
        if (music && music.isActiveAndEnabled && music.ActiveStateName == "Shade") {
            music.SendEvent("EXIT");
            return;
        }
        var control = FSMUtility.LocateFSM(body, "Shade Control");
        var away = control?.FsmStates.FirstOrDefault(s => s.Name == "Killed")?.Actions
            .OfType<Actions.TransitionToAudioSnapshot>().FirstOrDefault();
        if (away?.snapshot.Value is UnityEngine.Audio.AudioMixerSnapshot snapshot) {
            snapshot.TransitionTo(away.transitionTime.Value);
            Logger.Info("[T29] restored native Shade mixer after replica retirement");
        }
    }

    // The native Slash child stays visible in Slash Box after the polygon
    // closes. Neither a cold arrival nor a stale clip can reopen that hit.
    private static (bool Visible, bool Damage) SlashWindow(string state, bool observed, bool collider) =>
        (observed && state is "Slash" or "Slash Box", observed && state == "Slash" && collider);

    private static readonly string[] SpellParts = { "Quake Hit", "Quake Blast", "Quake Pillar", "Scream Hit", "Scream Blast" };

    // Adapted from HKMultiplayerMOD ShadeSync.DrivePuppet (2752f4b, MIT).
    // Live actions already reach the replica. Carry their observed child
    // only on lease changes, leaving the native Wait and Slash CD in charge.
    internal static void TransferSlash(GameObject from, GameObject to, string state) {
        if (!from || !to) return;
        // A suspended spell hit restarts its entire 0.2 s Deactivate timer
        // on enable. Discard the old pulse and its matching one-shot effects.
        foreach (var name in SpellParts) to.transform.Find(name).gameObject.SetActive(false);
        var source = from.transform.Find("Slash");
        var target = to.transform.Find("Slash");
        var effect = source.GetComponent<tk2dSpriteAnimator>();
        var observed = source.gameObject.activeSelf && effect.CurrentClip?.name == "Slash Effect";
        var window = SlashWindow(state, observed, source.GetComponent<PolygonCollider2D>().enabled);
        target.GetComponent<PolygonCollider2D>().enabled = window.Damage;
        target.gameObject.SetActive(window.Visible);
        if (!window.Visible) return;
        target.GetComponent<tk2dSpriteAnimator>().PlayFrom(effect.CurrentClip, effect.ClipTimeSeconds);
    }

    private void Send(ShadeChangeKind kind, ShadeAppearance appearance = null) {
        var pd = PlayerData.instance;
        if (PlayableHero.Current?.PrepareWallet(this) == false) return;
        var change = new ShadeChange { Kind = kind, Sequence = checked(++_sequence),
            Generation = _generation, Wallet = pd.geo, Pool = pd.geoPool, Limited = pd.soulLimited, Appearance = appearance,
            Loot = Loot.Enabled ? Loot.WalletReceipts() : null };
        change.GiftLogin = Gifts.Login;
        change.Wallet -= Gifts.Applied;
        Purchase.Snapshot(change);
        _wallet = change.Wallet + Gifts.Applied;
        // A pending purchase can legitimately carry a historical pre-death
        // balance. Never pair its older debit with the new cocoon.
        if (_characterPending && _wallet == pd.geo) {
            change.Character = _character;
            if (_characterSent == 0) _characterSent = change.Sequence;
        }
        _net.UpdateManager.AddRoomCommand(change);
    }

    private void Birth() {
        _birthDue = false;
        var pd = PlayerData.instance;
        if (!pd.soulLimited || pd.shadeScene == "None" || string.IsNullOrEmpty(pd.shadeScene)) return;
        _generation = checked(_generation + 1);
        Send(ShadeChangeKind.Birth, new ShadeAppearance { Scene = pd.shadeScene, MapZone = pd.shadeMapZone ?? "",
            X = pd.shadePositionX, Y = pd.shadePositionY, Stats = ShadeAppearance.StatNames.Select(pd.GetInt).ToArray() });
    }

    private void Update() {
        if (_deferred is { } roster) {
            if (roster.Room != _net.UpdateManager.Room) {
                _deferred = null;
            } else {
                var count = _actors.Count;
                Materialize(roster);
                if (_actors.Count > count) _entities.CheckReceivedUpdates();
            }
        }
        _wallet += Gifts.Update(_ready && _pendingGeneration == 0);
        if (_ready) Loot.RestoreRoom();
        if (!_ready || _pendingGeneration != 0 || !HeroController.instance) return;
        if (_characterPending && _characterSent == 0 && !Purchase.Charging ||
            !HeroController.instance.cState.dead && (Purchase.ShouldSend(_wallet) || !Purchase.Charging && Loot.NeedsWalletRetry))
            Send(ShadeChangeKind.Personal);
    }

    // Adapted from HKMultiplayerMOD ShadeSync.Spawn, KillOwnShade and Disarm (MIT).
    private Entity Spawn(ShadeActor actor, GameObject prefab) {
        var holder = new GameObject();
        holder.SetActive(false);
        var shade = Object.Instantiate(prefab, holder.transform);
        shade.name = "Hollow Shade (Shared)";
        shade.AddComponent<ShadeBinding>().Data = actor.Appearance;
        shade.transform.position = new Vector3(actor.Appearance.X, actor.Appearance.Y, 0.006f);
        shade.transform.SetParent(null, true);
        Object.Destroy(holder);
        shade.SetActive(true);
        var inherit = _entities.InheritShade(actor.Id);
        var processor = new EntityProcessor { GameObject = shade, SpawnedId = actor.Id, LateLoad = true,
            IsSceneHost = _entities.IsSceneHost && !inherit, IsSceneHostDetermined = _entities.IsSceneHostDetermined }.Process();
        if (!processor.Success) {
            shade.SetActive(false);
            Object.Destroy(shade);
            Logger.Warn($"[T29] could not register actor={actor.Id} generation={actor.Generation}");
            return null;
        }
        var entity = processor.Entities[0];
        foreach (var body in new[] { entity.Object.Host, entity.Object.Client }) {
            var binding = body.GetComponent<ShadeBinding>();
            binding.Data = actor.Appearance;
            binding.Entity = entity;
            // The native Hero Death broadcast despawns every listening Shade,
            // including those of other owners still here. The room roster
            // retires just the replaced generation. Keep ZERO HP and its effects.
            var control = FSMUtility.LocateFSM(body, "Shade Control").Fsm;
            control.GlobalTransitions = control.GlobalTransitions.Where(t =>
                t.FsmEvent.Name != "HERO LEAVE" || t.ToState != "Depart").ToArray();
        }
        _actors.Add(actor.Id, entity);
        if (inherit) _entities.PromoteShade(entity);
        Logger.Info($"[T29] materialized owner={actor.Owner:N} generation={actor.Generation} actor={actor.Id}");
        return entity;
    }

    private IEnumerator Recover(uint generation) {
        // Input can still be accepted at zero HP. A payout then clears the marker
        // before the death sequence reapplies the Soul limit. Wait for the owner.
        // A teammate can defeat the old Shade while Yes/No is open. Regain
        // Control precedes the state that can hear HOLLOW SHADE KILLED.
        var pd = PlayerData.instance;
        uint attemptedVisit = 0;
        while (generation == _generation) {
            var visit = _net.UpdateManager.Room.Visit;
            if (!_ready || !_net.IsConnected || (visit == attemptedVisit && pd.soulLimited) || !SaveManager.CanSettleReward() ||
                !global::GameManager.instance.sm || !global::GameManager.instance.sm.hollowShadeObject ||
                !HeroController.instance.acceptingInput || _summoner && _summoner.isActiveAndEnabled &&
                _summoner.ActiveStateName is not ("Retreated" or "Idle")) {
                yield return null;
                continue;
            }
            if (!pd.soulLimited) break;
            attemptedVisit = visit;
            var prefab = global::GameManager.instance.sm.hollowShadeObject;
            var pos = HeroController.instance.transform.position;
            var shade = Object.Instantiate(prefab, new Vector3(pos.x, pos.y + 1.5f, prefab.transform.position.z), Quaternion.identity);
            foreach (var damage in shade.GetComponentsInChildren<DamageHero>(true)) Object.DestroyImmediate(damage);
            foreach (var collider in shade.GetComponentsInChildren<Collider2D>(true)) collider.enabled = false;
            _pendingActor = shade;
            yield return null;
            _pendingActor = null;
            // An unload can remove the temporary actor before native payout.
            // Retry only on another visit. Once Die runs, never replay it.
            if (!shade) continue;
            if (generation != _generation || !_ready || !_net.IsConnected || _net.UpdateManager.Room.Visit != visit ||
                !SaveManager.CanSettleReward() || !pd.soulLimited) {
                Object.Destroy(shade);
                continue;
            }
            shade.GetComponent<HealthManager>().Die(null, AttackTypes.Nail, true);
            break;
        }
        while (generation == _generation && (!_ready || pd.soulLimited || pd.geoPool != 0 || pd.shadeScene != "None"))
            yield return null;
        if (generation == _generation && _net.IsConnected) Send(ShadeChangeKind.Recovered);
        if (_pendingGeneration == generation) {
            _pendingGeneration = 0;
            _recovery = null;
        }
    }
}
