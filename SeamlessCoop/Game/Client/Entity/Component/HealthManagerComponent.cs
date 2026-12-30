using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using Modding;
using UnityEngine;
using FsmInt = HutongGames.PlayMaker.FsmInt;
using FsmStateAction = HutongGames.PlayMaker.FsmStateAction;
using IntTestToBool = HutongGames.PlayMaker.Actions.IntTestToBool;
using IntCompare = HutongGames.PlayMaker.Actions.IntCompare;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client.Entity.Component;

/// <inheritdoc />
/// This component manages the <see cref="HealthManager"/> component of the entity.
internal class HealthManagerComponent : EntityComponent {
    /// <summary>
    /// Host-client pair of health manager components of the entity.
    /// </summary>
    private readonly HostClientPair<HealthManager> _healthManager;

    /// <summary>
    /// Boolean indicating whether the health manager of the client entity is allowed to die.
    /// </summary>
    private bool _allowDeath;
    private Hkmp.Math.Vector2 _dropOrigin;
    private readonly bool _syncHealth;
    private readonly bool _versionProtection;
    private ulong _protectionStamp;
    private static readonly Dictionary<HealthManager, HealthManagerComponent> SnapshotReplicas = new();
    private readonly ClientUpdateManager _updates;
    private uint _contactReceipt;
    private static readonly Dictionary<HealthManager, HealthManagerComponent> SnapshotHosts = new();
    private Dictionary<int, (float Until, uint Spell)> _attackEvasion;
    private Dictionary<ushort, ushort> _nailCredits;
    private bool _creditChanged;
    private readonly string _scene;
    private readonly ushort _entityId;
    private static readonly bool TraceHealth = System.Environment.GetEnvironmentVariable("HKMP_PHASE1_TRACE") == "1";
    private EnemyHealthSnapshot _snapshot;
    internal BossSpectator Encounter { get; set; }
    internal RecentBossDamage History { get; private set; }
    private int? _attacker;

    internal static void RecordEffective(HealthManager victim, int before, int? attacker = null) {
        if (!SnapshotHosts.TryGetValue(victim, out var part) || part.IsControlled || part.Encounter == null) return;
        var amount = before - System.Math.Max(0, victim.hp);
        if (amount <= 0 || (attacker ?? part._attacker) is not int source ||
            part.Encounter.DamageOwner(source) is not { } owner) return;
        part.History = (part.History ?? new RecentBossDamage()).WithHit(owner, amount);
        part._creditChanged = true;
        if (TraceHealth) UnityEngine.Debug.Log($"[M08] damage entity={part._entityId} owner={owner.Peer}/{owner.Visit} hp={before}->{victim.hp} revision={part._snapshot?.Revision + 1} amount={amount}");
    }

    private readonly string _terminalJournal;
    internal string ReplicaDeathEntry { private get; set; }
    private int _nativeMaximum;
    private bool _levelResolved;
    private HealthProgress? _progress;
    private int _projectedHp;
    private bool _encounterMember;
    private readonly bool _bossPool;
    private int Bonus(SessionPopulation population) => _bossPool ? population.BossBonus : 100;
    // Native integration also used by HKMultiplayerMOD EnemySync (MIT, THIRD_PARTY.md).
    private static readonly System.Reflection.FieldInfo BattleSceneField = typeof(HealthManager).GetField("battleScene",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

    internal static GameObject NativeBattle(HealthManager actor) => BattleSceneField.GetValue(actor) as GameObject;

    internal void SetEncounterMember(bool member) => _encounterMember = member;
    internal int Maximum => _progress is { } p && _updates.Population is { } pop
        ? p.ScaledMaximum(pop.Count, Bonus(pop)) : 0;

    // Called at existing native health publication points, before the old projection is replaced.
    // HealthManager.Start selects the statue tier *after* scene registration.
    // Keep the native selection as the base, not as damage to the scaled bar.
    internal static void StartChallenge(On.HealthManager.orig_Start orig, HealthManager actor) {
        var before = actor.hp;
        orig(actor);
        if (!actor || actor.hp == before || !BossRoster.Godhome(actor.gameObject.scene.name)) return;
        if (!SnapshotHosts.TryGetValue(actor, out var part)) {
            if (SnapshotReplicas.TryGetValue(actor, out var replica) && replica._progress != null)
                actor.hp = replica._projectedHp;
            return;
        }
        if (!part._encounterMember || part._updates.Population is not { } population) return;
        part._nativeMaximum = actor.hp;
        if (part._progress is not { } current) return;
        part._progress = current with { NativeMaximum = actor.hp };
        part.ApplyProjection(population);
        if (!part.IsControlled) part.PublishHealth(false);
    }

    private void ProjectHost() {
        var population = _updates.Population;
        if (population == null || !_syncHealth || _nativeMaximum <= 0) return;
        var native = _healthManager.Host;
        var p = _progress ?? new HealthProgress(_nativeMaximum, _nativeMaximum, _nativeMaximum, _encounterMember);
        if (_progress == null || native.hp != _projectedHp) {
            int current = System.Math.Max(0, native.hp);
            int maximum = _progress == null ? _nativeMaximum : p.ScaledMaximum(_lastPopulation, _lastBonus);
            p = p with { Current = current, Maximum = System.Math.Max(maximum, current) };
        }
        _progress = p with { EncounterMember = _encounterMember };
        ApplyProjection(population);
    }

    private NativeStagger _stagger;
    private int _lastPopulation = 1;
    private int _lastBonus = 100;
    internal int AppliedStaggerScale => HealthScale.Percent(_lastPopulation, _lastBonus);
    private int ScaleEncounter(int native) => HealthScale.AtPercent(native, AppliedStaggerScale);
    private int ProjectCurrentPool() {
        var population = _updates.Population;
        return _progress.Value.Project(population.Count, Bonus(population));
    }

    private void ApplyProjection(SessionPopulation population) {
        var p = _progress.Value;
        _lastPopulation = population.Count;
        _lastBonus = Bonus(population);
        if (!IsControlled) _stagger?.Project(AppliedStaggerScale);
        _projectedHp = p.Project(population.Count, _lastBonus);
        if (_healthManager.Host) _healthManager.Host.hp = _projectedHp;
        if (_healthManager.Client) _healthManager.Client.hp = _projectedHp;
    }

    // Keep the authored operands intact for Heavy Blow, pooled actors and
    // snapshot transfer. Scale only the two native STUN DAMAGE comparisons.
    private static bool CompareStagger(On.HutongGames.PlayMaker.Actions.IntCompare.orig_OnEnter orig,
        HutongGames.PlayMaker.Actions.IntCompare action) {
        var limit = action.integer2;
        if (!NativeStagger.IsCounter(action.integer1.Name, limit.Name) || action.everyFrame || limit.Value <= 0 ||
            !action.Owner.TryGetComponent<HealthManager>(out var actor) ||
            !SnapshotHosts.TryGetValue(actor, out var part) || part.IsControlled || !part._encounterMember ||
            part._updates.Population == null) return false;
        var stun = part._stagger ??= NativeStagger.Bind(actor);
        if (stun == null || !stun.Owns(action.Fsm)) return false;
        stun.Project(part.AppliedStaggerScale);
        if (action.State.Name == "Max Check") stun.ResetCombo();
        var threshold = part.ScaleEncounter(limit.Value);
        action.integer2 = new HutongGames.PlayMaker.FsmInt { Value = threshold };
        try { orig(action); }
        finally { action.integer2 = limit; }
        return true;
    }

    internal NativeStagger StaggerFor(PlayMakerFSM fsm) {
        if (!_encounterMember || _updates.Population == null || !_healthManager.Host) return null;
        _stagger ??= NativeStagger.Bind(_healthManager.Host);
        return _stagger != null && _stagger.Owns(fsm.Fsm) ? _stagger : null;
    }

    // The game derives some cutoffs from a one-time GetHP (half health,
    // quarters, a summon percentage). Let it do the original integer maths
    // once, in native units, even if the first population already arrived.
    internal static void ReadPhaseBasis(On.GetHP.orig_OnEnter orig, GetHP read) {
        orig(read);
        if (read.storeValue.IsNone || !read.Owner.TryGetComponent<HealthManager>(out var hp) ||
            !SnapshotHosts.TryGetValue(hp, out var part) || part.IsControlled || !part._encounterMember ||
            part._lastPopulation <= 1 || FSMUtility.GetSafe(read.target, read) != hp.gameObject)
            return;

        var setup = read.State.Actions;
        // Never convert a health writeback, damage or a live attack test.
        if (setup.Any(step => step is SetHP or IntCompare or IntTestToBool)) return;
        bool Computes(FsmInt operand) => !string.IsNullOrEmpty(operand.Name) &&
            (operand.Name == read.storeValue.Name || setup.Any(step => step switch {
                HutongGames.PlayMaker.Actions.IntOperator op => op.storeResult.Name == operand.Name,
                HutongGames.PlayMaker.Actions.ConvertFloatToInt convert => convert.intVariable.Name == operand.Name,
                _ => false
            }));
        if (!read.Fsm.States.SelectMany(state => state.Actions).Any(step => step switch {
                IntCompare compare => Computes(compare.integer2),
                IntTestToBool test => Computes(test.int2),
                _ => false
            })) return;

        // A native SetHP can select a different pool in this very frame,
        // before the normal update refreshes _projectedHp (e.g. Grimm).
        if (part._progress is { } pool && read.storeValue.Value == pool.Project(part._lastPopulation, part._lastBonus))
            read.storeValue.Value = pool.Project(1);
    }

    internal static void CompareNativeHealth(On.HutongGames.PlayMaker.Actions.IntCompare.orig_OnEnter orig,
        IntCompare action) {
        if (CompareStagger(orig, action)) return;
        var current = action.integer1;
        var threshold = action.integer2;
        if (action.everyFrame || !ProjectComparison(action, ref action.integer1, ref action.integer2)) {
            orig(action);
            return;
        }
        try { orig(action); }
        finally {
            action.integer1 = current;
            action.integer2 = threshold;
        }
    }

    internal static void TestNativeHealth(On.HutongGames.PlayMaker.Actions.IntTestToBool.orig_OnEnter orig,
        IntTestToBool action) {
        var current = action.int1;
        var threshold = action.int2;
        if (action.everyFrame || !ProjectComparison(action, ref action.int1, ref action.int2)) {
            orig(action);
            return;
        }
        try { orig(action); }
        finally {
            action.int1 = current;
            action.int2 = threshold;
        }
    }

    private static bool ProjectComparison(FsmStateAction action, ref FsmInt left, ref FsmInt right) {
        var threshold = right;
        var current = left;
        if (threshold.Value <= 0 ||
            string.IsNullOrEmpty(current.Name) || !action.Owner.TryGetComponent<HealthManager>(out var health) ||
            !SnapshotHosts.TryGetValue(health, out var part) || part.IsControlled || !part._encounterMember ||
            part._updates.Population == null ||
            !action.State.Actions.TakeWhile(step => step != action).Any(step => step switch {
                HutongGames.PlayMaker.Actions.GetFsmInt read => string.IsNullOrEmpty(threshold.Name) &&
                    read.storeValue.Name == current.Name && read.fsmName.Value == "health_manager_enemy" &&
                    read.variableName.Value == "HP" && read.Fsm.GetOwnerDefaultTarget(read.gameObject) == action.Owner,
                GetHP read => read.storeValue.Name == current.Name &&
                    FSMUtility.GetSafe(read.target, read) == health.gameObject,
                _ => false
            })) return false;

        // Only the simulated actor reads the wound. Do not replace the live FSM
        // variable, the authored threshold, or the output booleans/events.
        var scaled = part.ScaleEncounter(threshold.Value);
        var comparisonHp = health.hp;
        if (comparisonHp == scaled && comparisonHp == part._projectedHp && part._progress is { } wound)
            comparisonHp += wound.CompareToThreshold(threshold.Value);
        right = new FsmInt { Value = scaled };
        left = new FsmInt { Value = comparisonHp };
        return true;
    }

    // Preserve native SetHP side effects and FSM variables. Only self-authored full refills use
    // the encounter denominator. Companion hits also use SetHP, but target a different actor.
    internal static bool TryScaledRefill(SetHP action, out int maximum) {
        maximum = 0;
        if (action.hp.IsNone || !action.Owner.TryGetComponent<HealthManager>(out var hp) ||
            !SnapshotHosts.TryGetValue(hp, out var part) || part.IsControlled ||
            part._updates.Population == null || FSMUtility.GetSafe(action.target, action) != hp.gameObject)
            return false;

        // Friendly? chooses the authored health pool (20 or 1 in the
        // Abyss). A repeated selector must not heal a stored wound.
        if (part._terminalJournal != null && action.State.Name == "Friendly?" && action.hp.Value > 0) {
            var selected = action.hp.Value;
            var pool = part._snapshot?.Returned != true && part._progress is { } wound
                ? wound
                : new HealthProgress(selected, selected, selected, false);
            part._nativeMaximum = selected;
            part._progress = pool with { NativeMaximum = selected };
            part.ApplyProjection(part._updates.Population);
            maximum = part._projectedHp;
            if (part._snapshot?.Progress != part._progress) part.PublishHealth(false);
            return true;
        }

        // Native Nail and rematch level selectors can run after projection.
        // Keep the chosen base and wound through handover. Summons also
        // read the win count, but their pooled Reset isn't a level choice.
        if ((part.Encounter != null || part._encounterMember) && action.hp.Value > 0 &&
            action.Fsm.States.Any(state => state.Actions.OfType<HutongGames.PlayMaker.Actions.GetPlayerDataInt>()
                .Any(read => read.intName.Value == nameof(PlayerData.nailSmithUpgrades) ||
                    read.intName.Value == nameof(PlayerData.greyPrinceDefeats) &&
                    state.Transitions.Any(edge => edge.ToState == action.State.Name)))) {
            if (!part._levelResolved) {
                part._levelResolved = true;
                var pool = part._progress ?? new HealthProgress(part._nativeMaximum,
                    part._nativeMaximum, part._nativeMaximum, part._encounterMember);
                part._progress = pool with { NativeMaximum = action.hp.Value };
            }
            maximum = part.ProjectCurrentPool();
            return true;
        }

        // THK's zero-HP transition installs a second, smaller health
        // pool. It is an authored amount, not a percentage of the first.
        // Separate life bars initialized by the native phase transition. A
        // refill can be larger than the opening pool (Oro after Mato joins).
        // In both native Oblobble pairs, GetHP already reads projected HP. Project only
        // the authored addition and cap, not the wounded survivor a second time.
        if (part._encounterMember && action.Fsm.Name == "Set Rage" && action.State.Name == "Set" &&
            action.Fsm.Variables.FindFsmInt("HP Add") is { Value: > 0 } add &&
            action.Fsm.Variables.FindFsmInt("HP Max") is { Value: > 0 } cap) {
            var limit = part.ScaleEncounter(cap.Value);
            var healed = System.Math.Min(limit, hp.hp + part.ScaleEncounter(add.Value));
            part._nativeMaximum = cap.Value;
            part._progress = new HealthProgress(cap.Value, healed, limit, true);
            maximum = part.ProjectCurrentPool();
            return true;
        }
        if (part._encounterMember && BossRoster.Godhome(hp.gameObject.scene.name) &&
            action.hp.Value > 1 && ((action.Fsm.Name, action.State.Name) is
                ("nailmaster", "Reactivate") or ("Control", "Begin Rage" or "Acended HP") ||
                action.Owner.scene.name == "GG_Radiance" && action.State.Name == "Scream" ||
                part._scene == BossRoster.Ordeal && action.State.Name == "Set Pos" && string.IsNullOrEmpty(action.hp.Name))) {
            var next = action.hp.Value;
            part._nativeMaximum = next;
            part._progress = new HealthProgress(next, next, next, true);
            maximum = part.ProjectCurrentPool();
            return true;
        }
        if (part._encounterMember && action.Fsm.Name == "Phase Control" &&
            action.State.Name is "Set Phase 4" or "Hornet Cancel" &&
            action.hp.Value > 0 && string.IsNullOrEmpty(action.hp.Name)) {
            maximum = part.ScaleEncounter(action.hp.Value);
            return true;
        }
        if (string.IsNullOrEmpty(action.hp.Name)) {
            if (action.hp.Value != part._nativeMaximum) return false;
        } else {
            // Some native ZERO HP branches restore a self-GetHP captured on entry. Its value
            // can be the old party maximum. Match that authored read/write pair, never its number.
            var states = action.Fsm.States;
            // Ordeal pool slots can defer the matching refill until
            // reactivation. Their Init/GetHP can predate a population change.
            if (part._scene != BossRoster.Ordeal && !states.Any(state => state.Transitions.Any(edge =>
                edge.FsmEvent.Name == "ZERO HP" && edge.ToState == action.State.Name))) return false;
            if (!states.SelectMany(state => state.Actions).OfType<GetHP>().Any(read =>
                read.storeValue.Name == action.hp.Name && FSMUtility.GetSafe(read.target, read) == hp.gameObject))
                return false;
        }
        var population = part._updates.Population;
        maximum = HealthScale.PoolMaximum(part._nativeMaximum, population.Count, part._encounterMember, part.Bonus(population));
        return true;
    }

    internal HealthManager NativeHost => _healthManager.Host;
    private int? PublishedHp => _progress.HasValue ? _projectedHp : _snapshot?.Hp;

    // A demoted simulator has already published this revision. Its previously
    // dormant copy still needs the same HP even though Follows rejects a replay.
    internal void PrepareReplica() {
        if (_healthManager.Client && PublishedHp is int hp) _healthManager.Client.hp = hp;
    }

    internal bool RestoreLivingHp(int hp, HealthProgress? progress) {
        if (IsTerminal || !_healthManager.Host || !_healthManager.Client) return false;
        _progress = progress;
        if (_updates.Population is { } pop && _nativeMaximum > 0) {
            _progress ??= new HealthProgress(_nativeMaximum, hp, System.Math.Max(_nativeMaximum, hp), _encounterMember);
            _encounterMember = _progress.Value.EncounterMember;
            ApplyProjection(pop);
        } else _healthManager.Host.hp = _healthManager.Client.hp = hp;
        _snapshot = null;
        _contactReceipt = 0;
        _nailCredits = null;
        _creditChanged = false;
        _attackEvasion?.Clear();
        return true;
    }

    public bool IsTerminal => _snapshot?.Dead == true;

    /// <summary>
    /// The last value for the "invincible" variable of the health manager.
    /// </summary>
    private bool _lastInvincible;

    /// <summary>
    /// The last value for the "invincibleFromDirection" variable of the health manager.
    /// </summary>
    private int _lastInvincibleFromDirection;

    public HealthManagerComponent(
        NetClient netClient,
        ushort entityId,
        HostClientPair<GameObject> gameObject,
        HostClientPair<HealthManager> healthManager,
        bool syncHealth,
        bool versionProtection, bool encounterMember, bool bossPool
    ) : base(netClient, entityId, gameObject) {
        _healthManager = healthManager;
        _nativeMaximum = gameObject.Host.GetComponent<ShadeBinding>() ? 0 : healthManager.Host.hp;
        _encounterMember = encounterMember;
        _bossPool = bossPool;
        _updates = netClient.UpdateManager;
        _syncHealth = syncHealth;
        _versionProtection = versionProtection;
        // Additive scene actors and persistent pool members share the registering room’s entity IDs and lease.
        _scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        _entityId = entityId;

        // Both placed and pooled Siblings perform their death and
        // journal entry themselves instead of using EnemyDeathEffects.
        if (healthManager.Host.hasSpecialDeath &&
            (entityId >= OrdinarySpawnCatalog.Authored || ObjectPool.IsSpawned(gameObject.Host))) {
            var control = healthManager.Host.gameObject.LocateMyFSM("Control");
            if (control && control.Fsm.GlobalTransitions.Any(t =>
                    t.FsmEvent.Name == "ZERO HP" && t.ToState == "Journal Entry?"))
                _terminalJournal = control.FsmVariables.FindFsmString("PlayerData Name")?.Value;
        }

        _lastInvincible = healthManager.Host.IsInvincible;
        _lastInvincibleFromDirection = healthManager.Host.InvincibleFromDirection;

        if (syncHealth) {
            SnapshotReplicas.Add(healthManager.Client, this);
            SnapshotHosts.Add(healthManager.Host, this);
        }
        On.HealthManager.Die += HealthManagerOnDie;
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdate;
    }

    internal static bool IsEncounterRelease(HealthManager target) =>
        SnapshotHosts.TryGetValue(target, out var host) && host._snapshot?.EncounterRelease == true;

    internal static bool BeginRelease(HealthManager target, bool inEncounter) {
        // Fence previously delivered hits and native returns even when the HP is unchanged.
        if (target.deathReset && SnapshotHosts.TryGetValue(target, out var host) && !host.IsControlled) {
            host._attackEvasion?.Clear();
            host.SetEncounterMember(inEncounter);
            host.PublishHealth(false, encounterRelease: inEncounter);
            return true;
        }
        return false;
    }

    public static bool UsesAuthoritySoul(HealthManager target) => IsHealthReplica(target);

    internal static bool IsHealthReplica(HealthManager target) => SnapshotReplicas.ContainsKey(target);

    internal static uint? DropKey(HealthManager target, out Hkmp.Math.Vector2 origin) {
        origin = null;
        if (!SnapshotHosts.TryGetValue(target, out var part) && !SnapshotReplicas.TryGetValue(target, out part))
            return null;
        origin = part._dropOrigin;
        // A pooled owner's Die runs before publication. Replicas already hold that outcome.
        var revision = part._snapshot?.Revision ?? 0;
        if (!part.IsControlled && !part.IsTerminal) revision++;
        return DropSeeds.EnemyKey(part._scene, part._entityId, part.SpawnEpoch, revision);
    }

    public static void RecordRemoteSoul(HealthManager target, ushort actor) {
        if (!SnapshotHosts.TryGetValue(target, out var health) || health.IsControlled || health.IsTerminal) return;
        health._nailCredits ??= new Dictionary<ushort, ushort>();
        health._nailCredits.TryGetValue(actor, out var count);
        health._nailCredits[actor] = checked((ushort)(count + 1));
        health._creditChanged = true;
    }

    internal static bool MayDamage(HealthManager target, ushort peer, PlayerManager players) =>
        !EntityProcessor.PersonalTargets.Contains(target) &&
        (!SnapshotHosts.TryGetValue(target, out var host) ||
            !SaveDataMapping.HostileMiner(host._scene, host._entityId) || players.CanFightMyla(peer));

    internal static void OnHit(On.HealthManager.orig_Hit orig, HealthManager self, HitInstance hit, PlayerManager players) {
        if (hit.Source &&
            SnapshotHosts.TryGetValue(self, out var host) && !host.IsControlled) {
            var source = hit.Source.transform;
            var hero = HeroController.instance;
            // Remote player IDs are ushorts, leaving -1 for the local Knight.
            int? attacker = PlayableHero.Forwarded || (hero && source.IsChildOf(hero.transform)) ||
                hit.Source.GetComponentInParent<OwnedDamageSource>() is { IsLocal: true } ||
                OwnedSpellEmissions.NativeContact(hit.Source) != null
                ? -1 : players.FindRemoteAttacker(source);
            var owner = attacker ?? (OwnedContacts.Pending(hit.Source) != null ? -1 : (int?)null);
            if (attacker is >= 0 && !MayDamage(self, (ushort)attacker.Value, players)) return;
            // Hornet in Hallownest v0.8 HitBridgeModule.SendTakeDamage (MIT)
            // wakes native sleeping responders before Hit. Only replay it for a
            // committed remote contact, after personal eligibility was checked.
            if (attacker is >= 0 && hit.Source.TryGetComponent<OwnedDamageSource>(out var contact) &&
                contact.VisitorContact) FSMUtility.SendEventToGameObject(self.gameObject, "TAKE DAMAGE");
            var previous = host._attacker;
            host._attacker = owner;
            try {
                if (attacker.HasValue && hit.AttackType is (AttackTypes.Nail or AttackTypes.Spell))
                    host.HitForAttacker(orig, self, hit, attacker.Value);
                else orig(self, hit);
            } finally { host._attacker = previous; }
            return;
        }

        if (!SnapshotReplicas.TryGetValue(self, out var replica)) {
            // A remote slash still has a real collider, even without a replica.
            // It must not consume a personal bounce or write a bystander's Journal.
            if (EntityProcessor.PersonalTargets.Contains(self) && hit.Source &&
                players.FindRemoteAttacker(hit.Source.transform).HasValue) return;
            orig(self, hit);
            return;
        }

        // Adapted from HKMultiplayerMOD EnemySync.HitWithoutDamage (MIT).
        // Keep native feedback local. Only a committed health snapshot may kill the replica.
        var hp = self.hp;
        if (hp <= 0 || self.isDead) return;
        var use = OwnedContacts.Pending(hit.Source);
        if (use == null && hit.Source && PlayableHero.Forwarded && (Server.Save.CampaignFiles.Hosting ||
            Server.Save.CampaignFiles.CharacterBootstrap != null)) {
            var damage = hit.DamageDealt * hit.Multiplier;
            if (damage > 0 && damage <= 2 * OwnedContact.Grades) {
                var grade = Mathf.Max(1, Mathf.RoundToInt(damage)) - 1;
                var group = hit.AttackType switch { AttackTypes.Nail => 0, AttackTypes.Spell => 1, _ => 2 };
                use = new OwnedContacts.Use {
                    Source = hit.Source, Activation = OwnedContacts.NextActivation(), Landed = true,
                    ContactIndex = grade >= OwnedContact.Grades ? OwnedContact.Upper : 0,
                    Variant = (byte)(OwnedContact.Visitor + group * OwnedContact.Grades + grade % OwnedContact.Grades)
                };
            }
        }
        var direction = use == null ? 0 : hit.GetActualDirection(self.transform);
        self.hp = System.Math.Max(2, hp); // damageOverride can still subtract one.
        hit.Multiplier = 0f;
        try {
            if (OwnedSpellEmissions.NativeContact(hit.Source) != null)
                replica.HitForAttacker(orig, self, hit, -1);
            else orig(self, hit);
        } finally {
            if (self) self.hp = hp;
        }
        if (use != null && (use.Landed || use.Source)) replica.SubmitContact(use, direction);
    }

    internal static bool RecordOwnedContact(HealthManager target, OwnedContacts.Use use, float direction) {
        if (!SnapshotReplicas.TryGetValue(target, out var replica)) return false;
        replica.SubmitContact(use, direction);
        return true;
    }

    private void SubmitContact(OwnedContacts.Use use, float direction) {
        if (_snapshot is { Dead: false, Returned: false } observed) {
            var contact = new OwnedContact {
                Room = _updates.Room, Activation = use.Activation, Target = _entityId,
                ContactIndex = use.Source ? checked(++use.ContactIndex) : 0,
                Epoch = observed.Epoch, Release = observed.Release, Direction = direction, Variant = use.Variant
            };
            if (contact.VisitorHit && PlayableHero.HasStatus(contact.Activation))
                contact.ContactIndex++;
            if (TraceHealth) {
                var wire = new Networking.Packet.Packet();
                contact.WriteData(wire);
                Logger.Info($"[T11] owner contact activation={use.Activation} wire={System.Convert.ToBase64String(wire.ToArray())}");
            }
            _updates.AddRoomCommand(contact);
        }
    }

    private void HitForAttacker(On.HealthManager.orig_Hit orig, HealthManager target, HitInstance hit, int attacker) {
        const string evasionField = "evasionByHitRemaining";
        _attackEvasion ??= new Dictionary<int, (float, uint)>();
        var now = Time.time;
        _attackEvasion.TryGetValue(attacker, out var previous);
        var spell = hit.Source.TryGetComponent<OwnedDamageSource>(out var source) ? source.AdmittedSpell : 0u;
        // This projectile's next ordinal already passed native evasion on its caster.
        // Packet spacing is not the interval between the two physics contacts.
        var remainingBefore = spell != 0 && spell == previous.Spell ? 0f : Mathf.Max(0, previous.Until - now);
        var hp = target.hp;
        var sharedEvasion = ReflectionHelper.GetField<HealthManager, float>(target, evasionField);
        ReflectionHelper.SetField(target, evasionField, remainingBefore);
        try {
            // The native method still decides direction, blocking and the resulting cooldown.
            orig(target, hit);
        } finally {
            var remaining = ReflectionHelper.GetField<HealthManager, float>(target, evasionField);
            if (target.hp < hp || remaining > remainingBefore)
                _attackEvasion[attacker] = (now + remaining, spell);
            ReflectionHelper.SetField(target, evasionField, Mathf.Max(sharedEvasion, remaining));
        }
    }

    /// <summary>
    /// Callback method for when the health manager dies.
    /// </summary>
    /// <param name="orig">The original method.</param>
    /// <param name="self">The health manager instance.</param>
    /// <param name="attackDirection">The direction of the attack that caused the death.</param>
    /// <param name="attackType">The type of attack that caused the death.</param>
    /// <param name="ignoreEvasion">Whether to ignore evasion.</param>
    private void HealthManagerOnDie(
        On.HealthManager.orig_Die orig,
        HealthManager self,
        float? attackDirection,
        AttackTypes attackType,
        bool ignoreEvasion
    ) {
        if (self != _healthManager.Host && self != _healthManager.Client) {
            orig(self, attackDirection, attackType, ignoreEvasion);
            return;
        }

        if (self == _healthManager.Client) {
            if (!_allowDeath) {
                Logger.Info("HealthManager Die was called on client entity");
            } else {
                Logger.Info("HealthManager Die was called on client entity, but it is allowed death");

                orig(self, attackDirection, attackType, ignoreEvasion);

                _allowDeath = false;
            }

            return;
        }

        Logger.Info("HealthManager Die was called on host entity");

        if (_syncHealth && !IsControlled && !IsTerminal) {
            if (self.hasSpecialDeath) {
                // ZERO HP drives the native stagger/head transition. It can refill HP synchronously.
                orig(self, attackDirection, attackType, ignoreEvasion);
                if (_terminalJournal != null) {
                    // A spawned Sibling retreats before recycling. Close this
                    // life now, but keep the pool slot usable by the next one.
                    var pooled = ObjectPool.IsSpawned(self.gameObject);
                    PublishHealth(!pooled, attackDirection, attackType, ignoreEvasion, returned: pooled);
                } else if (_scene == BossRoster.Ordeal && self) {
                    // ZERO HP returns a warrior to its authored pool. Some
                    // slots refill immediately, others wait for Activate.
                    // Fence contacts from that life in both cases.
                    _attackEvasion?.Clear();
                    PublishHealth(false, returned: self.hp <= 0, encounterRelease: true);
                } else if (self && !self.isDead && self.hp > 0) PublishHealth(false);
                return;
            }
            if (self.deathReset && !self.isDead) {
                orig(self, attackDirection, attackType, ignoreEvasion);
                PublishHealth(false, attackDirection, attackType, ignoreEvasion, returned: true);
                return;
            }
            if (self.isDead) return;
            var body = self.gameObject;
            var origin = DropSeeds.Origin(self);
            if (ObjectPool.IsSpawned(body)) {
                orig(self, attackDirection, attackType, ignoreEvasion);
                var recycled = body && !ObjectPool.IsSpawned(body);
                PublishHealth(!recycled, attackDirection, attackType, ignoreEvasion, returned: recycled, origin: origin);
                return;
            }
            PublishHealth(true, attackDirection, attackType, ignoreEvasion, origin: origin);
        }
        orig(self, attackDirection, attackType, ignoreEvasion);
        if (_syncHealth) return;

        var data = new EntityNetworkData {
            Type = EntityComponentType.Death
        };

        if (attackDirection.HasValue) {
            data.Packet.Write(true);
            data.Packet.Write(attackDirection.Value);
        } else {
            data.Packet.Write(false);
        }

        data.Packet.Write((byte)attackType);

        data.Packet.Write(ignoreEvasion);

        SendData(data);
    }

    /// <summary>
    /// Callback method for updates to check whether invincibility changes.
    /// </summary>
    private void OnUpdate() {
        if (!_healthManager.Host || IsTerminal) return;
        if (_updates.Population is { } population && _progress is { } p &&
            (_lastPopulation != population.Count || _lastBonus != Bonus(population) ||
             !IsControlled && p.EncounterMember != _encounterMember)) {
            if (IsControlled) ApplyProjection(population);
            else if (_snapshot?.Returned != true) PublishHealth(false);
            else if (_healthManager.Host.hp == _projectedHp) {
                // Roster changes project an idle slot's health without publishing another return.
                ApplyProjection(population);
            }
        }
        if (IsControlled) return;
        if (_snapshot is { Returned: true, Hp: 0 }) {
            if (!_healthManager.Host.gameObject.activeInHierarchy || _healthManager.Host.hp <= 0) return;
            _attackEvasion?.Clear();
            PublishHealth(false, encounterRelease: false);
        }
        if (_syncHealth && (_creditChanged || _healthManager.Host.hp != PublishedHp)) PublishHealth(false);
        var invincible = _healthManager.Host.IsInvincible;
        var direction = _healthManager.Host.InvincibleFromDirection;
        var newWriter = _versionProtection && (_protectionStamp >> 32) != RoomLease;
        if (!newWriter && invincible == _lastInvincible && direction == _lastInvincibleFromDirection) return;

        _lastInvincible = invincible;
        _lastInvincibleFromDirection = direction;
        var data = new EntityNetworkData { Type = EntityComponentType.Invincibility };
        data.Packet.Write(invincible);
        data.Packet.Write((byte)direction);
        if (_versionProtection) {
            _protectionStamp = newWriter ? ((ulong)RoomLease << 32) + 1 : checked(_protectionStamp + 1);
            data.Packet.Write(_protectionStamp);
        }
        SendData(data);
    }
    
    /// <inheritdoc />
    public override void InitializeHost() {
        if (_syncHealth && _healthManager.Host && _snapshot == null) PublishHealth(false);
    }

    // A scripted death may terminate in PlayMaker without a final Die call.
    // Never claim a refill, vulnerable interval or phase change as the end.
    internal bool AtZero => _healthManager.Host && _healthManager.Host.hp <= 0;

    internal void FinishScriptedDeath() {
        if (!IsControlled && !IsTerminal) PublishHealth(true);
    }

    private void PublishHealth(bool dead, float? direction = null, AttackTypes attack = default, bool ignoreEvasion = false,
        bool returned = false, bool? encounterRelease = null, Hkmp.Math.Vector2 origin = null) {
        if (dead && _updates.Population != null) _healthManager.Host.hp = 0;
        ProjectHost();
        var revision = (_snapshot?.Revision ?? 0) + 1;
        _snapshot = new EnemyHealthSnapshot {
            Scene = _scene,
            Lease = RoomLease,
            Epoch = SpawnEpoch,
            Revision = revision, ContactReceipt = _contactReceipt,
            Release = returned || encounterRelease.HasValue ? revision : _snapshot?.Release ?? 0,
            Hp = dead ? 0 : System.Math.Max(0, _healthManager.Host.hp),
            Progress = _progress,
            Dead = dead,
            Returned = returned,
            EncounterRelease = encounterRelease ?? _snapshot?.EncounterRelease ?? false,
            Direction = direction,
            Attack = (byte)attack,
            IgnoreEvasion = ignoreEvasion,
            BossDamage = History,
            NailCredits = _nailCredits
        };
        var data = _snapshot.Encode();
        data.DropOrigin = origin;
        SendData(data);
        _creditChanged = false;
        TraceSnapshot("publish");
    }

    private void TraceSnapshot(string operation) {
        if (TraceHealth) Logger.Info($"[Seamless Phase1] {operation} scene={_scene} entity={_entityId} " +
            $"rev={_snapshot.Revision} hp={_snapshot.Hp} max={Maximum} population={_lastPopulation} pool={_progress} dead={_snapshot.Dead} returned={_snapshot.Returned}");
    }

    /// <inheritdoc />
    public override void Update(EntityNetworkData data, bool alreadyInSceneUpdate) {
        Logger.Info("Received health manager update");

        if (data.Type == EntityComponentType.OwnedContact && !alreadyInSceneUpdate) {
            var contact = OwnedContact.FromAuthorityDispatch(data.Packet);
            if (contact.VisitorHit && contact.ContactIndex is OwnedContact.Confirmed or OwnedContact.Blocked) {
                var confirmed = contact.ContactIndex == OwnedContact.Confirmed && !IsTerminal &&
                    _snapshot != null && contact.Room == _updates.Room && contact.Target == _entityId &&
                    contact.Epoch == SpawnEpoch && contact.Release == _snapshot.Release;
                PlayableHero.SettleStatus(confirmed ? _healthManager.Client : null, contact.Activation);
                return;
            }
            if (IsControlled) return;
            if (contact.Receipt <= _contactReceipt || _snapshot == null || IsTerminal ||
                contact.Epoch != SpawnEpoch || contact.Release != _snapshot.Release) return;
            _contactReceipt = contact.Receipt;
            var before = _snapshot.Revision;
            var previousOwner = _attacker;
            _attacker = contact.Owner;
            try { OwnedContacts.Apply(_healthManager.Host, contact); }
            finally { _attacker = previousOwner; }
            // Die/return may already have committed the receipt inside the native callback.
            if (_snapshot.Revision == before) PublishHealth(false);
            Logger.Info($"[T11] settled owner={contact.Owner} activation={contact.Activation} target={_entityId} receipt={contact.Receipt} hp={_snapshot.Hp} rev={_snapshot.Revision}");
            return;
        }

        if (!IsControlled) {
            Logger.Info("  Entity was not controlled");
            return;
        }

        if (data.Type == EntityComponentType.HealthSnapshot && _syncHealth) {
            var state = EnemyHealthSnapshot.Decode(data);
            if (state == null || state.Scene != _scene || state.Epoch != SpawnEpoch || !state.Follows(_snapshot)) return;
            _snapshot = state;
            _contactReceipt = state.ContactReceipt;
            _nailCredits = state.NailCredits;
            History = state.BossDamage;
            TraceSnapshot(alreadyInSceneUpdate ? "restore" : "apply");
            _progress = state.Progress;
            _levelResolved = _progress.HasValue;
            var hp = state.Hp;
            if (_progress is { } p && _updates.Population is { } population) {
                _encounterMember = p.EncounterMember;
                ApplyProjection(population);
                hp = _projectedHp;
            }
            if (_healthManager.Host) _healthManager.Host.hp = hp;
            if (!_healthManager.Client) return;
            _healthManager.Client.hp = hp;
            if (!state.Dead && !state.Returned) return;
            if (alreadyInSceneUpdate) {
                if (state.Dead) {
                    GameObject.Client.SetActive(false);
                    Encounter?.RestoreBattleCount();
                }
            } else {
                _allowDeath = true;
                _dropOrigin = data.DropOrigin;
                try {
                    _healthManager.Client.Die(state.Direction, (AttackTypes)state.Attack, state.IgnoreEvasion);
                    // Adapted from HKMultiplayerMOD EnemySync.ApplyHealth
                    // (7a04333, MIT). A silent replica cannot run the original
                    // ZERO HP journal branch. Only a fresh live death counts.
                    if (_terminalJournal != null && _healthManager.Client && !_healthManager.Client.isDead) {
                        _healthManager.Client.isDead = true;
                        EnemyDeathEffects.RecordKillForJournal(_terminalJournal);
                    } else if (state.Dead && !string.IsNullOrEmpty(ReplicaDeathEntry) &&
                             (!_encounterMember || _updates.Admitted)) {
                        // The network owns the corpse, but removing EnemyDeathEffects
                        // also removed its native journal callback on this replica.
                        EnemyDeathEffects.RecordKillForJournal(ReplicaDeathEntry);
                    }
                    if (state.Returned) {
                        _healthManager.Client.isDead = false;
                        _healthManager.Client.hp = hp;
                    }
                } finally {
                    _dropOrigin = null;
                    _allowDeath = false;
                }
            }
        } else if (data.Type == EntityComponentType.Death && !_syncHealth) {
            var attackDirection = new float?();
            if (data.Packet.ReadBool()) {
                attackDirection = data.Packet.ReadFloat();
            }

            var attackType = (AttackTypes) data.Packet.ReadByte();
            var ignoreEvasion = data.Packet.ReadBool();

            // Set a boolean to indicate that the client health manager is allowed to execute the Die method
            _allowDeath = true;
            _healthManager.Client.Die(attackDirection, attackType, ignoreEvasion);
        } else if (data.Type == EntityComponentType.Invincibility) {
            if (!data.AcceptProtection(RoomLease, alreadyInSceneUpdate, ref _protectionStamp)) return;
            var newInvincible = data.Packet.ReadBool();
            var newInvincibleFromDir = data.Packet.ReadByte();

            if (_healthManager.Host != null) {
                _healthManager.Host.IsInvincible = newInvincible;
                _healthManager.Host.InvincibleFromDirection = newInvincibleFromDir;
            }

            if (_healthManager.Client != null) {
                _healthManager.Client.IsInvincible = newInvincible;
                _healthManager.Client.InvincibleFromDirection = newInvincibleFromDir;
            }
        }
    }

    /// <inheritdoc />
    public override void Destroy() {
        if (_syncHealth) {
            SnapshotReplicas.Remove(_healthManager.Client);
            SnapshotHosts.Remove(_healthManager.Host);
        }
        On.HealthManager.Die -= HealthManagerOnDie;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdate;
    }
}
