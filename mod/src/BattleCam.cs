// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.11.0 "Auto-Director (Battle Cam)": hands-off live cinematic camera for squad fights, combining:
//   - Meitou's public ModContext.AddCombatHitFeed (zero Harmony patches) to score active duels by recency, damage, and player involvement;
//   - SIGGRAPH 2015 Toric Space (ToricFraming) + ShotCore.Choose for clean rule-of-thirds two-shots that dodge walls and rocks;
//   - SIGGRAPH 1996 Virtual Cinematographer film grammar: 180-degree line-of-action consistency (never flipping attacker/defender sides
//     mid-duel), establishing -> two-shot -> over-shoulder/side-low -> heavy-hit reaction close-up cadence, and anti-whiplash hold timers.
using System.Numerics;
using Meitou.Game.Rendering.Frame;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace PZA.Camera.Meitou;

/// <summary>One recorded combat exchange scored for the Auto-Director.</summary>
public readonly record struct DuelHeat(CharacterId Attacker, CharacterId Victim, float Score, double LastHitAt, bool HeavyHit);

/// <summary>Pure Auto-Director brain: duel scoring, 180-degree axis memory, and shot-cadence state machine.</summary>
public sealed class BattleDirectorCore
{
    public const double DecaySeconds = 6.0;
    public const double MinHoldSeconds = 1.6;
    public const double HeavyReactionSeconds = 1.4;
    public const float HeavyDamageThreshold = 28f;

    readonly Dictionary<(CharacterId, CharacterId), DuelHeat> _duels = new();
    readonly Dictionary<(CharacterId, CharacterId), int> _axisSide = new();

    public CharacterId CurrentAttacker { get; private set; } = CharacterId.None;
    public CharacterId CurrentVictim { get; private set; } = CharacterId.None;
    public ShotKind CurrentKind { get; private set; } = ShotKind.None;
    public int CurrentSide { get; private set; } = 1;
    public double ShotAge { get; private set; }
    public double ShotDuration { get; private set; } = 3.5;
    public bool ReactionPending { get; private set; }

    public void Reset()
    {
        _duels.Clear();
        _axisSide.Clear();
        CurrentAttacker = CharacterId.None;
        CurrentVictim = CharacterId.None;
        CurrentKind = ShotKind.None;
        CurrentSide = 1;
        ShotAge = 0;
        ReactionPending = false;
    }

    static (CharacterId, CharacterId) PairKey(CharacterId a, CharacterId b) =>
        (a.Slot < b.Slot || (a.Slot == b.Slot && a.Generation <= b.Generation)) ? (a, b) : (b, a);

    /// <summary>Records a combat hit into the duel heat map (pure, deterministic).</summary>
    public void RecordHit(CharacterId attacker, CharacterId victim, float damage, bool involvesPlayer, double now)
    {
        if (attacker.IsNone || victim.IsNone || attacker == victim || !float.IsFinite(damage)) return;
        damage = Math.Max(0f, damage);
        bool heavy = damage >= HeavyDamageThreshold;
        float add = (10f + damage) * (involvesPlayer ? 2.0f : 1.0f) * (heavy ? 1.8f : 1.0f);
        var key = PairKey(attacker, victim);
        float prev = 0f;
        if (_duels.TryGetValue(key, out var old))
        {
            double age = Math.Max(0, now - old.LastHitAt);
            prev = old.Score * (float)Math.Exp(-age / DecaySeconds);
        }
        _duels[key] = new DuelHeat(attacker, victim, prev + add, now, heavy);

        // If a heavy hit lands on the duel we are already watching, flag a reaction close-up
        if (heavy && CurrentKind != ShotKind.ImpactClose && PairKey(CurrentAttacker, CurrentVictim) == key)
            ReactionPending = true;
    }

    /// <summary>Returns the hottest active duel whose fighters are both alive/present, or null if none.</summary>
    public DuelHeat? PickHottest(double now, Func<CharacterId, bool> alive)
    {
        DuelHeat? best = null;
        float bestScore = 0.5f;
        List<(CharacterId, CharacterId)>? stale = null;
        foreach (var (k, d) in _duels)
        {
            double age = Math.Max(0, now - d.LastHitAt);
            if (age > DecaySeconds * 3) { (stale ??= []).Add(k); continue; }
            if (!alive(d.Attacker) || !alive(d.Victim)) continue;
            float s = d.Score * (float)Math.Exp(-age / DecaySeconds);
            if (s > bestScore) { bestScore = s; best = d with { Score = s }; }
        }
        if (stale is not null) foreach (var k in stale) _duels.Remove(k);
        return best;
    }

    /// <summary>180-degree line-of-action memory: keeps the same camera side (+1 or -1) for a duel pair so cuts never flip left/right.</summary>
    public int LineOfActionSide(CharacterId a, CharacterId b, Random rng)
    {
        var key = PairKey(a, b);
        if (_axisSide.TryGetValue(key, out int s)) return s;
        s = rng.Next(2) == 0 ? 1 : -1;
        if (_axisSide.Count >= 64) _axisSide.Clear();
        _axisSide[key] = s;
        return s;
    }

    /// <summary>Advances the director state machine by <paramref name="dt"/> seconds. Returns true when a new cut/angle should be picked.</summary>
    public bool Step(double dt, double now, double holdSeconds, Func<CharacterId, bool> alive, Random rng)
    {
        if (!double.IsFinite(dt) || dt < 0) dt = 0;
        ShotAge += dt;
        double hold = Math.Clamp(double.IsFinite(holdSeconds) ? holdSeconds : 3.5, 2.0, 10.0);

        // 1. Heavy-hit reaction close-up on the active duel
        if (ReactionPending && ShotAge >= 0.4 && alive(CurrentAttacker) && alive(CurrentVictim))
        {
            ReactionPending = false;
            CurrentKind = ShotKind.ImpactClose;
            CurrentSide = LineOfActionSide(CurrentAttacker, CurrentVictim, rng);
            ShotAge = 0;
            ShotDuration = HeavyReactionSeconds;
            return true;
        }

        // 2. Keep current shot until its hold finishes (unless a fighter disappeared)
        bool activeAlive = !CurrentAttacker.IsNone && !CurrentVictim.IsNone && alive(CurrentAttacker) && alive(CurrentVictim);
        if (activeAlive && ShotAge < ShotDuration) return false;

        // 3. Pick the hottest active duel
        var hot = PickHottest(now, alive);
        if (hot is not { } d)
        {
            CurrentKind = ShotKind.None;
            CurrentAttacker = CharacterId.None;
            CurrentVictim = CharacterId.None;
            return false;
        }

        bool sameDuel = PairKey(CurrentAttacker, CurrentVictim) == PairKey(d.Attacker, d.Victim);
        CurrentAttacker = d.Attacker;
        CurrentVictim = d.Victim;
        CurrentSide = LineOfActionSide(d.Attacker, d.Victim, rng);

        // Film-grammar cadence: new duel opens with a Toric Two-Shot (Frame); continuing duel alternates Frame -> OverShoulder -> SideLow
        CurrentKind = !sameDuel || CurrentKind is ShotKind.None or ShotKind.ImpactClose
            ? ShotKind.Frame
            : CurrentKind switch
            {
                ShotKind.Frame => ShotKind.OverShoulder,
                ShotKind.OverShoulder => ShotKind.SideLow,
                _ => ShotKind.Frame,
            };
        ShotAge = 0;
        ShotDuration = hold;
        return true;
    }
}

/// <summary>Host-side Auto-Director (Battle Cam) driver wired to ModContext.AddCombatHitFeed and KitCameraModifier.</summary>
public static class BattleCam
{
    static readonly BattleDirectorCore s_core = new();
    static readonly Random s_rng = new();
    static Pose s_drawn;
    static bool s_havePose, s_active;
    static double s_clock;

    public static bool Active => s_active && Driver.Settings.BattleCam;
    public static BattleDirectorCore Core => s_core;

    public static void Toggle(string from)
    {
        bool next = !Driver.Settings.BattleCam;
        Driver.SetSetting(nameof(CamSettings.BattleCam), next);
        if (!next) Stop("toggled off (" + from + ")");
        else
        {
            s_core.Reset();
            s_havePose = false;
            Counters.Add("battlecam.on");
            Log.Line($"Auto-Director (Battle Cam): ON ({from})");
            Driver.NoticePublic(Strings.T("msg.battle.on"));
        }
    }

    public static void Stop(string why)
    {
        if (!s_active && !s_havePose) return;
        s_active = false;
        s_havePose = false;
        s_core.Reset();
        Counters.Add("battlecam.off");
        Log.Line($"Auto-Director (Battle Cam): off ({why})");
        if (why.StartsWith("toggled", StringComparison.Ordinal)) Driver.NoticePublic(Strings.T("msg.battle.off"));
    }

    /// <summary>Registered with ModContext.AddCombatHitFeed (host thread, zero Harmony patches).</summary>
    public static void OnCombatHits(IReadOnlyList<CombatHit> hits)
    {
        if (!Driver.Settings.BattleCam) return;
        foreach (var h in hits)
        {
            float dmg = MathF.Max(0f, h.Damage.Cut) + MathF.Max(0f, h.Damage.Blunt) + MathF.Max(0f, h.Damage.Pierce);
            s_core.RecordHit(h.Attacker, h.Victim, dmg, involvesPlayer: true, s_clock);
        }
    }

    /// <summary>Called once a frame from Driver.OnFrame when BattleCam is enabled and no higher-priority shot holds the camera.</summary>
    public static bool Apply(WorldCamera cam, float dt, bool applied, IReadOnlyList<CharacterSnapshot> chars,
        Func<float, float, float>? ground, Func<Vector3, Vector3, bool>? clear, bool paused)
    {
        if (!Driver.Settings.BattleCam) { s_active = false; return false; }
        float tdt = paused ? 0f : dt;
        s_clock += tdt;

        // Build a fast lookup of characters within range of the camera/player
        float maxRange = (float)Math.Clamp(Driver.Settings.BattleCamRange, 100, 600);
        var anchor = cam.Target;
        var byId = new Dictionary<CharacterId, CharacterSnapshot>();
        foreach (var c in chars)
            if (Vector3.DistanceSquared(c.Position, anchor) <= maxRange * maxRange)
                byId[c.Id] = c;

        bool Alive(CharacterId id) => byId.TryGetValue(id, out var c) && c.Body is not { Dead: true };

        bool cut = s_core.Step(tdt, s_clock, Driver.Settings.BattleCamHold, Alive, s_rng);
        if (s_core.CurrentKind == ShotKind.None || !byId.TryGetValue(s_core.CurrentAttacker, out var att) || !byId.TryGetValue(s_core.CurrentVictim, out var vic))
        {
            s_active = false;
            return false;
        }

        var scene = new ShotScene(att.Position, vic.Position, VictimDown: vic.Body is { } vb && (vb.Dead || vb.Unconscious || vb.PlayingDead));
        var others = new List<Vector3>(32);
        foreach (var c in byId.Values) { others.Add(c.Position); if (others.Count >= 48) break; }

        var pick = ShotCore.Choose(s_core.CurrentKind, scene, cam.FieldOfView, ground, others, clear, s_rng, keepSide: s_core.CurrentSide);
        if (pick.Kind == ShotKind.None || !pick.Pose.Finite) { s_active = false; return false; }

        s_drawn = (cut || !s_havePose) ? pick.Pose : ShotCore.Lerp(s_drawn, pick.Pose, Math.Clamp(dt * 4.5f, 0f, 1f));
        s_havePose = true;
        s_active = true;
        if (!applied) return true;

        cam.Target = s_drawn.Target;
        cam.Yaw = s_drawn.Yaw;
        cam.Pitch = s_drawn.Pitch;
        cam.Distance = s_drawn.Distance;
        cam.FieldOfView = s_drawn.Fov;
        cam.Roll = s_drawn.Roll;

        // Subtle cinematic DoF for Battle Cam (f/4 on two-shots, f/2 on heavy-hit close-ups)
        if (Driver.Settings.ShotFocus)
        {
            cam.FocusDistance = Vector3.Distance(cam.Eye, s_drawn.Target);
            cam.Aperture = s_core.CurrentKind == ShotKind.ImpactClose ? 2.0f : 4.0f;
        }

        CameraFocus.Point = s_drawn.Target;
        CameraFocus.Eye = cam.Eye;
        CameraFocus.Distance = Vector3.Distance(s_drawn.Target, CameraFocus.Eye);
        CameraFocus.FieldOfView = s_drawn.Fov;
        CameraFocus.Camera = "BattleCam " + pick.Kind;
        Counters.Add("battlecam.drawn");
        return true;
    }
}
