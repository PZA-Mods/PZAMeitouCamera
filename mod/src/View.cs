// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.8.4 multiplayer: what the camera looks at, whichever kind of session the game runs. A local game (single player) is a WorldSession; a
// player in a multiplayer game, the host too, runs a replica: it has the camera rig, the clock and the server's snapshot, and no World. The
// replica's type does not exist on the Meitou this mod is built against (0.27.0 and older), so its members are read by name.
using System.Reflection;
using HarmonyLib;
using Meitou.Game.Host;
using Meitou.Game.Host.Cameras;
using Meitou.Simulation;
using Meitou.Simulation.Session;

namespace PZA.Camera.Meitou;

public sealed class View
{
    /// <summary>The session itself: the camera tells one world from the next by it.</summary>
    public object Session { get; }
    /// <summary>The local game's session; null in a multiplayer game.</summary>
    public WorldSession? Local { get; }
    public CameraRig Camera { get; }
    public SimulationClock Simulation { get; }
    readonly Func<WorldSnapshot?> _snapshot;
    readonly Func<IWalkability?> _walk;

    View(object session, WorldSession? local, CameraRig camera, SimulationClock simulation, Func<WorldSnapshot?> snapshot, Func<IWalkability?> walk)
        => (Session, Local, Camera, Simulation, _snapshot, _walk) = (session, local, camera, simulation, snapshot, walk);

    public WorldSnapshot? Snapshot => _snapshot();
    /// <summary>The game's walls, rocks and buildings (the shots' line of sight); null when it has none.</summary>
    public IWalkability? Walkability => _walk();

    /// <summary>A character of the player's is there ("Camera on at load" waits for one).</summary>
    public bool HasPlayer => Local is { } l ? l.World.Player.Exists : Snapshot?.Characters.Any(c => c.IsPlayer) == true;

    static object? s_last;
    static View? s_view;

    /// <summary>The view of a session object; null when there is none, or it lacks a camera, a clock or a snapshot. The last one is kept
    /// (one host has one session at a time).</summary>
    public static View? Of(object? session)
    {
        if (session is null) return null;
        if (ReferenceEquals(session, s_last)) return s_view;
        s_view = Make(session);
        s_last = session;
        if (s_view is null) Log.Line($"no view of {session.GetType().Name}: camera modes stay off there");
        else if (s_view.Local is null) Log.Line($"view of a multiplayer game ({session.GetType().Name}): the camera and the server's snapshot are read");
        return s_view;
    }

    static View? Make(object s)
    {
        try
        {
            if (s is WorldSession w) return new View(s, w, w.Camera, w.Simulation, () => w.CurrentSnapshot, () => w.World.Walkability);
            var t = s.GetType();
            if (Get(t, "Camera")?.GetValue(s) is not CameraRig camera) return null;
            if (Get(t, "Simulation")?.GetValue(s) is not SimulationClock clock) return null;
            if (Get(t, "CurrentSnapshot") is not { } snap || !typeof(WorldSnapshot).IsAssignableFrom(snap.PropertyType)) return null;
            var walk = Get(t, "Walkability");
            return new View(s, null, camera, clock, () => snap.GetValue(s) as WorldSnapshot, () => walk?.GetValue(s) as IWalkability);
        }
        catch (Exception e) { Log.Exception("View", e); return null; }
    }

    static PropertyInfo? Get(Type t, string name)
    {
        // declared-first: a subclass may hide a member of its base with the same name
        for (var x = t; x is not null; x = x.BaseType)
            if (AccessTools.DeclaredProperty(x, name) is { GetMethod: { IsStatic: false } } p && p.GetIndexParameters().Length == 0) return p;
        return null;
    }
}
