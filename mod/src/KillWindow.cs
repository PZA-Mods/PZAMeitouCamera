// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.8.7 (the user, 2026-12-15: the kill cam "looks jank"): a fight is one kill cam shot. The pure rules, the same as PZA's SlowMo 0.6.0's
// moment window (so the camera and the slow time start and end together): a blow while a kill cam shot plays makes it last longer instead of
// starting another (the view stays on the first target; at most Max seconds in all), and after it the next waits: the cooldown, SlowMo's
// "wait between moments" setting; a kill waits half of it.
namespace PZA.Camera.Meitou;

public static class KillWindow
{
    /// <summary>The longest a window runs (real seconds) and the cooldown when PZA's SlowMo does not say.</summary>
    public const double Max = 6, DefaultCooldown = 8;

    /// <summary>Real seconds a new moment of this kind must wait after the last window.</summary>
    public static double Cooldown(string what, double cooldown)
    {
        double c = double.IsFinite(cooldown) ? Math.Clamp(cooldown, 0, 30) : DefaultCooldown;
        return what == "kill" ? c * 0.5 : c;
    }

    /// <summary>The last window ended at <paramref name="lastEnd"/> (NaN = never): a moment of this kind has to wait.</summary>
    public static bool Cooling(double now, double lastEnd, string what, double cooldown) =>
        !double.IsNaN(lastEnd) && now - lastEnd < Cooldown(what, cooldown);

    /// <summary>The seconds a window that began at <paramref name="start"/> may still be made longer by.</summary>
    public static double Room(double start, double now) => Math.Max(0, start + Max - now);

    /// <summary>A blow at <paramref name="now"/> makes the shot last <paramref name="want"/> seconds more: what is left of it afterwards.</summary>
    public static double Extend(double left, double want, double start, double now) =>
        Math.Max(left, Math.Min(double.IsFinite(want) ? want : 0, Room(start, now)));
}
