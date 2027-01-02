// LandHit, CanTakePvpHit and target filtering adapted from HKMultiplayerMOD
// FriendlyDuel.cs (a0dfef8, MIT, Copyright (c) 2026 Yesid Robayo). See THIRD_PARTY.md.
using System;
using System.Collections.Generic;
using GlobalEnums;
using Hkmp.Networking.Packet.Data;
using Hkmp.Ui;
using UnityEngine;

namespace Hkmp.Game.Client.Entity;

// Observe stock attack windows without making a Knight an enemy. In particular,
// an enemy-layer IHitResponder also enters NailSlash's native pogo/recoil path.
internal sealed class KnightContacts {
    private readonly Action<ushort, uint, byte, int, int, uint> _hit;
    private HeroController _hero;
    private KnightImpulse _motion;
    private float _resistUntil;
    private uint _start;
    private bool _waitForRelease;
    private GameObject _oldBeam;
    internal readonly DuelEffects Effects = new();

    internal KnightContacts(Action<ushort, uint, byte, int, int, uint> hit) => _hit = hit;

    internal void Clear(bool settling = false) {
        if (_motion) _motion.Stop();
        if (_hero && _hero.TryGetComponent<KnightFlinch>(out var pose)) pose.enabled = false;
        _resistUntil = 0;
        if (!settling) Effects.ClearContacts();
        _hero = null;
        _oldBeam = null;
        _native.Clear();
        _open.Clear();
        _skills.Clear();
    }

    internal void Push(int direction, byte kind, bool duel) {
        if (Time.time < _resistUntil || direction is not (-1 or 1) || !duel && kind is not (>= 1 and <= 4)) return;
        var hero = HeroController.UnsafeInstance;
        if (!CanMove(hero, duel)) return;
        if (!_motion || _motion.gameObject != hero.gameObject) {
            if (!hero.TryGetComponent(out _motion)) _motion = hero.gameObject.AddComponent<KnightImpulse>();
        }
        // Local recovery is per recipient, independent of sender count, contact
        // acceptance and real HP invulnerability. It never drops damage events.
        _resistUntil = Time.time + (duel ? .24f : .42f);
        _motion.StartPush(hero, direction, kind, duel);
    }

    internal static bool CanMove(HeroController hero, bool duel) {
        if (hero != HeroController.UnsafeInstance || !Eligible(duel)) return false;
        var s = hero.cState;
        return s.onGround && !s.jumping && !s.doubleJumping && !s.wallJumping && !s.bouncing &&
               !s.dashing && !s.shadowDashing && !s.backDashing && !s.superDashing && !s.superDashOnWall &&
               !s.wallSliding && !s.swimming && !s.inAcid && !s.recoilingLeft && !s.recoilingRight &&
               (!hero.controlReqlinquished || s.focusing);
    }

    private static bool Recovering(HeroControllerStates s) =>
        s.hazardDeath || s.hazardRespawning || s.recoilFrozen || s.recoiling;

    // IsDreamReturning searches the global PlayMaker list. Read the same
    // variable on the actual hero with FSMUtility's pooled local lookup.
    internal static bool DreamReturning(HeroController hero) {
        var dream = FSMUtility.LocateFSM(hero.gameObject, "Dream Return");
        return dream && dream.FsmVariables.FindFsmBool("Dream Returning")?.Value == true;
    }

    private static bool Unavailable(HeroController hero, global::GameManager gm) =>
        !hero || !gm || !hero.isActiveAndEnabled || gm.gameState is not (GameState.PLAYING or GameState.PAUSED) ||
        gm.IsInSceneTransition || InGameCutsceneInfo.IsInCutscene || hero.cState.transitioning ||
        hero.transitionState != HeroTransitionState.WAITING_TO_TRANSITION ||
        hero.cState.dead || PlayerData.instance.atBench || hero.IsEnteringDream || DreamReturning(hero) ||
        SessionMenu.Spectator?.Watching != null;

    internal static bool CanChallenge() {
        var hero = HeroController.UnsafeInstance;
        var gm = global::GameManager.instance;
        return !Unavailable(hero, gm) && !Recovering(hero.cState) && !hero.controlReqlinquished &&
               (gm.isPaused || hero.acceptingInput);
    }

    // Spells and Nail Arts take control for their own animation. They don't
    // terminate a match and Focus remains vulnerable during the channel.
    private static bool UsingSkill(HeroController hero) {
        var s = hero.cState;
        if (s.focusing || s.spellQuake || s.castRecoiling) return true;
        // Stock Spell Control takes control before raising a hitbox. Its
        // fireball and scream paths never set HeroControllerStates.casting.
        if (hero.spellControl && hero.spellControl.ActiveStateName is
            "Fireball Antic" or "Fireball 1" or "Fireball 2" or "Fireball Recoil" or
            "Quake Antic" or "Quake1 Down" or "Quake1 Land" or "Quake2 Down" or "Q2 Land" or "Q2 Pillar" or
            "Scream Antic1" or "Scream Antic2" or "Scream Burst 1" or "Scream Burst 2" or
            "End Roar" or "End Roar 2" or "Scream End" or "Scream End 2" or
            "Focus Cancel" or "Focus Cancel 2" or "Focus Get Finish" or "Focus Get Finish 2") return true;
        var arts = FSMUtility.LocateFSM(hero.gameObject, "Nail Arts");
        return arts && arts.ActiveStateName is "Cyclone Start" or "Cyclone Spin" or "Cyclone Extend" or
            "Cyclone End" or "G Slash" or "Stop Move" or "Dash Slash" or "DSlash Move End";
    }

    internal static bool Interrupted() {
        var hero = HeroController.UnsafeInstance;
        return Unavailable(hero, global::GameManager.instance) ||
               hero.controlReqlinquished && !Recovering(hero.cState) && !UsingSkill(hero);
    }

    internal static bool Eligible(bool duel) {
        var hero = HeroController.UnsafeInstance;
        var gm = global::GameManager.instance;
        if (Unavailable(hero, gm) || Recovering(hero.cState)) return false;
        if (!duel && (gm.isPaused || hero.cState.isPaused)) return false;
        return !hero.controlReqlinquished && (hero.acceptingInput || duel && gm.isPaused) || UsingSkill(hero);
    }

    // Native CanTakeDamage + the normal (non-hazard) checks in TakeDamage.
    // FC36 doesn't consult, start or consume any of these protection timers.
    internal static bool Invulnerable() {
        var h = HeroController.UnsafeInstance;
        return !h || h.damageMode != DamageMode.FULL_DAMAGE || h.cState.invulnerable ||
               h.cState.shadowDashing || h.parryInvulnTimer > 0 || h.takeNoDamage ||
               Recovering(h.cState) || PlayerData.instance.GetBool(nameof(PlayerData.isInvincible));
    }

    // Stock damages_enemy uses Enter AND Stay. Unlike Slash, Cyclone, Wraiths
    // and Spirit have no LimitSendEvents. Use NonFatalHit's 0.2 s in game
    // time per victim of this cast, never a global timer or a packet replay.
    private sealed class Pulse {
        internal readonly byte Kind;
        internal readonly Collider2D Source;
        private readonly int _windows;
        private readonly Dictionary<ushort, double> _next = new();
        private double _start = -1;
        private int _segment = -1;
        private uint _id;
        internal uint Swing { get; private set; }
        internal bool Suppressed;
        internal bool Open => _start >= 0;

        internal Pulse(byte kind, Collider2D source, int windows = 1) {
            Kind = kind;
            Source = source;
            _windows = windows;
        }

        internal void Begin(double start) => _start = start;

        internal void End() {
            _start = -1;
            _segment = -1;
            Swing = 0;
            Suppressed = false;
            _next.Clear();
        }

        internal uint Contact(ushort target, bool duel, double now) {
            const double evasion = .2;
            // Allow for float rounding in Unity's fixed step, never an extra step.
            const double epsilon = .00001;
            if (now + epsilon < _start || _next.TryGetValue(target, out var until) && now + epsilon < until)
                return 0;
            var repeat = duel && _windows > 1;
            var segment = repeat ? (int)((now - _start + epsilon) / evasion) : 0;
            if (segment >= _windows) return 0;
            if (segment != _segment) {
                _segment = segment;
                _id = OwnedContacts.NextActivation();
                if (Swing == 0) Swing = _id;
            }
            _next[target] = repeat ? now + evasion : double.PositiveInfinity;
            return _id;
        }
    }

    private readonly Dictionary<Collider2D, Pulse> _native = new();
    private readonly List<Pulse> _open = new();
    private readonly List<Pulse> _skills = new();
    private readonly List<Collider2D> _overlaps = new(32);

    private static GameObject Beam(HeroController hero) =>
        Modding.ReflectionHelper.GetField<HeroController, GameObject>(hero, "grubberFlyBeam");

    private static bool Attacking(HeroController hero) =>
        hero.cState.attacking || hero.cState.shadowDashing ||
        hero.controlReqlinquished && !hero.cState.focusing && UsingSkill(hero);

    private void Bind(HeroController hero) {
        _native.Clear();
        _open.Clear();
        _skills.Clear();
        _hero = hero;
        _start = OwnedContacts.NextActivation();
        // A contact window straddling the start of a match or enabling FK
        // can't be replayed as a fresh swing. The same applies to pooled shots.
        _waitForRelease = Attacking(hero);
        _oldBeam = Beam(hero);
        void Add(byte kind, string path, int windows = 1) {
            var root = hero.transform.Find(path);
            if (!root) return;
            Pulse pulse = null;
            foreach (var source in root.GetComponentsInChildren<Collider2D>(true)) {
                if (source.gameObject.layer != 17 || !FSMUtility.LocateFSM(source.gameObject, "damages_enemy")) continue;
                if (pulse == null) {
                    pulse = new Pulse(kind, source, windows) { Suppressed = source.isActiveAndEnabled };
                    if (kind is 4 or 7 or 8) _skills.Add(pulse);
                    if (pulse.Suppressed) _open.Add(pulse);
                }
                _native[source] = pulse;
            }
        }

        Add(1, "Attacks/Slash");
        Add(1, "Attacks/AltSlash");
        Add(1, "Attacks/WallSlash");
        Add(2, "Attacks/Great Slash");
        Add(3, "Attacks/Dash Slash");
        // The Nail Arts FSM caps extended spin at 1.2 s. Shorter casts stop
        // on native collider shutdown. Basic/upgraded scream allow 3/4 hits.
        Add(4, "Attacks/Cyclone Slash/Hits", 6);
        Add(5, "Attacks/UpSlash");
        Add(5, "Attacks/DownSlash");
        Add(7, "Spells/Scr Heads", 3);
        Add(7, "Spells/Scr Heads 2", 4);
        Add(8, "Spells/Q Fall Damage");
        Add(8, "Spells/Q Slam");
        Add(8, "Spells/Q Slam 2");
        Add(8, "Spells/Q Mega");
        Add(9, "Attacks/Sharp Shadow");
    }

    private Pulse Flight(Collider2D source) {
        foreach (var pulse in _open)
            if (pulse.Source == source) return pulse;

        // T10/T11 already distinguish a local projectile from a presentation
        // copy. A remote Grubberfly beam is layer 22 with its damager removed.
        var obj = source.gameObject;
        // Fireball Control has a 0.45/0.475 s flight. A second or third hit
        // still requires the real projectile to overlap this same victim.
        var local = OwnedSpellEmissions.NativeContact(obj);
        if (local != null && local.Activation > _start && local.Variant <= OwnedContact.ShamanShade)
            return new Pulse(6, source, 3);
        if (OwnedSpellEmissions.Body(obj)?.Activation > _start) return new Pulse(6, source);
        var parent = source.transform.parent;
        if (parent && OwnedSpellEmissions.Pellet(parent.gameObject)?.Activation > _start)
            return new Pulse(10, source);
        if (obj.layer == 17 && obj != _oldBeam && obj.name.StartsWith("Grubberfly Beam", StringComparison.Ordinal) &&
            obj == Beam(_hero)) return new Pulse(9, source);
        return null;
    }

    internal void Tick(IEnumerable<ClientPlayerData> targets, bool duel) {
        for (var i = _open.Count - 1; i >= 0; i--) {
            var current = _open[i];
            if (current.Source && current.Source.isActiveAndEnabled) continue;
            current.End();
            _open.RemoveAt(i);
        }
        var hero = HeroController.UnsafeInstance;
        if (!hero) return;
        if (_hero != hero) Bind(hero);
        if (_waitForRelease) {
            if (Attacking(hero)) return;
            _waitForRelease = false;
            _start = OwnedContacts.NextActivation();
            _oldBeam = Beam(hero);
        }
        if (_oldBeam && !_oldBeam.activeInHierarchy) _oldBeam = null;
        if (!Eligible(duel)) return;
        var now = Time.fixedTimeAsDouble;
        // The first render sample can precede Set Damage / nailart_damage
        // and even the native scale flip. Arm before looking at targets,
        // then require the next physics step, not a delay per victim.
        foreach (var skill in _skills) {
            if (skill.Open || skill.Suppressed || !skill.Source || !skill.Source.isActiveAndEnabled) continue;
            skill.Begin(now + Time.fixedDeltaTime);
            _open.Add(skill);
        }
        var filter = new ContactFilter2D {
            useTriggers = true, useLayerMask = true, layerMask = duel ? (1 << 17) | (1 << 15) : 1 << 17
        };
        foreach (var player in targets) {
            var body = player.LiveBody;
            if (!body) continue;
            body.Overlap(filter, _overlaps);
            foreach (var source in _overlaps) {
                if (!_native.TryGetValue(source, out var pulse) && duel) pulse = Flight(source);
                if (pulse == null || pulse.Suppressed || !duel && pulse.Kind > 4) continue;
                if (!pulse.Open) {
                    pulse.Begin(now);
                    _open.Add(pulse);
                }
                var id = pulse.Contact(player.Id, duel, now);
                if (id != 0) LandHit(source, pulse, body, player.Id, id, duel);
            }
            _overlaps.Clear();
        }
    }

    private void LandHit(Collider2D source, Pulse pulse, Collider2D target, ushort owner, uint id, bool duel) {
        var fsm = FSMUtility.LocateFSM(source.gameObject, "damages_enemy");
        int damage;
        if (fsm && fsm.isActiveAndEnabled) {
            // HealthManager.TakeDamage rounds the product. magnitudeMult
            // controls enemy recoil, not damage or friendly movement.
            var amount = fsm.FsmVariables.FindFsmInt("damageDealt")?.Value ?? 0;
            var multiplier = fsm.FsmVariables.FindFsmFloat("Multiplier")?.Value ?? 1f;
            damage = Mathf.RoundToInt(amount * multiplier);
        } else if (pulse.Kind == 10 && source.GetComponentInParent<SpellFluke>() is { } fluke) {
            damage = Modding.ReflectionHelper.GetField<SpellFluke, int>(fluke, "damage");
        } else return;
        if (damage <= 0) return;
        var direction = _hero.transform.position.x < target.bounds.center.x ? 1 : -1;
        if (pulse.Kind <= 4 && fsm.FsmVariables.FindFsmFloat("direction") is { } angle)
            direction = Mathf.Cos(angle.Value * Mathf.Deg2Rad) < 0 ? -1 : 1;
        else if (pulse.Kind is 6 or 10 && source.attachedRigidbody && source.attachedRigidbody.linearVelocity.x != 0)
            direction = source.attachedRigidbody.linearVelocity.x < 0 ? -1 : 1;
        // An overlap is only an offer. No particles, sound or pose until
        // the victim accepts damage or actually starts a grounded push.
        if (duel) Effects.Contact(owner, id, source, target);
        _hit(owner, id, pulse.Kind, damage, direction, pulse.Kind == 4 ? pulse.Swing : id);
    }
}

// Run after native movement, including Focus. No HitTaker, input, recoil,
// gravity, dash state or Transform writes. Disabled outside a short impulse.
[DefaultExecutionOrder(1000)]
internal sealed class KnightImpulse : MonoBehaviour {
    private HeroController _hero;
    private Rigidbody2D _body;
    private bool _duel;
    private float _speed, _duration, _remaining, _written;

    internal void StartPush(HeroController hero, int direction, byte kind, bool duel) {
        _hero = hero;
        _body = hero.GetComponent<Rigidbody2D>();
        _duel = duel;
        (_speed, _remaining) = kind switch {
            2 or 3 => (13f, .12f),
            4 => (7f, .08f),
            _ => (10f, .09f)
        };
        _duration = _remaining;
        _speed *= direction;
        _written = 0;
        enabled = true;
    }

    private void FixedUpdate() {
        if (_remaining <= 0 || !_body || !_body.simulated || !KnightContacts.CanMove(_hero, _duel)) {
            Stop();
            return;
        }
        var step = Time.fixedDeltaTime;
        // Integrate a linear falloff from 1.6 to 0.4 of the old mean speed.
        // A sharper start and a softer release, with the same total travel
        // even when the last physics step covers only part of the impulse.
        var dt = Mathf.Min(step, _remaining);
        var mean = .4f + 1.2f * (_remaining - dt * .5f) / _duration;
        _written = _speed * mean * (dt / step);
        _body.linearVelocity = new Vector2(_written, _body.linearVelocity.y);
        if (_remaining == _duration && KnightFlinch.Show(_hero.gameObject)) OwnedContacts.SendFlinch();
        _remaining -= step;
    }

    internal void Stop() {
        // Native locomotion normally replaces horizontal velocity every step.
        // Focus may leave it untouched, so retire only our own residual motion.
        if (_body && _written != 0 && _body.linearVelocity.x == _written)
            _body.linearVelocity = new Vector2(0, _body.linearVelocity.y);
        _written = 0;
        enabled = false;
    }
}
