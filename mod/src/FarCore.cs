// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.12.0 Far zoom (the user, 2026-12-27: "zoom all the way out at the press of a button, more than 600m"): one press eases the drawn camera out to
// a set height over the same spot, the wheel goes on from there, a second press eases back to the zoom before. Pure maths; Driver draws it.
// Meitou's own boom stays at its 2000 u; its free camera has no height limit, but the haze is solid from about 15 km at its default distance
// (KenshiHaze: 0.6 x 250000 u), so that is the end here.
namespace PZA.Camera.Meitou;

public static class FarCore
{
    /// <summary>Units per metre; the rig's own farthest boom; the farthest the wheel goes (15 km).</summary>
    public const float Metre = 10, RigMax = 2000, Max = 150000;
    /// <summary>Seconds of the ease out or back; the wheel's factor per notch; the least tilt when all the way out (a flat view would sit in
    /// the hills); how fast the wheel's change is followed (1/s).</summary>
    public const float EaseSeconds = 1.4f, Notch = 1.2f, MinPitchDeg = 55, WheelEase = 8;

    /// <summary>The distance a press goes to, from the setting in metres.</summary>
    public static float Target(double metres) => (float)Math.Clamp(double.IsFinite(metres) ? metres * Metre : 80000, RigMax * 2, Max);

    /// <summary>The wheel while far out (positive = in). Null = wheeled back in to the rig's own range: far zoom ends.</summary>
    public static float? Wheel(float dist, float notches)
    {
        if (!float.IsFinite(notches) || notches == 0) return dist;
        float d = dist * MathF.Pow(Notch, -Math.Clamp(notches, -20, 20));
        return d <= RigMax && notches > 0 ? null : Math.Clamp(d, RigMax, Max);
    }

    /// <summary>The ease's state one frame on (0 = the rig's own view, 1 = all the way out).</summary>
    public static float Step(float t, bool on, float dt)
    {
        float s = Math.Max(0, float.IsFinite(dt) ? dt : 0) / EaseSeconds;
        return Math.Clamp(on ? t + s : t - s, 0, 1);
    }

    /// <summary>The shown distance following the wheel's, evenly in zoom.</summary>
    public static float Follow(float shown, float want, float dt) =>
        !(shown > 0) ? want : shown * MathF.Pow(want / shown, 1 - MathF.Exp(-WheelEase * Math.Max(0, dt)));

    /// <summary>The drawn distance and tilt (radians) at <paramref name="t"/>. The distance runs evenly in zoom, so it neither jumps at the start nor
    /// crawls at the end; the tilt only ever gets steeper.</summary>
    public static (float Distance, float Pitch) Shape(float distance, float pitch, float far, float t)
    {
        if (t <= 0) return (distance, pitch);
        float k = t >= 1 ? 1 : t * t * (3 - 2 * t);
        float from = Math.Max(1, distance);
        return (from * MathF.Pow(Math.Max(far, 1) / from, k), pitch + (Math.Max(pitch, MinPitchDeg * CamCore.Deg) - pitch) * k);
    }
}
