// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.10.0 "Cinema Grade": during Kill Cam, Bolt Cam and called shots, smoothly eases in widescreen letterbox bars and a soft vignette
// through Meitou's scoped ModContext.Graphics overrides (never mutating the player's saved settings), gently modulates world audio via
// ModContext.SetAudioModulation, and draws a subtle air-wake ribbon behind the Bolt Cam projectile via ModContext.KeepTrail.
// Pure math in CinemaGradeCore (tested offline); host-side driver in CinemaGrade.
using System.Numerics;
using Meitou.Modding;
using Meitou.Simulation;

namespace PZA.Camera.Meitou;

/// <summary>Pure math for Cinema Grade: easing, letterbox aspect, vignette strength and audio modulation.</summary>
public static class CinemaGradeCore
{
    public const float OpenAspect = 1.78f;
    public const float MinAspect = 1.85f, MaxAspect = 2.76f;
    public const float MaxVignette = 0.80f;
    public const float EaseInSpeed = 5.0f, EaseOutSpeed = 4.0f;

    /// <summary>Advances the smoothed grade intensity in [0, 1] towards <paramref name="want"/>.</summary>
    public static float Step(float current, float want, float dt)
    {
        if (!float.IsFinite(current)) current = 0f;
        if (!float.IsFinite(want)) want = 0f;
        want = Math.Clamp(want, 0f, 1f);
        if (!float.IsFinite(dt) || dt <= 0f) return Math.Clamp(current, 0f, 1f);
        float rate = want > current ? EaseInSpeed : EaseOutSpeed;
        float k = 1f - MathF.Exp(-rate * dt);
        float next = current + (want - current) * k;
        if (MathF.Abs(next - want) < 0.002f) next = want;
        return Math.Clamp(next, 0f, 1f);
    }

    /// <summary>Target grade intensity for a shot mode (0 = none, 1 = full).</summary>
    public static float TargetFor(Shots.Mode mode, bool manualBars) =>
        manualBars ? 1f : mode switch
        {
            Shots.Mode.Frame or Shots.Mode.Between => 0.75f,
            Shots.Mode.Shot or Shots.Mode.Impact or Shots.Mode.Follow => 1f,
            _ => 0f,
        };

    /// <summary>Target letterbox aspect at grade <paramref name="t"/> in [0, 1], respecting a player's own wider letterbox.</summary>
    public static (bool Active, float Aspect) Letterbox(float t, double wantAspect, bool playerOn, float playerAspect)
    {
        if (!float.IsFinite(t) || t <= 0.001f) return (false, OpenAspect);
        float goal = Math.Clamp(double.IsFinite(wantAspect) ? (float)wantAspect : 2.39f, MinAspect, MaxAspect);
        float start = playerOn && float.IsFinite(playerAspect) ? Math.Clamp(playerAspect, OpenAspect, MaxAspect) : OpenAspect;
        float target = MathF.Max(start, goal);
        float eased = start + (target - start) * Smooth(t);
        return (true, eased);
    }

    /// <summary>Target vignette strength at grade <paramref name="t"/> in [0, 1], never lowering the player's own vignette.</summary>
    public static (bool Active, float Strength) Vignette(float t, double wantStrength, bool playerOn, float playerStrength)
    {
        if (!float.IsFinite(t) || t <= 0.001f) return (false, 0f);
        float goal = Math.Clamp(double.IsFinite(wantStrength) ? (float)wantStrength : 0.38f, 0f, MaxVignette);
        if (goal <= 0.001f) return (false, 0f);
        float baseVal = playerOn && float.IsFinite(playerStrength) ? Math.Clamp(playerStrength, 0f, 1f) : 0f;
        float target = MathF.Max(baseVal, goal);
        float eased = baseVal + (target - baseVal) * Smooth(t);
        return (true, eased);
    }

    /// <summary>Audio modulation for the current shot mode and grade <paramref name="t"/> (Identity when inactive or paused).</summary>
    public static AudioModulation Audio(Shots.Mode mode, float t, bool enabled, bool paused)
    {
        if (!enabled || paused || !float.IsFinite(t) || t <= 0.001f) return AudioModulation.Identity;
        var (goalRate, goalLowPass) = mode switch
        {
            Shots.Mode.Impact => (0.78f, 0.38f),
            Shots.Mode.Shot or Shots.Mode.Follow => (0.88f, 0.55f),
            Shots.Mode.Frame or Shots.Mode.Between => (0.94f, 0.72f),
            _ => (1f, 1f),
        };
        float s = Smooth(t);
        float rate = 1f + (goalRate - 1f) * s;
        float lp = 1f + (goalLowPass - 1f) * s;
        return new AudioModulation(rate, lp, 1f, AffectMusic: false, AffectUi: false).Clamped();
    }

    public static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>Subtle warm-white air-wake ribbon for Bolt Cam.</summary>
    public static readonly TrailStyle BoltTrailStyle = new()
    {
        Span = 0f,
        Width = 0.65f,
        EndWidth = 0.05f,
        Seconds = 0.25f,
        Colour = new Vector4(1.0f, 0.94f, 0.82f, 0.55f),
        EndColour = new Vector4(1.0f, 0.94f, 0.82f, 0f),
    };
}

/// <summary>Host-side Cinema Grade controller wired to Meitou 0.49+'s ModContext.</summary>
public static class CinemaGrade
{
    public const string LetterboxSwitch = "Meitou: Letterbox";
    public const string LetterboxAspect = "Letterbox aspect";
    public const string VignetteSwitch = "Meitou: Vignette";
    public const string VignetteStrength = "Vignette strength";

    static ModContext? s_ctx;
    static float s_grade, s_audioT;
    static bool s_manualBars, s_holdingGraphics, s_holdingAudio;
    static int? s_trailBoltId;

    public static bool ManualBars => s_manualBars;
    public static float Grade => s_grade;

    public static void Init(ModContext context)
    {
        s_ctx = context;
        Clear("init");
    }

    /// <summary>Toggles manual widescreen Cinema Bars (rebindable key action).</summary>
    public static void ToggleManualBars(string from)
    {
        s_manualBars = !s_manualBars;
        Counters.Add(s_manualBars ? "cinema.bars.on" : "cinema.bars.off");
        Log.Line($"cinema bars: {(s_manualBars ? "on" : "off")} ({from})");
        Driver.NoticePublic(Strings.T(s_manualBars ? "msg.bars.on" : "msg.bars.off"));
    }

    /// <summary>Updates scoped letterbox, vignette, audio modulation and Bolt Cam trail for this frame.</summary>
    public static void Update(float dt, bool inGame, bool paused, IReadOnlyList<ProjectileSnapshot>? projectiles)
    {
        if (s_ctx is not { } ctx) return;
        if (!inGame) { Clear("not in game"); return; }

        var mode = Shots.Now;
        bool wantVisual = s_manualBars || (Driver.Settings.CinemaGrade && mode != Shots.Mode.None);
        float targetVisual = wantVisual ? CinemaGradeCore.TargetFor(mode, s_manualBars) : 0f;
        s_grade = CinemaGradeCore.Step(s_grade, targetVisual, dt);

        UpdateGraphics(ctx, s_grade);

        // Yield audio modulation while PZA's SlowMo is already slowing time (kill cam, finisher, or player slow-mo) so both mods don't muffle sound at once.
        bool wantAudio = Driver.Settings.CinemaAudio && mode != Shots.Mode.None && !paused && !SlowLink.Slowing;
        float targetAudio = wantAudio ? CinemaGradeCore.TargetFor(mode, manualBars: false) : 0f;
        s_audioT = CinemaGradeCore.Step(s_audioT, targetAudio, dt);
        UpdateAudio(ctx, mode, s_audioT, wantAudio, paused);

        UpdateBoltTrail(ctx, projectiles);
    }

    static void UpdateGraphics(ModContext ctx, float t)
    {
        try
        {
            var g = ctx.Graphics;
            if (t <= 0.001f)
            {
                if (s_holdingGraphics)
                {
                    g.ReleaseAll();
                    s_holdingGraphics = false;
                    Counters.Add("cinema.gfx.release");
                }
                return;
            }

            bool pLbOn = (g.Get(LetterboxSwitch) ?? 0f) >= 0.5f;
            float pLbAspect = g.Get(LetterboxAspect) ?? CinemaGradeCore.OpenAspect;
            var (lbOn, lbAspect) = CinemaGradeCore.Letterbox(t, Driver.Settings.CinemaAspect, pLbOn, pLbAspect);
            if (lbOn)
            {
                g.Override(LetterboxSwitch, 1f);
                g.Override(LetterboxAspect, lbAspect);
            }
            else
            {
                g.Release(LetterboxSwitch);
                g.Release(LetterboxAspect);
            }

            // Vignette applies on shots only (manual bars toggle keeps the picture clean unless a shot runs)
            bool shotRunning = Shots.Now != Shots.Mode.None && Driver.Settings.CinemaGrade;
            if (shotRunning)
            {
                bool pVigOn = (g.Get(VignetteSwitch) ?? 0f) >= 0.5f;
                float pVigVal = g.Get(VignetteStrength) ?? 0f;
                var (vigOn, vigVal) = CinemaGradeCore.Vignette(t, Driver.Settings.CinemaVignette, pVigOn, pVigVal);
                if (vigOn)
                {
                    g.Override(VignetteSwitch, 1f);
                    g.Override(VignetteStrength, vigVal);
                }
                else
                {
                    g.Release(VignetteSwitch);
                    g.Release(VignetteStrength);
                }
            }
            else
            {
                g.Release(VignetteSwitch);
                g.Release(VignetteStrength);
            }

            if (!s_holdingGraphics)
            {
                s_holdingGraphics = true;
                Counters.Add("cinema.gfx.on");
            }
        }
        catch (Exception e) { Log.Exception("CinemaGrade.UpdateGraphics", e); }
    }

    static void UpdateAudio(ModContext ctx, Shots.Mode mode, float t, bool enabled, bool paused)
    {
        try
        {
            var mod = CinemaGradeCore.Audio(mode, t, enabled, paused);
            if (mod.IsIdentity)
            {
                if (s_holdingAudio)
                {
                    ctx.ClearAudioModulation();
                    s_holdingAudio = false;
                    Counters.Add("cinema.audio.release");
                }
                return;
            }
            ctx.SetAudioModulation(mod);
            if (!s_holdingAudio)
            {
                s_holdingAudio = true;
                Counters.Add("cinema.audio.on");
            }
        }
        catch (Exception e) { Log.Exception("CinemaGrade.UpdateAudio", e); }
    }

    static void UpdateBoltTrail(ModContext ctx, IReadOnlyList<ProjectileSnapshot>? projectiles)
    {
        try
        {
            int? activeBolt = null;
            if (Driver.Settings.BoltTrail && Shots.Active && Shots.Caller == Shots.BoltCaller && projectiles is not null)
            {
                var shooter = Shots.Attacker;
                foreach (var b in projectiles)
                    if (b.Shooter == shooter && !b.Stuck) { activeBolt = b.Id; }
            }

            if (s_trailBoltId is { } prev && prev != activeBolt)
            {
                ctx.StopTrail(EffectAnchor.Projectile(prev));
                s_trailBoltId = null;
            }

            if (activeBolt is { } id)
            {
                ctx.KeepTrail(EffectAnchor.Projectile(id), CinemaGradeCore.BoltTrailStyle, 0.35f);
                if (s_trailBoltId != id)
                {
                    s_trailBoltId = id;
                    Counters.Add("cinema.bolt_trail.on");
                }
            }
        }
        catch (Exception e) { Log.Exception("CinemaGrade.UpdateBoltTrail", e); }
    }

    /// <summary>Immediately releases every Cinema Grade override (Photo Mode, title screen, world switch).</summary>
    public static void Clear(string why)
    {
        s_grade = 0f;
        s_audioT = 0f;
        if (s_ctx is not { } ctx) return;
        try
        {
            if (s_holdingGraphics) { ctx.Graphics.ReleaseAll(); s_holdingGraphics = false; }
            if (s_holdingAudio) { ctx.ClearAudioModulation(); s_holdingAudio = false; }
            if (s_trailBoltId is { } id) { ctx.StopTrail(EffectAnchor.Projectile(id)); s_trailBoltId = null; }
        }
        catch (Exception e) { Log.Exception("CinemaGrade.Clear(" + why + ")", e); }
    }
}
