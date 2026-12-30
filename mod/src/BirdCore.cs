// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.7.0 Bird's Eye: an invisible camera bird flying the original game's bird steering law (MeitouClient docs/game/birds.md, Verified:
// circle an attractor, wander along the terrain's contour, return when outside its range, follow a mate beside it, turn about a radian a
// second at most), scaled down to the scene. The attractor is the subject (the character the camera follows); the leash and the ceiling
// keep it near: 80 to 300 units round the subject (about 8 to 30 m) and 30 to 120 units over the terrain under it (about 3 to 12 m).
// The bird sets only where the eye is; the look stays on the subject, eased and with its turning speed capped.
// Pure (no game types): the offline check and the fuzz harness drive it with hand-worked numbers.
using System.Numerics;

namespace PZA.Camera.Meitou;

/// <summary>What the camera bird is doing (the original's states 5 circle an attractor, 2 wander, 1 return, 3 follow a mate; 0.7.1 Hold, our own:
/// while the subject walks the bird keeps its place beside it, so the view's direction stays put and walking keys keep their meaning).</summary>
public enum BirdMode { Circle, Wander, Return, Mate, Hold }

/// <summary>Bird's Eye's one ready-made preset (units: Kenshi's, about 10 a metre; seconds; radians).</summary>
public sealed record BirdPreset
{
    /// <summary>
    /// The closest and farthest the bird flies from the subject, across the ground.
    /// </summary>
    public double LeashMin { get; init; } = 80;

    public double LeashMax { get; init; } = 300;

    /// <summary>
    /// The lowest and highest the bird flies over the terrain under it.
    /// </summary>
    public double CeilMin { get; init; } = 30;

    public double CeilMax { get; init; } = 120;

    /// <summary>
    /// Cruising and top speed (units per second): it speeds up only to catch a subject that ran out of range.
    /// </summary>
    public double Cruise { get; init; } = 40;

    public double MaxSpeed { get; init; } = 160;

    /// <summary>
    /// The heading's top turning speed (radians per second; the original turns about one radian a second, this calmer).
    /// </summary>
    public double TurnRate { get; init; } = 0.7;

    /// <summary>
    /// The look's top turning speed (radians per second) and how fast it eases onto the subject (per second).
    /// </summary>
    public double LookRate { get; init; } = 0.6;

    public double LookEase { get; init; } = 2.5;

    /// <summary>
    /// The top climb or sink speed (units per second).
    /// </summary>
    public double ClimbRate { get; init; } = 25;

    /// <summary>
    /// How high above the subject's feet the look sits (about chest height).
    /// </summary>
    public double LookHeight { get; init; } = 12;

    /// <summary>
    /// 0.7.1 walk mode: above this speed across the ground (units per second) the subject counts as walking and the bird holds its place
    /// beside it; after this many seconds below it the bird circles again; how fast the held bird keeps up (per second).
    /// </summary>
    public double WalkSpeed { get; init; } = 12;

    public double StillFor { get; init; } = 1.5;

    public double HoldEase { get; init; } = 6;

    /// <summary>
    /// 0.7.3: whether walk mode is on (the setting "Bird's Eye: hold while walking"). Off by default: the user liked the bird circling on
    /// while they move (they walk with the right click, which does not care which way the camera faces).
    /// </summary>
    public bool WalkHold { get; init; }

    /// <summary>
    /// 0.7.1 zoom: the game's zoom (the strategy rig's boom) that flies the preset as written, and the least and most it scales by.
    /// 0.7.2: the nearest and farthest boom Meitou allows (KenshiCamera.MinDistance / MaxDistance), the ends of the wheel's range: the
    /// share runs from ZoomMinShare there to ZoomMaxShare here, so every notch of the whole range moves the bird.
    /// </summary>
    public const double ZoomRef = 200, ZoomMinShare = 0.3, ZoomMaxShare = 3, ZoomNear = 10, ZoomFar = 2000;

    /// <summary>
    /// The calm default.
    /// </summary>
    public static BirdPreset Default { get; } = new();
}

/// <summary>The camera bird: where it is, where it heads (across the ground) and what it is doing.</summary>
public struct BirdState
{
    /// <summary>
    /// The eye.
    /// </summary>
    public Vector3 Pos;

    /// <summary>
    /// The heading across the ground (unit, Y = 0).
    /// </summary>
    public Vector3 Dir;

    /// <summary>
    /// Where the look sits (eased onto the subject).
    /// </summary>
    public Vector3 Look;

    public float Speed;
    public BirdMode Mode;

    /// <summary>
    /// Seconds left in this mode.
    /// </summary>
    public double Timer;

    /// <summary>
    /// The way it circles: +1 or -1.
    /// </summary>
    public int Spin;

    /// <summary>
    /// The circle's radius and the height it keeps, as a share of the ceiling band (0 = the floor, 1 = the top).
    /// </summary>
    public double Radius, HeightShare;

    /// <summary>
    /// 0.7.1 walk mode: where the subject was last step and the bird's place beside it (across the ground) while it holds; whether the
    /// last place is known; how long the subject has stood still.
    /// </summary>
    public Vector3 LastSubject, Offset;

    public bool HaveLast;
    public double Still;

    public bool Ready;
}

public static class BirdCore
{
    /// <summary>Beyond this many leashes away the subject jumped (a teleport, a squad switch): the bird starts again beside it.</summary>
    public const double JumpLeashes = 3;

    #region Zoom (0.7.1)

    /// <summary>How much the game's zoom scales the bird's leash and ceiling. 0.7.2 (the user, 2026-11-28: "can't seem to zoom out"): 0.7.1's
    /// zoom / ZoomRef reached its 3x cap at a boom of 600, so from 600 to Meitou's 2000 the wheel moved the rig but not the bird, and a
    /// player zoomed out past 600 found it stuck. Now the whole wheel range maps on: ZoomNear -> ZoomMinShare, ZoomRef -> 1, ZoomFar ->
    /// ZoomMaxShare, straight lines on a log-log scale between them (a wheel notch multiplies the boom by 1.2, so each notch is an even
    /// step). 1 for a zoom that is not a number.</summary>
    public static double ZoomShare(double zoom)
    {
        if (!double.IsFinite(zoom) || !(zoom > 0)) return 1;
        double z = Math.Clamp(zoom, BirdPreset.ZoomNear, BirdPreset.ZoomFar);
        double t = z <= BirdPreset.ZoomRef
            ? Math.Log(z / BirdPreset.ZoomNear) / Math.Log(BirdPreset.ZoomRef / BirdPreset.ZoomNear) - 1
            : Math.Log(z / BirdPreset.ZoomRef) / Math.Log(BirdPreset.ZoomFar / BirdPreset.ZoomRef);
        return t <= 0 ? Math.Pow(1 / BirdPreset.ZoomMinShare, t) : Math.Pow(BirdPreset.ZoomMaxShare, t);
    }

    /// <summary>The preset at a zoom share: the leash and the ceiling times the share, the cruise times its square root (a wider circle
    /// flown a little faster takes about as long); the speed cap and the look stay.</summary>
    public static BirdPreset Scaled(BirdPreset p, double share)
    {
        double k = double.IsFinite(share) ? Math.Clamp(share, BirdPreset.ZoomMinShare, BirdPreset.ZoomMaxShare) : 1;
        return p with
        {
            LeashMin = p.LeashMin * k,
            LeashMax = p.LeashMax * k,
            CeilMin = p.CeilMin * k,
            CeilMax = p.CeilMax * k,
            Cruise = Math.Min(p.MaxSpeed, p.Cruise * Math.Sqrt(k)),
        };
    }

    /// <summary>The zoom changed by <paramref name="ratio"/>: the circle and the held place grow or shrink with it, and (0.7.3) so does the
    /// eye itself, at once: its distance from the subject across the ground and its height over the terrain under it. 0.7.1 changed only the
    /// circle and let the bird fly out at its cruise, seconds later, so a wheel notch looked like it did nothing (the user, 2026-11-28: "the
    /// wheel does nothing at all"). The share is eased over a quarter second (Driver), so the zoom still glides.</summary>
    public static void Rescale(ref BirdState b, double ratio, Vector3 subject, Func<float, float, float>? ground)
    {
        if (!double.IsFinite(ratio) || !(ratio > 0)) return;
        b.Radius *= ratio;
        b.Offset *= (float)ratio;
        if (!b.Ready || !Finite(b.Pos) || !Finite(subject)) return;
        float over = b.Pos.Y - Floor(b.Pos, subject, ground);
        var across = Flat(b.Pos - subject) * (float)ratio;
        b.Pos = new Vector3(subject.X + across.X, b.Pos.Y, subject.Z + across.Z);
        b.Pos.Y = Floor(b.Pos, subject, ground) + over * (float)ratio;
    }

    #endregion

    #region Start

    /// <summary>A new bird at <paramref name="eye"/> (the camera as it is, so picking Bird's Eye does not cut), brought inside the leash and
    /// the ceiling, heading round the subject.</summary>
    public static BirdState Start(Vector3 eye, Vector3 subject, Func<float, float, float>? ground, BirdPreset p, Random rng)
    {
        var b = new BirdState { Pos = Finite(eye) ? eye : subject, Spin = rng.Next(2) == 0 ? -1 : 1, Speed = (float)p.Cruise };
        NewCircle(ref b, p, rng);
        Clamp(ref b, subject, ground, p);
        var h = Flat(subject - b.Pos);
        b.Dir = h.LengthSquared() > 1e-6f ? Perp(Vector3.Normalize(h)) * b.Spin : Vector3.UnitX;
        b.Look = subject + new Vector3(0, (float)p.LookHeight, 0);
        b.Ready = true;
        return b;
    }

    #endregion

    #region Each frame

    /// <summary>One step of the bird (<paramref name="dt"/> 0 = paused: nothing moves). <paramref name="mate"/>: another of the player's
    /// characters near the subject, for a swing past it now and then; <paramref name="blocked"/>: the ground hides the subject from the eye
    /// (the bird climbs and comes in). Returns a line when the mode changes (for the log), else null.</summary>
    public static string? Step(ref BirdState b, double dt, Vector3 subject, Vector3? mate, Func<float, float, float>? ground, bool blocked,
        BirdPreset p, Random rng)
    {
        if (!Finite(subject)) return null;   // no subject this frame: the bird holds where it is
        if (!b.Ready || !Finite(b.Pos)) { b = Start(b.Pos, subject, ground, p, rng); return "started"; }
        if (Flat(subject - b.Pos).Length() > JumpLeashes * p.LeashMax) { b = Start(subject, subject, ground, p, rng); return "the subject jumped: started beside it"; }
        if (!(dt > 0)) { Clamp(ref b, subject, ground, p); return null; }   // paused: no flight, but the limits hold on every frame
        dt = Math.Min(dt, 0.25);

        double walk = b.HaveLast ? Flat(subject - b.LastSubject).Length() / dt : 0;
        b.LastSubject = subject;
        b.HaveLast = true;
        string? said = Walking(ref b, dt, walk, subject, p, rng) ?? Modes(ref b, dt, subject, mate, blocked, p, rng);
        if (b.Mode == BirdMode.Hold) Hold(ref b, dt, subject, walk, p);
        else
        {
            Steer(ref b, dt, subject, mate, ground, p);
            Fly(ref b, dt);
        }
        Climb(ref b, dt, subject, ground, blocked, p);
        Clamp(ref b, subject, ground, p);
        return said;
    }

    /// <summary>0.11.0 Predictive Drone Lookahead (SIGGRAPH MPC-inspired): samples terrain along the next 2 s of flight
    /// so Bird's Eye anticipates rising hills and ridges and arcs smoothly over them BEFORE they hide the subject.</summary>
    public static (float MaxFloorAhead, bool RidgeAhead) Lookahead(Vector3 pos, Vector3 dir, float speed, Vector3 subject, Func<float, float, float>? ground)
    {
        float floorNow = Floor(pos, subject, ground);
        if (ground is null || !Finite(pos) || !Finite(dir) || !Finite(subject)) return (floorNow, false);
        float maxFloor = floorNow;
        bool ridgeAhead = false;
        float spd = float.IsFinite(speed) ? Math.Clamp(speed, 10f, 160f) : 40f;
        var flatDir = Flat(dir);
        if (flatDir.LengthSquared() < 1e-6f) return (floorNow, false);
        flatDir = Vector3.Normalize(flatDir);
        var chest = subject + new Vector3(0f, 12f, 0f);

        for (int i = 1; i <= 4; i++)
        {
            float t = i * 0.5f;   // 0.5, 1.0, 1.5, 2.0 s horizon
            var ahead = pos + flatDir * (spd * t);
            float g = ground(ahead.X, ahead.Z);
            if (float.IsFinite(g) && g > maxFloor) maxFloor = g;

            // Check midpoint between future eye and subject chest for an upcoming ridge occlusion
            var mid = (ahead + chest) * 0.5f;
            float gm = ground(mid.X, mid.Z);
            float lineY = (MathF.Max(pos.Y, maxFloor + 20f) + chest.Y) * 0.5f;
            if (float.IsFinite(gm) && gm + 4f > lineY) ridgeAhead = true;
        }
        return (maxFloor, ridgeAhead);
    }

    /// <summary>The look eased onto the subject's chest, its turning capped (no whip-pans).</summary>
    public static Vector3 LookStep(Vector3 look, Vector3 eye, Vector3 subject, double dt, BirdPreset p)
    {
        if (!Finite(subject)) return Finite(look) ? look : eye;
        var want = subject + new Vector3(0, (float)p.LookHeight, 0);
        if (!Finite(look)) return want;
        if (!(dt > 0)) return look;
        var eased = Vector3.Lerp(look, want, (float)Math.Min(1, p.LookEase * dt));
        float dist = Math.Max(1f, Vector3.Distance(eye, look));
        float cap = (float)(Math.Tan(Math.Min(1.2, p.LookRate * dt)) * dist);
        var move = eased - look;
        return move.Length() > cap ? look + Vector3.Normalize(move) * cap : eased;
    }

    /// <summary>The drawn camera for an eye and a look point: yaw, pitch (positive looking down) and distance (Meitou's WorldCamera:
    /// eye = target + distance x (cos p sin y, sin p, cos p cos y)). The pitch stays at most <paramref name="maxPitch"/>.</summary>
    public static (float Yaw, float Pitch, float Distance) Pose(Vector3 eye, Vector3 look, float maxPitch)
    {
        var d = eye - look;
        float len = d.Length();
        if (!(len > 1e-3f)) return (0, 0.5f, 1);
        float pitch = MathF.Asin(Math.Clamp(d.Y / len, -1f, 1f));
        return (MathF.Atan2(d.X, d.Z), Math.Min(pitch, maxPitch), len);
    }

    #endregion

    #region Walk mode (0.7.1: the user's first play, walking with Bird's Eye on was very hard)

    /// <summary>The subject walks (faster than WalkSpeed): the bird holds its place beside it (Hold). It has stood still StillFor seconds:
    /// the bird circles again from where it is. Returns a line when the mode changes.</summary>
    static string? Walking(ref BirdState b, double dt, double walk, Vector3 subject, BirdPreset p, Random rng)
    {
        if (!p.WalkHold) return b.Mode == BirdMode.Hold ? Resume(ref b, subject, p, rng, "walk mode switched off: circling again") : null;
        if (walk > p.WalkSpeed)
        {
            b.Still = 0;
            if (b.Mode == BirdMode.Hold) return null;
            b.Offset = Flat(b.Pos - subject);
            return Enter(ref b, BirdMode.Hold, 1e6, p, rng, "the character walks: holding beside them");
        }
        if (b.Mode != BirdMode.Hold) return null;
        b.Still += dt;
        if (b.Still < p.StillFor) return null;
        return Resume(ref b, subject, p, rng, "the character stopped: circling again");
    }

    /// <summary>Back to circling from where the bird is (no swing in or out).</summary>
    static string Resume(ref BirdState b, Vector3 subject, BirdPreset p, Random rng, string why)
    {
        string said = Enter(ref b, BirdMode.Circle, Between(rng, 12, 30), p, rng, why);
        b.Radius = Math.Clamp(Flat(b.Pos - subject).Length(), p.LeashMin, 0.75 * p.LeashMax);
        return said;
    }

    /// <summary>Hold: the eye eased onto its place beside the subject, the heading turned toward the way it moves. It moves with the
    /// subject, so its cap is the subject's own speed plus MaxSpeed to close a gap (MaxSpeed alone could not keep up with a runner); Speed
    /// keeps the flight speed (at most MaxSpeed). The bearing round the subject stays, so the view's direction does too.</summary>
    static void Hold(ref BirdState b, double dt, Vector3 subject, double walk, BirdPreset p)
    {
        var want = new Vector3(subject.X + b.Offset.X, b.Pos.Y, subject.Z + b.Offset.Z);
        var move = Flat(want - b.Pos) * (float)Math.Min(1, p.HoldEase * dt);
        float cap = (float)((p.MaxSpeed + (double.IsFinite(walk) ? walk : 0)) * dt);
        if (move.Length() > cap) move = Vector3.Normalize(move) * cap;
        b.Pos += move;
        b.Speed = (float)Math.Min(p.MaxSpeed, move.Length() / dt);
        if (move.LengthSquared() > 1e-6f) b.Dir = Turn(b.Dir, Vector3.Normalize(move), (float)(p.TurnRate * dt));
    }

    #endregion

    #region Modes (the original's timers: circle, wander, a swing past a mate)

    static string? Modes(ref BirdState b, double dt, Vector3 subject, Vector3? mate, bool blocked, BirdPreset p, Random rng)
    {
        if (b.Mode == BirdMode.Hold) return null;
        double across = Flat(subject - b.Pos).Length();
        if (b.Mode != BirdMode.Return && across > 0.9 * p.LeashMax) return Enter(ref b, BirdMode.Return, 1e6, p, rng, "out of range: coming back");
        if (b.Mode == BirdMode.Return && across < 0.5 * (p.LeashMin + p.LeashMax)) return Enter(ref b, BirdMode.Circle, Between(rng, 12, 30), p, rng, "back in range: circling");
        if (blocked && b.Mode != BirdMode.Return) { b.Radius = p.LeashMin; b.HeightShare = 1; }

        b.Timer -= dt;
        if (b.Timer > 0) return null;
        return b.Mode switch
        {
            BirdMode.Circle when mate is not null && rng.NextDouble() < 0.35 => Enter(ref b, BirdMode.Mate, Between(rng, 4, 8), p, rng, "a swing past a squad mate"),
            BirdMode.Circle => Enter(ref b, BirdMode.Wander, Between(rng, 6, 12), p, rng, "wandering along the slope"),
            _ => Enter(ref b, BirdMode.Circle, Between(rng, 12, 30), p, rng, "circling"),
        };
    }

    static string Enter(ref BirdState b, BirdMode mode, double seconds, BirdPreset p, Random rng, string why)
    {
        b.Mode = mode;
        b.Timer = seconds;
        if (mode == BirdMode.Circle) NewCircle(ref b, p, rng);
        return $"{mode}: {why}";
    }

    static void NewCircle(ref BirdState b, BirdPreset p, Random rng)
    {
        b.Radius = Between(rng, p.LeashMin + 0.15 * (p.LeashMax - p.LeashMin), p.LeashMax * 0.75);
        b.HeightShare = Between(rng, 0.3, 0.75);
        if (rng.NextDouble() < 0.25) b.Spin = -b.Spin;
    }

    #endregion

    #region Steering (heading and speed)

    static void Steer(ref BirdState b, double dt, Vector3 subject, Vector3? mate, Func<float, float, float>? ground, BirdPreset p)
    {
        var want = Wanted(b, subject, mate, ground, p);
        b.Dir = Turn(b.Dir, want, (float)(p.TurnRate * dt));

        // speed: cruise, more only to catch a subject that ran past the middle of the leash
        double across = Flat(subject - b.Pos).Length();
        double catchUp = Math.Max(0, across - 0.5 * (p.LeashMin + p.LeashMax)) * 0.8;
        double wantSpeed = Math.Clamp(p.Cruise + catchUp, 0, p.MaxSpeed);
        b.Speed = (float)(b.Speed + Math.Clamp(wantSpeed - b.Speed, -60 * dt, 60 * dt));
    }

    /// <summary>The heading the mode asks for, across the ground (unit).</summary>
    static Vector3 Wanted(BirdState b, Vector3 subject, Vector3? mate, Func<float, float, float>? ground, BirdPreset p)
    {
        var h = Flat(subject - b.Pos);
        float across = h.Length();
        var toward = across > 1e-3f ? h / across : b.Dir;
        var side = Perp(toward) * b.Spin;
        switch (b.Mode)
        {
            case BirdMode.Return:   // aims beside the subject, square to the line (the original's 200 to the side, scaled)
                return Unit(subject + side * (float)(0.5 * p.LeashMin) - b.Pos, b.Dir);
            case BirdMode.Mate when mate is { } m:   // beside the mate on this side, but never past the leash
                var aim = m + side * (float)(0.4 * p.LeashMin);
                var off = Flat(aim - subject);
                if (off.Length() > 0.8 * p.LeashMax) aim = subject + Vector3.Normalize(off) * (float)(0.8 * p.LeashMax);
                return Unit(aim - b.Pos, b.Dir);
            case BirdMode.Wander:   // along the terrain's contour, a light pull home
                return Unit(b.Dir + Contour(b.Pos, b.Dir, ground) * 0.6f + toward * 0.3f, b.Dir);
            default:   // circle the subject at the circle's radius: the tangent, plus a correction in or out
                float err = (float)Math.Clamp((across - b.Radius) / Math.Max(1, b.Radius) * 2, -1, 1);
                return Unit(side + toward * err, b.Dir);
        }
    }

    /// <summary>The terrain's contour direction at <paramref name="pos"/> on the side of <paramref name="dir"/> (zero on flat ground).</summary>
    static Vector3 Contour(Vector3 pos, Vector3 dir, Func<float, float, float>? ground)
    {
        if (ground is null) return Vector3.Zero;
        const float e = 16;   // Meitou's own finite-difference step for the terrain normal (birds.md)
        float dx = ground(pos.X + e, pos.Z) - ground(pos.X - e, pos.Z);
        float dz = ground(pos.X, pos.Z + e) - ground(pos.X, pos.Z - e);
        if (!float.IsFinite(dx + dz)) return Vector3.Zero;
        var slope = new Vector3(dx, 0, dz);
        if (slope.LengthSquared() < 0.01f) return Vector3.Zero;
        var contour = Perp(Vector3.Normalize(slope));
        return Vector3.Dot(contour, dir) >= 0 ? contour : -contour;
    }

    static Vector3 Turn(Vector3 dir, Vector3 want, float maxAngle)
    {
        float a = MathF.Atan2(dir.Z, dir.X), w = MathF.Atan2(want.Z, want.X);
        float d = MathF.IEEERemainder(w - a, 2 * MathF.PI);
        a += Math.Clamp(d, -maxAngle, maxAngle);
        return new Vector3(MathF.Cos(a), 0, MathF.Sin(a));
    }

    #endregion

    #region Flight (moving, height, the hard limits)

    static void Fly(ref BirdState b, double dt) => b.Pos += b.Dir * (float)(b.Speed * dt);

    /// <summary>The height: eased toward its share of the ceiling band over the terrain under the eye — plus 0.11.0 predictive
    /// lookahead so the bird smoothly climbs ahead of rising hills and ridges before they block the view.</summary>
    static void Climb(ref BirdState b, double dt, Vector3 subject, Func<float, float, float>? ground, bool blocked, BirdPreset p)
    {
        var (maxAhead, ridgeAhead) = Lookahead(b.Pos, b.Dir, b.Speed, subject, ground);
        float floor = MathF.Max(Floor(b.Pos, subject, ground), maxAhead);
        double share = blocked ? 1 : ridgeAhead ? Math.Max(b.HeightShare, 0.85) : b.HeightShare;
        double want = floor + p.CeilMin + share * (p.CeilMax - p.CeilMin);
        double climb = Math.Clamp((want - b.Pos.Y) * 1.5, -p.ClimbRate, p.ClimbRate) * dt;
        b.Pos.Y += (float)climb;
    }

    /// <summary>The never-broken limits: within the leash across the ground (never inside half its near end, so the eye is never in the
    /// subject), and inside the ceiling band over the terrain under the eye.</summary>
    public static void Clamp(ref BirdState b, Vector3 subject, Func<float, float, float>? ground, BirdPreset p)
    {
        var h = Flat(b.Pos - subject);
        float across = h.Length();
        var away = across > 1e-3f ? h / across : (b.Dir.LengthSquared() > 0.5f ? -b.Dir : Vector3.UnitX);
        float r = (float)Math.Clamp(across, 0.5 * p.LeashMin, p.LeashMax);
        if (r != across) b.Pos = new Vector3(subject.X, b.Pos.Y, subject.Z) + away * r;

        float floor = Floor(b.Pos, subject, ground);
        b.Pos.Y = (float)Math.Clamp(b.Pos.Y, floor + p.CeilMin, floor + p.CeilMax);
    }

    /// <summary>The terrain under the eye; without a ground (or a bad sample), the subject's feet.</summary>
    static float Floor(Vector3 pos, Vector3 subject, Func<float, float, float>? ground)
    {
        float g = ground?.Invoke(pos.X, pos.Z) ?? subject.Y;
        return float.IsFinite(g) ? g : subject.Y;
    }

    /// <summary>For the check and the fuzz harness: why the bird breaks a limit, or null.</summary>
    public static string? Broken(BirdState b, Vector3 subject, Func<float, float, float>? ground, BirdPreset p)
    {
        if (!Finite(b.Pos) || !Finite(b.Dir) || !Finite(b.Look) || !float.IsFinite(b.Speed)) return "not finite";
        const double tol = 0.25;   // a float holds about 0.06 at the map's edge (1e6 units)
        double across = Flat(b.Pos - subject).Length();
        if (across > p.LeashMax + tol || across < 0.5 * p.LeashMin - tol) return $"leash broken: {across:0.##} across";
        double over = b.Pos.Y - Floor(b.Pos, subject, ground);
        if (over < p.CeilMin - tol || over > p.CeilMax + tol) return $"ceiling broken: {over:0.##} over the ground";
        if (b.Speed < -0.01 || b.Speed > p.MaxSpeed + 0.01) return $"speed {b.Speed:0.##}";
        return null;
    }

    #endregion

    #region Small helpers

    static Vector3 Flat(Vector3 v) => new(v.X, 0, v.Z);

    static Vector3 Perp(Vector3 v) => new(-v.Z, 0, v.X);

    static Vector3 Unit(Vector3 v, Vector3 fallback)
    {
        v = Flat(v);
        return v.LengthSquared() > 1e-8f && Finite(v) ? Vector3.Normalize(v) : fallback;
    }

    static double Between(Random rng, double a, double b) => a + rng.NextDouble() * (b - a);

    public static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    #endregion
}
