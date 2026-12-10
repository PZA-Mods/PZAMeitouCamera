// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.8.0 (2026-12-05, the user: "We could probably wire up SlowMo/KillCam to follow the shells/flak huh?"): the follow shot's pure rules (no game
// types), so the fuzz harness tests them. A caller hands the camera a moving point (CameraApi.Follow: a rocket, a flak shell, a field gun or
// howitzer shell, a catapult stone of PZA's Air Combat, anything that flies); the camera rides behind it.
//   Heading  the direction the camera rides along: the caller's heading, else the point's own motion, else the last one; eased so a lobbed
//            shell's turn over the top of its arc never snaps the view; always a finite unit vector.
//   Chase    the pose: the eye behind the point along the heading, a little above and to one side, looking a little ahead of it. The point
//            always stays in the picture (inside 45% of the lens from the centre), also where the pitch limit moves the eye.
//   Linger   the point is gone (the shell burst or landed): the eye stays where it was, turns to the last point and pulls back, so the
//            burst is seen whole.
using System.Numerics;

namespace PZA.Camera.Meitou;

public static class FollowCore
{
    /// <summary>The eye behind the point, above it, to one side; the look point ahead of it (units, 10 to the metre).</summary>
    public const float Back = 42, Up = 12, Side = 6, Ahead = 15;
    /// <summary>The follow shot's lens (degrees).</summary>
    public const float Lens = 55;
    /// <summary>The heading's ease, per second (the eased share of a step is min(1, rate x dt)).</summary>
    public const float TurnRate = 6;
    /// <summary>The linger's pull-back: the eye ends at least this far from the last point (units), over the first PullSeconds.</summary>
    public const float PullTo = 110, PullSeconds = 0.8f;
    /// <summary>A follow lasts at most this long (real seconds) whatever the caller asks; 0 / NaN = DefaultSeconds.</summary>
    public const double MaxSeconds = 20, DefaultSeconds = 12, MinSeconds = 0.5;
    /// <summary>The linger after the point is gone (real seconds): the caller's, kept in 0 .. MaxLinger; negative / NaN = DefaultLinger.</summary>
    public const double DefaultLinger = 1.5, MaxLinger = 5;

    static bool Ok(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>A follow's length, real seconds.</summary>
    public static double Seconds(double asked) =>
        double.IsFinite(asked) && asked > 0 ? Math.Clamp(asked, MinSeconds, MaxSeconds) : DefaultSeconds;

    /// <summary>The linger after the point is gone, real seconds.</summary>
    public static double Linger(double asked) =>
        double.IsFinite(asked) && asked >= 0 ? Math.Min(asked, MaxLinger) : DefaultLinger;

    /// <summary>The heading after one frame of <paramref name="dt"/> real seconds: eased from <paramref name="prev"/> toward the caller's
    /// <paramref name="heading"/> (or the point's own <paramref name="motion"/> when the caller gives none). <paramref name="snap"/>: the first
    /// frame of a follow takes the new heading at once. Always a finite unit vector (+Z when nothing usable was ever given).</summary>
    public static Vector3 Heading(Vector3 prev, Vector3? heading, Vector3? motion, float dt, bool snap)
    {
        var from = Ok(prev) && prev.LengthSquared() > 1e-8f ? Vector3.Normalize(prev) : Vector3.UnitZ;
        Vector3? want = null;
        if (heading is { } h && Ok(h) && h.LengthSquared() > 1e-8f) want = Vector3.Normalize(h);
        else if (motion is { } m && Ok(m) && m.LengthSquared() > 1e-8f) want = Vector3.Normalize(m);
        if (want is not { } w) return from;
        if (snap) return w;
        float k = float.IsFinite(dt) && dt > 0 ? Math.Min(1, TurnRate * dt) : 0;
        var mixed = Vector3.Lerp(from, w, k);
        // straight opposite (a stone bouncing back, a nasty input): the lerp passes through zero; turn about the up axis instead
        if (mixed.LengthSquared() < 1e-6f) mixed = Vector3.Lerp(from, Vector3.Normalize(new Vector3(-from.Z, 0, from.X) is var r && r.LengthSquared() > 1e-8f ? r : Vector3.UnitX), k);
        return mixed.LengthSquared() > 1e-8f && Ok(mixed) ? Vector3.Normalize(mixed) : from;
    }

    /// <summary>The chase pose for the point <paramref name="at"/> flying along <paramref name="dir"/> (unit); <paramref name="side"/> +1 / -1.
    /// Null when the point is not a number.</summary>
    public static Pose? Chase(Vector3 at, Vector3 dir, int side)
    {
        if (!Ok(at)) return null;
        var d = Ok(dir) && dir.LengthSquared() > 1e-8f ? Vector3.Normalize(dir) : Vector3.UnitZ;
        var flat = new Vector3(-d.Z, 0, d.X);
        var right = flat.LengthSquared() > 1e-6f ? Vector3.Normalize(flat) : Vector3.UnitX;   // straight up or down: any side will do
        float sd = side < 0 ? -1 : 1;
        var eye = at - d * Back + Vector3.UnitY * Up + right * sd * Side;
        return ShotCore.FromEye(at + d * Ahead, eye, Lens * CamCore.Deg);
    }

    /// <summary>The linger pose <paramref name="t"/> real seconds after the point was last seen at <paramref name="last"/>: the eye of
    /// <paramref name="from"/> kept, the look turned onto the point and the eye pulled back along its own line to at least PullTo.</summary>
    public static Pose Linger(Pose from, Vector3 last, double t)
    {
        if (!from.Finite || !Ok(last)) return from;
        float k = ShotCore.Smooth((float)(double.IsFinite(t) && t > 0 ? Math.Min(1, t / PullSeconds) : 0));
        var eye = from.Eye;
        var p = ShotCore.FromEye(last, eye, from.Fov, from.Roll);
        float want = Math.Max(p.Distance, PullTo);
        return p with { Distance = Math.Clamp(p.Distance + (want - p.Distance) * k, ShotCore.MinDistance, ShotCore.MaxDistance) };
    }

    /// <summary>Whether <paramref name="point"/> is in the picture of <paramref name="p"/>: within <paramref name="share"/> of the half lens
    /// from the view's centre line (the check's measure: a point 45% of the half lens off centre is well inside the frame).</summary>
    public static bool InView(Pose p, Vector3 point, float share = 0.9f)
    {
        var eye = p.Eye;
        var look = p.Target - eye;
        var to = point - eye;
        if (look.LengthSquared() < 1e-8f || to.LengthSquared() < 1e-8f) return true;
        float c = Vector3.Dot(Vector3.Normalize(look), Vector3.Normalize(to));
        return MathF.Acos(Math.Clamp(c, -1, 1)) <= share * p.Fov / 2 + 1e-4f;
    }
}
