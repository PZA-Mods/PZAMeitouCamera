// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.8.3 (the user, 2026-12-13: "there's no way to like 'get out' of the killcam moment... should be a way to exit out of it"): the pure rules of
// the player's way out of a shot, so the fuzz harness tests them. While a shot, the moment between shots, a kill / knockout close-up or a
// follow holds the view, Esc, a right click, a fresh walking-key press or a controller (a stick freshly pushed past half, or B / Back / Start)
// hands the camera back at once. The two-shot while the player is still picking a target is not left this way (the caller's own window owns
// those inputs). Afterwards the caller that was left, and the kill cam, stay off the camera for a few seconds, so the next strike of a queue
// does not take it straight back.
namespace PZA.Camera.Meitou;

public static class ExitCore
{
    /// <summary>Real seconds the caller that was left may not take the camera again (a new pick or its own Release ends this early).</summary>
    public const double MuteSeconds = 10;
    /// <summary>Real seconds no kill cam shot starts after the player left any shot.</summary>
    public const double KillCamMuteSeconds = 5;
    /// <summary>The longest ease back after the player left (real seconds): "out" should feel like out.</summary>
    public const double ReturnSeconds = 0.35;
    /// <summary>A stick pushed past this share of its travel counts as input.</summary>
    public const float StickPush = 0.5f;
    public const ushort PadStart = 0x0010, PadBack = 0x0020, PadB = 0x2000;

    public static bool Skippable(Shots.Mode m) => m is Shots.Mode.Shot or Shots.Mode.Between or Shots.Mode.Impact or Shots.Mode.Follow;

    public static bool Pushed(short x, short y)
    {
        float fx = x / 32767f, fy = y / 32767f;
        return fx * fx + fy * fy > StickPush * StickPush;
    }

    /// <summary>What was held at the last look at the controllers, and whether there was one in this run.</summary>
    public struct PadState
    {
        public bool Looking, Pushed;
        public ushort Buttons;
    }

    /// <summary>One look at the controllers while <paramref name="active"/>: the reason to leave, or null. The first look of a run only notes
    /// what is already held, so a stick or a button held when the camera took the view never leaves it.</summary>
    public static string? Pad(ref PadState s, bool active, ushort buttons, bool pushed)
    {
        if (!active) { s = default; return null; }
        bool first = !s.Looking;
        ushort fresh = (ushort)(buttons & ~s.Buttons);
        bool push = pushed && !s.Pushed;
        (s.Looking, s.Buttons, s.Pushed) = (true, buttons, pushed);
        if (first) return null;
        if ((fresh & (PadB | PadBack | PadStart)) != 0) return "controller button";
        return push ? "controller stick" : null;
    }

    /// <summary>A walking key pressed anew (<paramref name="was"/>: whether one was held last tick; updated every tick, shot or not).</summary>
    public static bool Walk(ref bool was, bool walking)
    {
        bool fresh = walking && !was;
        was = walking;
        return fresh;
    }

    /// <summary>Whether <paramref name="caller"/> may not take the camera now because the player just left its shot.</summary>
    public static bool Muted(string caller, double now, string mutedCaller, double until) => caller == mutedCaller && now < until;
}
