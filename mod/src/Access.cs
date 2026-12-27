// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// The game's non-public types and members this mod reaches, looked up ONCE by name (MeitouClient 0.20.1, tag v0.20.1; the camera files are
// unchanged up to the 0.20.2 nightlies). A missing one turns the mod off with a line naming it, never a crash later.
// Public API used as is: WorldSession.Camera (CameraRig: IsFree, Strategy), StrategyCamera.Update / Yaw / Rotate, WorldCamera (Target, Yaw,
// Pitch, Distance, FieldOfView, Roll), CameraState, WorldSession.CurrentSnapshot (CharacterSnapshot.Id / Position / Yaw), InputBindings.Resolve.
using System.Reflection;
using HarmonyLib;
using Meitou.Game.Host;
using Meitou.Game.Host.Cameras;
using Meitou.Game.Host.Input;
using Meitou.Game.Rendering.Frame;
using PZA.MeitouUi;

namespace PZA.Camera.Meitou;

public static class Access
{
    /// <summary>Meitou.Game.GameHost (internal).</summary>
    public static Type GameHost = null!;
    /// <summary>Meitou.Game.Host.CameraSync (internal, 0.27+): holds ApplyCamera and NpcRange.</summary>
    public static Type? CameraSync;
    /// <summary>CameraSync.ApplyCamera(CameraState) (or GameHost.ApplyCamera on older Meitou).</summary>
    public static MethodInfo ApplyCamera = null!;
    /// <summary>StrategyCamera.Update(float, ActionState) (public): the strategy camera's tick, before the rig's leash and the state it keeps.</summary>
    public static MethodInfo StrategyUpdate = null!;
    /// <summary>InputBindings.Resolve(TickInput) (public): the control tick's keys.</summary>
    public static MethodInfo Resolve = null!;
    /// <summary>Meitou.Game.Ui.GameHotkeys.Key(Key, bool shift) (internal): K there is Put down and J Rescue, with or without Shift; the prefix
    /// skips it for Shift+K and Shift+J only.</summary>
    public static MethodInfo HotkeyKey = null!;

    /// GameHost.Session: a WorldSession field to Meitou 0.27.1-nightly.20261211.2, a ClientSession field after (PzaSession); null on a replica.
    public static PZA.MeitouUi.PzaSessionGetter Session = null!;
    public static AccessTools.FieldRef<object, WorldCamera> Camera = null!;
    public static AccessTools.FieldRef<object, object> Player = null!;
    /// <summary>PlayerInterface.Follow { get; } (CharacterId?): the character the camera follows (F).</summary>
    static PropertyInfo s_follow = null!;
    static MethodInfo? s_notice;

    public static List<string> ResolveAll()
    {
        var missing = new List<string>();
        var game = typeof(WorldSession).Assembly;
        GameHost = game.GetType("Meitou.Game.GameHost")!;
        CameraSync = game.GetType("Meitou.Game.Host.CameraSync");
        var player = game.GetType("Meitou.Game.PlayerInterface");
        var hotkeys = game.GetType("Meitou.Game.Ui.GameHotkeys");
        if (GameHost is null) missing.Add("type Meitou.Game.GameHost");
        if (player is null) missing.Add("type Meitou.Game.PlayerInterface");
        if (hotkeys is null) missing.Add("type Meitou.Game.Ui.GameHotkeys");
        if (missing.Count > 0) return missing;

        // Meitou 0.26.3-nightly.20261205.2 moved ApplyCamera to the CameraSync in host.CameraSync: found by shape, on either layout.
        ApplyCamera = Need(PzaHostShape.Find(GameHost!, "ApplyCamera", [typeof(CameraState)], out _), "GameHost.ApplyCamera(CameraState) (or the camera sync's)", missing);
        StrategyUpdate = Need(AccessTools.Method(typeof(StrategyCamera), "Update", [typeof(float), typeof(ActionState)]), "StrategyCamera.Update(float, ActionState)", missing);
        Resolve = Need(AccessTools.Method(typeof(InputBindings), "Resolve", [typeof(TickInput)]), "InputBindings.Resolve(TickInput)", missing);
        HotkeyKey = Need(AccessTools.Method(hotkeys!, "Key", [typeof(Key), typeof(bool)]), "GameHotkeys.Key(Key, bool)", missing);

        if (PZA.MeitouUi.PzaSession.Bind(GameHost) is { } session) Session = session;
        else missing.Add("GameHost.Session (" + PZA.MeitouUi.PzaSession.Shape(GameHost) + ")");
        Camera = Field<WorldCamera>(GameHost!, "Camera", missing);
        var pf = AccessTools.Field(GameHost, "Player");
        if (pf is null || pf.FieldType != player) missing.Add("field GameHost.Player");
        else Player = AccessTools.FieldRefAccess<object, object>(pf);

        s_follow = AccessTools.Property(player, "Follow")!;
        if (s_follow is null || s_follow.PropertyType != typeof(global::Meitou.Simulation.CharacterId?)) missing.Add("property PlayerInterface.Follow");
        // 0.6.1 (the 0.22.2 nightly of 2026-11-22 added a fifth parameter, float? height = null): StrategyCamera.Place is found by its shape,
        // old or new, never bound at compile time (an optional parameter is filled in by the compiler, so a 0.20.1 build calls the 4-argument
        // one and fails on a Meitou that only has 5). A miss only turns the zoom stops, the zoom band and the Cinematic zoom lock off.
        var v2 = typeof(System.Numerics.Vector2);
        s_place4 = AccessTools.Method(typeof(StrategyCamera), "Place", [v2, typeof(float), typeof(float), typeof(float)]);
        s_place5 = s_place4 is null ? AccessTools.Method(typeof(StrategyCamera), "Place", [v2, typeof(float), typeof(float), typeof(float), typeof(float?)]) : null;
        // 0.6.2: the new shape also re-finds the pivot's height, from the given one (its map features: a raised street, a bridge, a cliff
        // block) or, with none, from above the bare ground. Meitou's own re-placings in place pass Pivot.Y (CameraLeash, CameraRig.MovePivot),
        // so the Kit does too; without it a zoom snap on a raised feature would drop the view to the ground below.
        s_pivot = s_place5 is not null ? AccessTools.Property(typeof(StrategyCamera), "Pivot") : null;
        if (s_place5 is not null && s_pivot?.PropertyType != typeof(System.Numerics.Vector3)) s_pivot = null;
        if (s_place4 is null && s_place5 is null) Log.Line("StrategyCamera.Place not found: zoom stops, the zoom band and the Cinematic zoom lock stay off");
        // optional: the message line (as PZA's SlowMo and WASD Control); a miss only turns the messages off
        s_notice = AccessTools.Method(player, "Notice", [typeof(string), typeof(bool), typeof(string)]);

        // the public members this mod relies on (a later Meitou could rename them)
        foreach (var (t, name) in new[] { (typeof(StrategyCamera), "Rotate"), (typeof(StrategyCamera), "get_Yaw"), (typeof(CameraRig), "get_IsFree"),
                     (typeof(CameraRig), "get_Strategy"), (typeof(WorldCamera), "set_FieldOfView"), (typeof(WorldCamera), "set_Roll") })
            if (t.GetMethod(name) is null) missing.Add($"method {t.Name}.{name}");
        return missing;
    }

    static System.Reflection.MethodInfo? s_place4, s_place5;
    static System.Reflection.PropertyInfo? s_pivot;

    /// <summary>The strategy camera placed at a boom length (its pivot, heading and tilt kept): Meitou's StrategyCamera.Place, whichever shape
    /// this Meitou has. False when it has neither (logged once at start).</summary>
    public static bool PlaceStrategy(StrategyCamera strat, System.Numerics.Vector2 pivot, float yaw, float pitch, float distance, float? height = null)
    {
        try
        {
            if (s_place4 is not null) { s_place4.Invoke(strat, [pivot, yaw, pitch, distance]); return true; }
            if (s_place5 is not null)
            {
                float? h = height is { } hv && float.IsFinite(hv)
                    ? hv
                    : s_pivot?.GetValue(strat) is System.Numerics.Vector3 p && float.IsFinite(p.Y) ? p.Y : null;
                s_place5.Invoke(strat, [pivot, yaw, pitch, distance, h]);
                return true;
            }
        }
        catch (Exception e) { Log.Exception("StrategyCamera.Place", e); }
        return false;
    }

    /// <summary>Which StrategyCamera.Place this Meitou has (the check): 4, 5 or 0 (none).</summary>
    public static int PlaceShape => s_place4 is not null ? 4 : s_place5 is not null ? 5 : 0;

    static AccessTools.FieldRef<object, T> Field<T>(Type t, string name, List<string> missing)
    {
        var f = AccessTools.Field(t, name);
        if (f is null || f.FieldType != typeof(T)) { missing.Add($"field {t.Name}.{name}"); return null!; }
        return AccessTools.FieldRefAccess<T>(t, name);
    }

    static MethodInfo Need(MethodInfo? m, string name, List<string> missing)
    {
        if (m is null) missing.Add("method " + name);
        return m!;
    }

    public static global::Meitou.Simulation.CharacterId? Follow(object player) => (global::Meitou.Simulation.CharacterId?)s_follow.GetValue(player);

    public static bool HasNotice => s_notice is not null;

    /// <summary>CameraSync.NpcRange / GameHost.NpcRange (private float): the character draw distance. Optional.</summary>
    static PropertyInfo? s_npcRange;
    static MemberInfo? s_npcRangeVia;
    static bool s_npcLooked;
    public static float? NpcRange(object host)
    {
        if (!s_npcLooked)
        {
            s_npcLooked = true;
            // on GameHost, or (Meitou 0.26.3-nightly.20261205.2) on the CameraSync in host.CameraSync
            s_npcRange = PzaHostShape.FindProperty(GameHost, "NpcRange", typeof(float), out s_npcRangeVia);
            Log.Line(s_npcRange is null ? "GameHost.NpcRange not found: the long-lens cameras are not kept inside the character draw distance"
                                        : "GameHost.NpcRange found: the long-lens cameras keep the characters drawn");
        }
        try { return s_npcRange is not null && PzaHostShape.Owner(host, s_npcRangeVia) is { } owner && s_npcRange.GetValue(owner) is float r && float.IsFinite(r) ? r : null; }
        catch (Exception e) { Log.Exception("NpcRange", e); return null; }
    }
    public static void Notice(object player, string text) => s_notice!.Invoke(player, [text, false, null]);

    // 0.8.2: GameHost.Session read raw (typed object), for the joined-game test: Session above answers null for a replica.
    static FieldInfo? s_rawField;
    static PropertyInfo? s_rawProp;
    static bool s_rawBound;

    /// <summary>0.8.2: the host's session is a non-WorldSession (a multiplayer game's replica, the host's too). A failure to read =
    /// not joined.</summary>
    public static bool Joined(object? host) => Raw(host) is { } raw && raw is not WorldSession;

    /// <summary>0.8.4: the camera's view of the host's session, a replica's too (View).</summary>
    public static View? ViewOf(object? host) => View.Of(Raw(host));

    /// <summary>The host's session object, whatever its type; null when there is none or it cannot be read. Never throws.</summary>
    static object? Raw(object? host)
    {
        try
        {
            if (host is null || GameHost is null) return null;
            if (!s_rawBound)
            {
                s_rawBound = true;
                s_rawField = AccessTools.Field(GameHost, "Session");
                if (s_rawField is { IsStatic: true }) s_rawField = null;
                if (s_rawField is null && AccessTools.Property(GameHost, "Session") is { GetMethod: { IsStatic: false } } p && p.GetIndexParameters().Length == 0)
                    s_rawProp = p;
            }
            return s_rawField is not null ? s_rawField.GetValue(host) : s_rawProp?.GetValue(host);
        }
        catch { return null; }
    }

    #region Depth of field and Photo Mode (0.8.8: public ICameraModifier)

    // 0.8.0: DoF (CinematicView / FocusDistance / Aperture) and Photo Mode handover (OnPhotoModeChanged + scoped FieldOfViewOverride)
    // are provided natively by Meitou 0.33+'s ModContext.AddCameraModifier(ICameraModifier) with zero reflection.
    public static List<string> ResolveOptional() =>
        ["camera modifier: public ICameraModifier (CinematicView DoF, Photo Mode handover, automatic FOV restore)"];

    public static bool HasDof => true;

    #endregion

    #region PZA's WASD Control (optional, read only)

    static bool s_wasdApiLooked;
    static MethodInfo? s_wasdNormal;

    /// <summary>0.6.1 (agreed with PZA's WASD &amp; Controller Support, 2026-11-21: the latest player choice wins): a Kit camera picked while a
    /// WASD view is on asks WASD for its normal view through its WasdApi.SetNormalView(string caller), found by name. Without it the Kit stays
    /// stood down for the view, as before, and says so once.</summary>
    public static void AskWasdNormalView(string from)
    {
        if (!s_wasdApiLooked)
        {
            s_wasdApiLooked = true;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type? t = null;
                try { t = asm.GetType("PZA.WASDControl.Meitou.WasdApi"); } catch { }
                if (t?.GetMethod("SetNormalView", BindingFlags.Public | BindingFlags.Static, [typeof(string)]) is { } m) { s_wasdNormal = m; break; }
            }
            Log.Line(s_wasdNormal is null ? "PZA's WASD Control has no WasdApi.SetNormalView: its view stays on until you turn it off" : "PZA's WASD Control's WasdApi.SetNormalView found");
        }
        if (s_wasdNormal is null) return;
        try { s_wasdNormal.Invoke(null, ["pza.camera"]); Counters.Add("wasd.normal_view_asked"); Log.Line($"asked PZA's WASD Control for its normal view ({from})"); }
        catch (Exception e) { Log.Exception("WasdApi.SetNormalView", e); }
    }

    static bool s_wasdLooked;
    static FieldInfo? s_wasdOn, s_wasdView;
    static PropertyInfo? s_wasdActive;   // 0.6.1: WasdApi v1's ViewActive (WASD 995572e), preferred over its internals

    /// <summary>PZA's WASD Control for Meitou has one of its own views on (over the shoulder, first person): it places the drawn camera itself
    /// (its SandboxScenario.FollowCamera postfix), so this mod stands down. Read by name from its assembly when it is loaded; false without it.</summary>
    public static bool WasdViewOn()
    {
        if (!s_wasdLooked)
        {
            s_wasdLooked = true;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.GetType("PZA.WASDControl.Meitou.Driver") is not { } d) continue;
                s_wasdActive = asm.GetType("PZA.WASDControl.Meitou.WasdApi")?.GetProperty("ViewActive", BindingFlags.Public | BindingFlags.Static);
                if (s_wasdActive?.PropertyType != typeof(bool)) s_wasdActive = null;
                s_wasdOn = d.GetField("On", BindingFlags.Public | BindingFlags.Static);
                s_wasdView = asm.GetType("PZA.WASDControl.Meitou.Views")?.GetField("Current", BindingFlags.Public | BindingFlags.Static);
                Log.Line($"PZA's WASD Control found: its views {(s_wasdActive is not null ? "are watched (WasdApi.ViewActive)" : s_wasdOn is not null && s_wasdView is not null ? "are watched" : "cannot be read (stand-down by the camera check only)")}");
            }
        }
        if (s_wasdActive is not null)
        {
            try { return s_wasdActive.GetValue(null) is true; } catch { s_wasdActive = null; }
        }
        if (s_wasdOn?.GetValue(null) is not true || s_wasdView?.GetValue(null) is not { } v) return false;
        return v.ToString() != "Normal";
    }

    #endregion
}
