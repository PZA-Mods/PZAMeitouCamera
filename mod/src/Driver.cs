// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// The behaviour, as the RE_Kenshi plugin's, in two layers (route: the port notes):
//   rig   (StrategyCamera.Update postfix, each control tick): only the YAW. The strategy camera's heading is what WASD / arrow panning and the
//         follow camera use, so the turning cameras (Turntable, Chase, Hip level, Profile) and the settling ones (Isometric, Side view) turn
//         the rig itself, through its public Rotate. The rig's tilt, boom and pivot height stay the game's.
//   drawn (GameLoop.PlaceSceneCameras postfix, each frame): the TILT, the LENS, the long lens's distance, Off-centre and the Dutch roll, written
//         on the drawn WorldCamera after the game copied the rig to it (GameHost.ApplyCamera) and after the follow camera moved its target;
//         Meitou's KeepEyeAboveGround then keeps the eye above the ground and UpdateView builds the picking matrix from what we drew.
//         GameHost.ApplyCamera writes the rig's yaw, tilt, boom (and the roll 0) again every frame, so nothing piles up; the lens is the one thing
//         it never writes: it is remembered and handed back exactly (only when it is still ours).
// It stands down (logged once per reason) while: the title screen shows; the cinema or a scene holds the camera (no ApplyCamera this frame);
// Meitou's free camera flies; PZA's WASD Control has a view on; or anything else (photo mode, the squad tour, another mod) turned the drawn
// camera after ApplyCamera (the plugin's v0.17.1 rule: never write against another camera).
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Meitou.Game.Host;
using Meitou.Game.Host.Cameras;
using Meitou.Game.Host.Input;
using Meitou.Game.Rendering.Frame;
using Meitou.Modding;
using Meitou.Simulation;
using PZA.MeitouUi;

namespace PZA.Camera.Meitou;

/// <summary>The camera's focus point, published every frame for a later PZA Tilt-Shift on Meitou (on Kenshi, PZA Camera sent the pivot to
/// PZA Tilt-Shift through PZA_SetSetting, plugin v0.17.3 / v0.18.1). Another mod reads these fields by name (type
/// "PZA.Camera.Meitou.CameraFocus" in assembly PZACamera.Meitou); no reference to this mod is needed.</summary>
public static class CameraFocus
{
    /// <summary>The point the camera looks at, world units: the followed character's tracked point (or the strategy pivot), Off-centre's shift
    /// left out, so a sharp zone stays on the character.</summary>
    public static Vector3 Point;
    /// <summary>The drawn eye, world units.</summary>
    public static Vector3 Eye;
    /// <summary>|Point - Eye|: the focus distance.</summary>
    public static float Distance;
    /// <summary>The drawn vertical lens, radians.</summary>
    public static float FieldOfView;
    /// <summary>The camera in use ("Off", "Diorama", ...; Cinematic gives the camera it plays now).</summary>
    public static string Camera = "Off";
    /// <summary>Counts the frames published (0 = never: the mod is off).</summary>
    public static long Frame;
}

public static class Driver
{
    /// <summary>The camera picked (Cinematic stays Cinematic; <see cref="Effective"/> is the one it plays).</summary>
    public static Cam Current = Cam.Off;
    public static CamSettings Settings = new();
    public static ModSettingsGroup? Group;
    /// <summary>The game host seen last (GameHost.ApplyCamera postfix).</summary>
    public static object? Host;
    /// <summary>0.5.0 (the user, 2026-11-20: "The camera needs to pause when the player pauses... looking at YOU Cinematic mode"): the game is
    /// paused (Meitou's SimulationClock.IsPaused: the pause key, speed 0, a load hold), read once a frame. While it is, Cinematic's switch timer and
    /// Turntable's spin stand still and a called shot's timers stop; the player's own turning and zooming, and eases already under way, go on.</summary>
    public static bool Paused;
    /// <summary>0.5.0: the mod resolved the game and patched it (CameraApi answers only then).</summary>
    public static bool Ready;
    /// <summary>Why it stands down now; null = it draws.</summary>
    public static string? StandDown { get; private set; }

    static readonly ConcurrentQueue<(Action Do, string What)> s_pending = new();
    static bool s_applied, s_started;
    /// <summary>0.6.1 (a code review, 2026-11-22): the world "Camera on at load" was last decided for; a new one decides again. Watched here,
    /// not at a world's Dispose: on a load Meitou readies the new world before it disposes the old one.</summary>
    static object? s_startedFor;
    static float s_appYaw, s_appPitch, s_appDist;
    static float s_pitch = float.NaN, s_gameFov = float.NaN, s_ourFov = float.NaN, s_ourRoll;
    static long s_lastFrame;
    static Cam s_cine = Cam.Diorama;
    static double s_cineLeft;
    static readonly Stopwatch s_clock = Stopwatch.StartNew();
    static double s_userTurn = -100;
    static CharacterId s_charId = CharacterId.None;
    static Vector3 s_charPos;
    static float s_charSpeed;
    static (double Old, double At)? s_lowUndo;
    static float s_charYaw = float.NaN;
    const float ExtraZoomAt = 1990f, MaxExtraZoom = 3f;
    static float s_extraZoom = 1f, s_wheel, s_birdExtra = 1f;
    /// <summary>0.8.6: zoom-out multiplier beyond Meitou's 2000 u boom cap (1..3 -> up to 6000 u = 600 m).</summary>
    public static float ExtraZoom => s_extraZoom;
    // 0.3.0: zoom stops (the pinned stop per camera, -1 = not pinned yet), Keep in view, Side view's line-up, the Diorama look
    static readonly int[] s_zsIdx = Enumerable.Repeat(-1, Enum.GetValues<Cam>().Length).ToArray();
    static KeepView.State s_kv = KeepView.State.Home;
    static double s_kvShownExtra, s_kvShownZoom = 1, s_kvClock;
    static bool s_kvSaid;
    const string DioramaHolder = "pza.camera.diorama", FisheyeHolder = "pza.camera.fisheye";
    static bool s_lookOn, s_lookHeld, s_fishOn, s_fishHeld;
    static string s_lookPrevTs = "Off";

    /// <summary>The ground (or sea, or a building floor) height under a point: the session rig's GroundAt, set each frame (the offline check sets
    /// its own).</summary>
    public static Func<float, float, float>? Ground;
    /// <summary>Side view's settle offset (degrees) from SideAlign: its steps start from the followed character's side.</summary>
    public static double SideOffsetDeg;
    /// <summary>The Diorama look is on (Diorama camera + PZA's Looks' Diorama tilt-shift; the plugin's v0.18.0 button).</summary>
    public static bool LookOn => s_lookOn;
    /// <summary>0.13.3: The Fisheye toggle is on (transient LooksApi.Hold on Post-FX 0.9.3+, or SetFisheye on older Post-FX).</summary>
    public static bool FishOn => s_fishOn;

    /// <summary>The camera drawn: Cinematic's current one, else the one picked.</summary>
    public static Cam Effective => Current == Cam.Cinematic ? s_cine : Current;

    /// <summary>The window's buttons, the hotkeys and the debug row queue here; the next frame runs them (on the host thread). 0.8.2: at most
    /// <see cref="MaxPending"/> wait; beyond that the oldest is dropped (where no frames run, e.g. a dedicated server, CameraApi calls would
    /// otherwise pile up). A frame drains the queue, so single player never comes near it.</summary>
    public static void Queue(Action a, string what)
    {
        s_pending.Enqueue((a, what));
        while (s_pending.Count > MaxPending && s_pending.TryDequeue(out _)) Counters.Add("queue.dropped_oldest");
    }

    /// <summary>0.8.2: the most actions that wait for a frame.</summary>
    public const int MaxPending = 64;

    /// <summary>0.8.2: this is a multiplayer game (GameHost.Session is no WorldSession). 0.8.4: camera modes and shots draw there too, from
    /// the replica's camera and snapshot; shots ask for no slow time (the server's clock is everyone's).</summary>
    public static bool Joined;

    /// <summary>Once a frame: notes a join (one log line per joined game) and its end.</summary>
    static void CheckJoined(object? host)
    {
        bool joined = Access.Joined(host);
        if (joined == Joined) return;
        Joined = joined;
        if (!joined) { Counters.Add("mp.left"); return; }
        Counters.Add("mp.joined");
        Log.Line("multiplayer: the camera modes and shots work on your own view; shots do not slow time there (the server's clock is shared).");
    }

    /// <summary>How many actions wait, and dropping them (the offline check).</summary>
    public static int PendingCount => s_pending.Count;
    public static void ClearPending() { while (s_pending.TryDequeue(out _)) { } }

    /// <summary>Runs what is queued (public for the offline check, which has no frame loop).</summary>
    public static int RunPending()
    {
        int n = 0;
        while (s_pending.TryDequeue(out var p))
        {
            n++;
            try { p.Do(); }
            catch (Exception e) { Log.Exception(p.What, e); }
        }
        return n;
    }

    #region Actions

    /// <summary>Switches to a camera; the active one again turns the camera off (the plugin's menu).</summary>
    public static void Pick(Cam c, string from)
    {
        if (!Settings.Isometric && CamCore.Hideable(c))
        {
            Counters.Add("pick.hidden");
            Log.Line($"camera {c} is hidden (Settings > Mods > Long-lens cameras is off) ({from})");
            return;
        }
        if (c == Current && c != Cam.Off) c = Cam.Off;
        if (c is Cam.BirdsEye or Cam.Filmer or Cam.Cinematic) EndFar("camera " + c);
        var was = Current;
        Current = c;
        if (c == Cam.Cinematic)
        {
            s_cine = CamCore.Playlist(Settings.CinematicHipLevel, Settings.Isometric)[0];
            s_cineLeft = Settings.CinematicSeconds;
        }
        Array.Fill(s_zsIdx, -1);
        if (c == Cam.SideView) LineUpSide();
        s_bird.Ready = false;   // 0.7.0: a new bird starts from the camera as it is
        BirdYaw = float.NaN;
        s_film.Ready = false;
        if (s_lookOn && c != Cam.Diorama) EndLook("another camera picked");
        Counters.Add("pick." + c);
        if (c != Cam.Off && Access.WasdViewOn()) Access.AskWasdNormalView(from);
        Log.Line($"camera {c} ({from}; was {was})");
        Notice(c == Cam.Off ? Strings.T("msg.off") : c == Cam.Cinematic ? Strings.TF("msg.cine", Strings.CamName(s_cine)) : Strings.TF("msg.camera", Strings.CamName(c)));
    }

    /// <summary>Off-centre, Dutch angle, 0.5x lens: on / off. Turning one on with the camera Off switches to Free (the plugin's 0.5x lens rule),
    /// since Off never touches the camera.</summary>
    public static void ToggleExtra(string key, string from)
    {
        var p = typeof(CamSettings).GetProperty(key)!;
        bool on = !(bool)p.GetValue(Settings)!;
        SetSetting(key, on);
        Counters.Add($"extra.{key}.{(on ? "on" : "off")}");
        Log.Line($"{key} {(on ? "on" : "off")} ({from})");
        if (key == nameof(CamSettings.ZoomStops)) Array.Fill(s_zsIdx, -1);
        if (on && Current == Cam.Off && CamWindow.Extras.Contains(key)) Pick(Cam.Free, from + ", for " + key);
    }

    /// <summary>Side view lines up with the followed character's side (the plugin's SideAlign, v0.15.0): its 90-degree steps start there.</summary>
    static void LineUpSide()
    {
        double step = Settings.SideYawStep;
        if (!Settings.SideAlign || !(step > 0) || float.IsNaN(s_charYaw) || Host is not { } h || Access.ViewOf(h) is not { } s)
        {
            SideOffsetDeg = 0;
            Log.Line("Side view: world steps (not following anyone, or Side view lines up is off)");
            return;
        }
        double side = CamCore.ProfileYaw(s_charYaw, s.Camera.Strategy.Yaw, 0) / CamCore.Deg;
        SideOffsetDeg = side - Math.Floor(side / step) * step;
        Counters.Add("side.lined_up");
        Log.Line($"Side view: lined up with the followed character's side ({side:0} degrees; steps of {step:0} from there)");
    }

    /// <summary>The Diorama look (the plugin's v0.18.0 button): Diorama + PZA's Looks' Diorama tilt-shift; off puts the old tilt-shift back.
    /// 0.13.3: on Post-FX 0.9.3+ (LooksApi v9+), uses transient Hold/Release so the player's saved Tilt-Shift setting is never overwritten.</summary>
    public static void ToggleLook(string from)
    {
        if (s_lookOn) { EndLook(from); if (Current == Cam.Diorama) Pick(Cam.Off, from); return; }
        if (LooksLink.Current is not { } ts) { Counters.Add("look.no_looks"); Log.Line("Diorama look: needs PZA's Looks (" + from + ")"); return; }
        s_lookPrevTs = ts;
        if (LooksLink.CanHold)
        {
            if (!LooksLink.Hold(DioramaHolder, "TiltShift", "PZA Diorama")) return;
            s_lookHeld = true;
        }
        else
        {
            if (!LooksLink.Set("PZA Diorama", from + ", Diorama look")) return;
            s_lookHeld = false;
        }
        s_lookOn = true;
        if (Current != Cam.Diorama) Pick(Cam.Diorama, from + ", Diorama look");
        Counters.Add("look.on");
        Log.Line($"Diorama look on ({from}; {(s_lookHeld ? "transient hold" : $"tilt-shift was {s_lookPrevTs}")})");
    }

    static bool s_fishPrevWide;

    /// <summary>0.4.1, the plugin's Fisheye button (v0.14.0): PZA's Looks' fisheye on together with the 0.5x lens (its lens is the chain's own,
    /// so the 0.5x lens widens it as on Kenshi); with the camera Off that picks Free. Off: the fisheye off and the 0.5x lens back as it was.
    /// 0.13.3: on Post-FX 0.9.3+ (LooksApi v9+), uses transient Hold/Release so the player's saved Fisheye setting is never overwritten.</summary>
    public static void ToggleFisheye(string from)
    {
        if (LooksLink.Fisheye is not { } now) { Counters.Add("fisheye.no_looks"); Log.Line("Fisheye: needs PZA's Looks 0.3.0 or newer (" + from + ")"); return; }
        if (!s_fishOn && now == "Off")
        {
            if (LooksLink.CanHold)
            {
                if (!LooksLink.Hold(FisheyeHolder, "Fisheye", LooksLink.FisheyeOn)) return;
                s_fishHeld = true;
            }
            else
            {
                if (!LooksLink.SetFisheye(LooksLink.FisheyeOn, from)) return;
                s_fishHeld = false;
            }
            s_fishOn = true;
            s_fishPrevWide = Settings.WideLens;
            if (!Settings.WideLens) ToggleExtra(nameof(CamSettings.WideLens), from + ", Fisheye");
            else if (Current == Cam.Off) Pick(Cam.Free, from + ", Fisheye");
            Counters.Add("fisheye.on");
            return;
        }
        if (s_fishHeld) { LooksLink.Release(FisheyeHolder); s_fishHeld = false; }
        else LooksLink.SetFisheye("Off", from);
        s_fishOn = false;
        if (!s_fishPrevWide && Settings.WideLens) ToggleExtra(nameof(CamSettings.WideLens), from + ", Fisheye off");
        Counters.Add("fisheye.off");
    }

    static void EndLook(string why)
    {
        s_lookOn = false;
        if (s_lookHeld)
        {
            s_lookHeld = false;
            LooksLink.Release(DioramaHolder);
            Counters.Add("look.off");
            Log.Line($"Diorama look off ({why}; transient hold released)");
            return;
        }
        LooksLink.Set(s_lookPrevTs, "Diorama look off: " + why);
        Counters.Add("look.off");
        Log.Line($"Diorama look off ({why}; tilt-shift back to {s_lookPrevTs})");
    }

    /// <summary>The camera whose stops the window shows and sets (Off and Cinematic use Free's).</summary>
    public static Cam StopsCamera => ZoomStops.Has(Effective) ? Effective : Cam.Free;

    /// <summary>A camera's stops: saved ones (Zs&lt;Camera&gt;0..2, 0 = not set) over the researched defaults, sorted.</summary>
    public static double[] StopsFor(Cam c)
    {
        double tilt = CamCore.Tilt(c, Settings) is { } t && t > 0 ? t : Settings.Tilt;
        double fov = float.IsNaN(s_gameFov) ? 50 : s_gameFov / CamCore.Deg;
        var d = ZoomStops.Defaults(c, tilt, fov);
        for (int i = 0; i < ZoomStops.N; i++)
            if (typeof(CamSettings).GetProperty($"Zs{c}{i}")?.GetValue(Settings) is double v && v > 0) d[i] = ZoomStops.ClampD(v);
        Array.Sort(d);
        return d;
    }

    /// <summary>Near / Mid / Far: the zoom seen now becomes this camera's stop k (the plugin's buttons); Reset (k = -1) goes back to the defaults.</summary>
    public static void SaveStop(int k, string from)
    {
        var c = StopsCamera;
        if (k < 0)
        {
            for (int i = 0; i < ZoomStops.N; i++) SetSetting($"Zs{c}{i}", 0.0);
            Array.Fill(s_zsIdx, -1);
            Counters.Add("stops.reset");
            Log.Line($"zoom stops {c}: back to the researched {string.Join(" / ", StopsFor(c).Select(x => x.ToString("0")))} ({from})");
            return;
        }
        if (Host is not { } h || Access.ViewOf(h) is not { } s) { Counters.Add("stops.no_camera"); return; }
        var (stops, at) = ZoomStops.SetStop(StopsFor(c), k, s.Camera.Strategy.Distance);
        for (int i = 0; i < ZoomStops.N; i++) SetSetting($"Zs{c}{i}", stops[i]);
        s_zsIdx[(int)c] = at;
        Counters.Add("stops.saved");
        Log.Line($"zoom stops {c}: {string.Join(" / ", stops.Select(x => x.ToString("0")))} (stop {k} set to {s.Camera.Strategy.Distance:0}, {from})");
    }

    /// <summary>A settings row's - / + / Reset (the window's SETTINGS tab).</summary>
    public static void StepRow(string key, int dir, string from)
    {
        var row = Rows.Find(key);
        var p = typeof(CamSettings).GetProperty(key)!;
        double v = dir == 0 ? (double)p.GetValue(new CamSettings())! : CamCore.StepValue((double)p.GetValue(Settings)!, row.Step, row.Min, row.Max, dir);
        SetSetting(key, v);
        Counters.Add("row." + key);
        Log.Line($"{key} = {v.ToString(System.Globalization.CultureInfo.InvariantCulture)} ({from})");
        if (key == nameof(CamSettings.ShiftLeftPct) && !Settings.OffCentre) SetSetting(nameof(CamSettings.OffCentre), true);   // the plugin's rule
    }

    public static void ResetAll(string from)
    {
        foreach (var r in Rows.All.Concat(Rows.View).Concat(Rows.Shots)) StepRow(r.Key, 0, from);
        Log.Line("every settings row back to its default (" + from + ")");
    }

    /// <summary>Shift+J: the tilt seen now becomes Diorama Low's; again within 5 s puts the old one back (the plugin's undo).</summary>
    public static void CaptureLow(string from)
    {
        double now = s_clock.Elapsed.TotalSeconds;
        if (s_lowUndo is { } u && now - u.At < 5)
        {
            SetSetting(nameof(CamSettings.LowTilt), u.Old);
            s_lowUndo = null;
            Counters.Add("low.undo");
            Log.Line($"Low angle put back to {u.Old:0} ({from})");
            Notice(Strings.TF("msg.low.undo", u.Old.ToString("0", System.Globalization.CultureInfo.InvariantCulture)));
            return;
        }
        float pitch = !float.IsNaN(s_pitch) ? s_pitch : Host is { } h && Access.ViewOf(h) is { } s ? s.Camera.Strategy.Pitch : float.NaN;
        if (float.IsNaN(pitch)) { Counters.Add("low.no_camera"); return; }
        double deg = Math.Round(Math.Clamp(pitch / CamCore.Deg, CamCore.MinPitchDeg, CamCore.MaxPitchDeg));
        s_lowUndo = (Settings.LowTilt, now);
        SetSetting(nameof(CamSettings.LowTilt), deg);
        Counters.Add("low.saved");
        Log.Line($"Low angle saved: {deg:0} degrees ({from}; was {s_lowUndo.Value.Old:0})");
        Notice(Strings.TF("msg.low.saved", deg.ToString("0", System.Globalization.CultureInfo.InvariantCulture)));
    }

    public static void NoticePublic(string text) => Notice(text);

    static void Notice(string text)
    {
        if (!Settings.Popups) return;
        if (PzaUi.Player is not { } player || !Access.HasNotice) { Counters.Add("notice.unavailable"); return; }
        try { Access.Notice(player, text); Counters.Add("notice.shown"); }
        catch (Exception e) { Log.Exception("notice", e); }
    }

    /// <summary>Changes a setting through its group, so the settings page shows it and Meitou keeps it.</summary>
    public static void SetSetting(string key, object value) => PzaSettings.Set(Group, Settings, key, value);

    #endregion

    #region Keys (InputBindings.Resolve postfix)

    /// <summary>0.10.0: Shift+K / Shift+J moved to Meitou's rebindable AddKeyAction; Resolve only reads the mouse wheel for extra zoom-out.</summary>
    public static void OnResolve(TickInput input)
    {
        if (PzaUi.Typing) return;
        if (input.Wheel != 0f) s_wheel += input.Wheel;
    }

    /// <summary>0.10.0: steps to the next visible camera (rebindable key action).</summary>
    public static void CycleCamera(string from)
    {
        var all = Enum.GetValues<Cam>();
        int idx = (int)Current;
        for (int step = 1; step <= all.Length; step++)
        {
            var next = all[(idx + step) % all.Length];
            if (!Settings.Isometric && CamCore.Hideable(next)) continue;
            Pick(next, from);
            return;
        }
    }

    /// <summary>0.8.6: behind-the-PC pitch (degrees) used when Shift+K exits Bird's Eye View straight back to the normal camera.</summary>
    public const float BirdExitPitchDeg = 20f;

    /// <summary>0.8.6: Shift+K exits Bird's Eye straight back to normal camera oriented behind the PC; otherwise toggles the window.</summary>
    public static void OnShiftK()
    {
        if (Current == Cam.BirdsEye) { ExitBirdsEyeBehind("Shift+K"); return; }
        CamWindow.HotkeyToggle();
    }

    /// <summary>0.8.6: leaves Bird's Eye View straight to Off, tucks the window away if open, and places the strategy camera nicely behind
    /// where the followed/selected PC is facing (preserving the current zoom distance).</summary>
    public static void ExitBirdsEyeBehind(string from)
    {
        Pick(Cam.Off, from);
        if (CamWindow.Window is { IsOpen: true }) CamWindow.Window.Close();
        if (Host is not { } host || Access.ViewOf(host) is not { } view) { Counters.Add("bird.exit_no_view"); return; }
        var strat = view.Camera.Strategy;
        var pc = Followed(view, 0);
        if (pc is null && s_charId != CharacterId.None) pc = view.Snapshot?.Characters.FirstOrDefault(x => x.Id == s_charId);
        float? charYaw = pc is not null ? pc.Yaw : float.IsFinite(s_charYaw) ? s_charYaw : null;
        if (charYaw is not { } cy) { Counters.Add("bird.exit_no_char"); return; }
        float yaw = CamCore.ChaseYaw(cy, front: false);
        float pitch = BirdExitPitchDeg * CamCore.Deg;
        float dist = strat.Distance;
        var pivot = pc is not null ? new Vector2(pc.Position.X, pc.Position.Z) : strat.PivotXz;
        float? height = pc is not null ? pc.Position.Y : null;
        Access.PlaceStrategy(strat, pivot, yaw, pitch, dist, height);
        if (Access.Camera(host) is { } cam)
        {
            cam.Yaw = yaw;
            cam.Pitch = pitch;
            cam.Distance = dist * s_extraZoom;
            if (pc is not null) cam.Target = pc.Position;
        }
        Counters.Add("bird.exit_behind");
        Log.Line($"bird's eye: exited behind PC (yaw {yaw / CamCore.Deg:0} deg, pitch {BirdExitPitchDeg:0} deg, dist {dist * s_extraZoom:0}, {from})");
    }

    /// <summary>0.8.6: lets the mouse wheel zoom smoothly past Meitou's 2000 u boom cap (up to 6000 u = 600 m) for giant mounts and flight.
    /// Scrolling back in smoothly pulls extra zoom down to 1x before the rig zooms closer than 2000 u.</summary>
    static void StepExtraZoom(StrategyCamera strat, bool isFree)
    {
        float w = s_wheel;
        s_wheel = 0f;
        if (s_far)
        {
            if (isFree || Access.WasdViewOn()) { EndFar(isFree ? "Meitou's free camera" : "PZA's WASD Control has a view on", now: true); return; }
            if (!float.IsFinite(s_farBase)) s_farBase = strat.Distance;
            if (w != 0f && !Shots.Active)
            {
                if (FarCore.Wheel(s_farDist, w) is { } d) { s_farDist = d; Counters.Add("far.wheel"); }
                else { s_farBase = FarCore.RigMax; s_extraZoom = 1f; s_farDist = FarCore.RigMax; EndFar("wheeled back in"); }
            }
            HoldFarRig(strat);
            return;
        }
        if (float.IsFinite(s_farBase)) { HoldFarRig(strat); s_farBase = float.NaN; return; }
        if (isFree || Shots.Active || Access.WasdViewOn()) { s_extraZoom = 1f; return; }
        if (strat.Distance >= ExtraZoomAt && w < 0f)
        {
            s_extraZoom = Math.Clamp(s_extraZoom * MathF.Pow(1.2f, -w), 1f, MaxExtraZoom);
            Counters.Add("zoom.extra_out");
        }
        else if (s_extraZoom > 1.0001f && w > 0f)
        {
            s_extraZoom = Math.Clamp(s_extraZoom * MathF.Pow(1.2f, -w), 1f, MaxExtraZoom);
            if (s_extraZoom > 1.0001f && strat.Distance < 1999f)
                Access.PlaceStrategy(strat, strat.PivotXz, strat.Yaw, strat.Pitch, 2000f);
            Counters.Add("zoom.extra_in");
        }
        else if (strat.Distance < 1900f && s_extraZoom > 1.0001f)
        {
            s_extraZoom = 1f;
        }
    }

    // 0.12.0: Far zoom (FarCore): on / off, the ease, where the wheel is and what is shown of it, and the rig's own zoom from before the press
    static bool s_far;
    static float s_farT, s_farDist, s_farShown, s_farBase = float.NaN;
    public static bool FarOn => s_far;

    /// <summary>The rig keeps the zoom it had before the press (the wheel and the zoom keys belong to the far zoom meanwhile).</summary>
    static void HoldFarRig(StrategyCamera strat)
    {
        if (MathF.Abs(strat.Distance - s_farBase) > 0.5f) Access.PlaceStrategy(strat, strat.PivotXz, strat.Yaw, strat.Pitch, s_farBase);
    }

    /// <summary>All the way out, or back to the zoom before.</summary>
    public static void ToggleFar(string from)
    {
        if (s_far) { EndFar(from); Notice(Strings.T("msg.far.off")); return; }
        if (!PzaUi.InGame || Host is not { } host || Access.ViewOf(host) is not { } view) return;
        if (view.Camera.IsFree || Access.WasdViewOn())
        {
            Counters.Add("far.refused");
            Log.Line($"far zoom: not now ({(view.Camera.IsFree ? "Meitou's free camera flies" : "PZA's WASD Control has a view on")}) ({from})");
            Notice(Strings.T("msg.far.busy"));
            return;
        }
        if (Current is Cam.BirdsEye or Cam.Filmer or Cam.Cinematic) Pick(Cam.Off, "far zoom");   // both move by themselves
        s_far = true;
        s_farBase = float.NaN;   // taken from the rig at its next step
        s_farDist = s_farShown = FarCore.Target(Settings.FarZoomMetres);
        Counters.Add("far.on");
        Log.Line($"far zoom: out to {s_farDist / FarCore.Metre:0} m ({from})");
        Notice(Strings.T("msg.far.on"));
    }

    static void EndFar(string why, bool now = false)
    {
        if (now) s_farT = 0;
        if (!s_far) return;
        s_far = false;
        if (now) s_farBase = float.NaN;
        Counters.Add("far.off");
        Log.Line($"far zoom: back ({why}; was {s_farShown / FarCore.Metre:0} m)");
    }

    /// <summary>One frame of the ease; then the drawn camera's distance and tilt. Public for the offline check.</summary>
    public static void StepFar(float dt)
    {
        float was = s_farT;
        s_farT = FarCore.Step(s_farT, s_far, dt);
        s_farShown = FarCore.Follow(s_farShown, s_farDist, dt);
        if (was < 1 && s_farT >= 1) { Counters.Add("far.reached"); Log.Line($"far zoom: reached {s_farShown / FarCore.Metre:0} m"); }
    }
    static void ApplyFar(WorldCamera cam)
    {
        if (s_farT <= 0) return;
        (cam.Distance, cam.Pitch) = FarCore.Shape(cam.Distance, cam.Pitch, s_farShown, s_farT);
        Counters.Add("far.drawn");
    }

    /// <summary>The game's hotkey handler must not also run Put down (K) or Rescue (J) for our Shift chords.</summary>
    public static bool OwnsKey(Key key, bool shift) => shift && key is Key.K or Key.J;

    #endregion

    #region Drawn camera (GameHost.ApplyCamera postfix, GameLoop.PlaceSceneCameras postfix)

    /// <summary>The game copied the rig to the drawn camera: remember what it wrote (the stand-down check compares against it).</summary>
    public static void OnApplied(object host, CameraState s)
    {
        Host = host;
        s_applied = true;
        (s_appYaw, s_appPitch, s_appDist) = (s.Yaw, s.Pitch, s.Distance);
    }

    /// <summary>"Camera on at load", once per world (every save loaded, not only the session's first): <paramref name="ready"/> = in game
    /// with a player. A new world also drops the Low-angle undo, which belonged to the old one.</summary>
    public static void AtLoad(object session, bool ready)
    {
        if (!ReferenceEquals(session, s_startedFor)) { s_startedFor = session; s_started = false; s_lowUndo = null; EndFar("another world", now: true); }
        if (s_started || !ready) return;
        s_started = true;
        if (Settings.StartOn && Current == Cam.Off) Pick(Cam.Diorama, "Camera on at load");
    }

    /// <summary>0.8.0: called from KitCameraModifier.ModifyCamera (public ICameraModifier). Drives OnFrame and forwards scoped
    /// CinematicView / DoF / FOV overrides to Meitou's native CameraModifierContext.</summary>
    public static void OnCameraModifier(ref global::Meitou.Modding.CameraModifierContext ctx)
    {
        OnFrame();
        if (Host is not { } host || Access.Camera(host) is not { } cam) return;
        if (!float.IsNaN(s_ourFov) && cam.FieldOfView == s_ourFov)
            ctx.FieldOfViewOverride = s_ourFov;
        if ((Shots.Active || BattleCam.Active) && cam.FocusDistance is not null && cam.Aperture is not null)
        {
            ctx.CinematicView = true;
            ctx.FocusDistance = cam.FocusDistance;
            ctx.Aperture = cam.Aperture;
        }
    }

    /// <summary>0.8.0: Photo Mode lifecycle via public ICameraModifier.OnPhotoModeChanged.</summary>
    public static void OnPhotoModeChanged(bool active)
    {
        if (active)
        {
            bool shot = Shots.Active;
            if (shot) Shots.Stop("Photo Mode starts from the shot's view");
            BattleCam.Stop("Photo Mode");
            CinemaGrade.Clear("Photo Mode");
            s_ourFov = float.NaN;
            s_ourRoll = 0;
            Counters.Add(shot ? "photo.from_shot" : "photo.enter");
        }
    }

    /// <summary>Once a frame, after the follow camera and the other mods placed the drawn camera.</summary>
    public static void OnFrame()
    {
        long ts = Stopwatch.GetTimestamp();
        float dt = s_lastFrame == 0 ? 0 : (float)Math.Min(0.25, Stopwatch.GetElapsedTime(s_lastFrame, ts).TotalSeconds);
        s_lastFrame = ts;
        RunPending();
        bool applied = s_applied;
        s_applied = false;
        CheckJoined(Host);
        if (Host is not { } host || Access.Camera(host) is not { } cam || Access.ViewOf(host) is not { } view || view.Snapshot is not { } shown) return;

        AtLoad(view.Session, PzaUi.InGame && view.HasPlayer);

        Ground = view.Camera.GroundAt;
        ShotWatch.HostFrame(s_clock.Elapsed.TotalSeconds);
        SetPaused(view.Simulation.IsPaused);
        NpcRange = Access.NpcRange(host);
        string? why = Current == Cam.Off ? null : Why(cam, view, applied);
        StepFar(dt);
        SetStandDown(why);
        if (Current == Cam.Off || why is not null)
        {
            // HandBack only writes s_gameFov back when cam.FieldOfView is still s_ourFov (never over a view mod's lens),
            // and clears our roll: without this, a telephoto camera (e.g. PixelIsometric 15 deg) left its lens on the camera
            // during WASD's settle frame, poisoning WASD's saved game lens and our BaseFov on return.
            HandBack(cam, quiet: Shots.Active);
            if (Current == Cam.Off && (s_extraZoom > 1.0001f || s_farT > 0) && Why(cam, view, applied) is null)
            {
                cam.Distance *= s_extraZoom;
                ApplyFar(cam);
            }
            s_pitch = float.NaN;
            s_kv = KeepView.State.Home;
            (s_kvShownExtra, s_kvShownZoom) = (0, 1);
            Publish(cam, cam.Target, Current == Cam.Off ? "Off" : "stood down");
            s_bird.Ready = false;   // 0.7.0: after a stand-down Bird's Eye starts again from the camera as it is
            BirdYaw = float.NaN;
            s_film.Ready = false;
        }
        else if (Effective == Cam.BirdsEye) DrawBird(cam, shown, dt);
        else if (Effective == Cam.Filmer) DrawFilmer(cam, shown, dt);
        else
        {
            if (Current == Cam.Cinematic) Cinematic(dt);
            Draw(cam, dt);
        }
        // 0.5.0: a called shot draws over the player's camera (also while it is Off, or stood down for WASD Control's view: the shot was
        // asked for, and it eases back onto whatever that camera draws). Never on the title screen or in Meitou's free camera.
        CamExit.Pad();   // 0.8.3: a controller leaves a shot (also forgets what it held once the shot is over)
        if (Shots.Active)
        {
            if (!PzaUi.InGame) Shots.Stop("the title screen");
            else if (view.Camera.IsFree) Shots.Stop("Meitou's free camera");
            else Shots.Apply(cam, view.Session, dt, applied, shown.Characters, shown.Projectiles, view.Camera.GroundAt, Sight(view), Paused);
        }
        else if (Settings.BattleCam)
        {
            if (!PzaUi.InGame || view.Camera.IsFree) BattleCam.Stop(!PzaUi.InGame ? "the title screen" : "Meitou's free camera");
            else BattleCam.Apply(cam, dt, applied, shown.Characters, view.Camera.GroundAt, Sight(view), Paused);
        }
        CinemaGrade.Update(dt, PzaUi.InGame, Paused, shown.Projectiles);
    }

    /// <summary>The pause, with a line when it starts or ends while something of ours moves on its own (Cinematic, Turntable, a shot).</summary>
    public static void SetPaused(bool paused)
    {
        if (paused == Paused) return;
        Paused = paused;
        if (Effective is Cam.Turntable or Cam.BirdsEye or Cam.Filmer || Current == Cam.Cinematic || Shots.Active)
        {
            Counters.Add(paused ? "pause.hold" : "pause.resume");
            Log.Line(paused ? "game paused: Cinematic, Turntable and the shots' timers hold" : "game resumed: Cinematic, Turntable and the shots' timers go on");
        }
    }

    /// <summary>0.5.0: the game's own test of a line (the navmesh's walls, rocks and buildings: World.Walkability.LineOfSight), for the shots'
    /// angle picker; the ground is sampled by the picker itself. Null when the world has none.</summary>
    static Func<Vector3, Vector3, bool>? Sight(View view)
    {
        try
        {
            var walk = view.Walkability;
            return walk is null ? null : (a, b) => walk.LineOfSight(a, b);
        }
        catch (Exception e) { Log.Exception("World.Walkability", e); return null; }
    }

    /// <summary>0.6.1: a view mod owns the lens now: what we wrote is simply forgotten (no hand-back over its lens).</summary>
    static void ForgetLens()
    {
        if (float.IsNaN(s_ourFov)) return;
        s_ourFov = float.NaN;
        s_ourRoll = 0;
        Counters.Add("lens.left_to_view_mod");
    }

    /// <summary>Legacy helper kept for offline checks; runtime Photo Mode handover now uses ICameraModifier.OnPhotoModeChanged.</summary>
    public static (bool Ours, float GameFov) BeforePhoto()
    {
        bool shot = Shots.Active;
        if (shot) Shots.Stop("Photo Mode starts from the shot's view");
        bool ours = !float.IsNaN(s_ourFov) && !float.IsNaN(s_gameFov) && Host is { } h && Access.Camera(h) is { } cam && cam.FieldOfView == s_ourFov;
        Counters.Add(shot ? "photo.from_shot" : "photo.enter");
        return (ours, s_gameFov);
    }

    /// <summary>0.5.0: a shot wrote its lens over the player's. The player's lens is remembered as the game's, and ours is the shot's, so the
    /// next frame neither takes the shot's lens for the game's nor leaves it on after the shot (HandBack puts it back).</summary>
    public static void NoteShotLens(float baseFov, float fov)
    {
        if (float.IsNaN(s_ourFov) || float.IsNaN(s_gameFov)) s_gameFov = baseFov;
        s_ourFov = fov;
    }

    /// <summary>Why it must not draw this frame, or null.</summary>
    static string? Why(WorldCamera cam, View view, bool applied)
    {
        if (!PzaUi.InGame) return "the title screen";
        if (!applied) return "the cinema or a scene holds the camera";
        if (view.Camera.IsFree) return "Meitou's free camera flies";
        if (Access.WasdViewOn()) return "PZA's WASD Control has a view on";
        if (CamCore.Turned(cam.Yaw, cam.Pitch, cam.Distance, s_appYaw, s_appPitch, s_appDist))
            return "another camera turned the view (photo mode, a squad flight or another mod)";
        return null;
    }

    static void SetStandDown(string? why)
    {
        if (why == StandDown) return;
        if (why is not null) { Counters.Add("stand_down"); Log.Line("stands down: " + why); }
        else if (StandDown is not null) Log.Line("draws again (" + StandDown + " is over)");
        StandDown = why;
    }

    /// <summary>Writes this frame's camera: the tilt eased to the camera's, the lens, the long lens's distance, Off-centre, Dutch.</summary>
    public static void Draw(WorldCamera cam, float dt)
    {
        var eff = Effective;
        // the game's lens: whatever is there unless it is still the one we wrote last frame (the game's own change is kept)
        if (float.IsNaN(s_ourFov) || cam.FieldOfView != s_ourFov) s_gameFov = cam.FieldOfView;
        float baseFov = BaseFov;   // 0.4.0: the plugin's Fov (a lens for the cameras without their own), else the game's

        if (float.IsNaN(s_pitch)) s_pitch = cam.Pitch;
        if (CamCore.Tilt(eff, Settings) is { } tilt)
        {   // 0.4.0: TiltRange (the plugin's, Diorama and Diorama Low): the player's own tilt kept within the camera's tilt +- range
            float want = CamCore.Pitch(tilt);
            if (eff is Cam.Diorama or Cam.DioramaLow) want = CamCore.TiltWithin(cam.Pitch, want, Settings.TiltRange);
            s_pitch = CamCore.Ease(s_pitch, want, Settings.TiltEase, dt);
        }
        else s_pitch = cam.Pitch;

        float fov = CamCore.Fov(eff, Settings, baseFov, Settings.WideLens);
        float baseDist = cam.Distance * s_extraZoom;
        float zoom = eff == Cam.HipLevel ? MathF.Min(baseDist, (float)Settings.HipZoomMax) : baseDist;
        fov = GuardLens(eff, ref zoom, fov, baseFov);
        float distance = zoom * CamCore.DistanceFactor(eff, baseFov, fov);
        var point = cam.Target;
        var target = Settings.OffCentre ? point + CamCore.OffCentre(cam.Yaw, zoom, Settings.ShiftLeftPct) : point;

        var (extra, zoomK) = KeepInView(point, cam.Yaw, s_pitch, distance, dt);
        float pitch = (float)Math.Min(s_pitch + extra, CamCore.MaxPitchDeg * CamCore.Deg);

        cam.Target = target;
        cam.Pitch = pitch;
        cam.Distance = (float)(distance * zoomK);
        ApplyFar(cam);
        cam.FieldOfView = fov;
        s_ourFov = fov;
        s_ourRoll = Settings.Dutch ? (float)Math.Clamp(Settings.DutchDeg, -45, 45) * CamCore.Deg : 0;
        cam.Roll = s_ourRoll;
        Counters.Add("drawn." + eff);
        Publish(cam, point, eff.ToString());
    }

    /// <summary>The character draw distance (GameHost.NpcRange), read each frame; null = unknown (the guard stays off). The offline check sets it.</summary>
    public static float? NpcRange;
    static int s_breathing = -1;
    static long s_capCount;

    /// <summary>The lens the cameras without their own use: the plugin's Fov setting when set, else the game's (50 before the first frame).</summary>
    public static float BaseFov => Settings.Fov >= 1 ? (float)Math.Clamp(Settings.Fov, 10, 120) * CamCore.Deg : float.IsNaN(s_gameFov) ? 50 * CamCore.Deg : s_gameFov;

    /// <summary>0.4.0, the plugin's NpcRangeGuard (v0.15.0) and LensBreathe (v0.21.0): a long-lens camera's eye kept within 97% of the character
    /// draw distance. Breathe on: past it the eye stays there and the lens widens, so the zoom keeps working; off: the zoom stops there. Returns
    /// the lens to draw; <paramref name="zoom"/> is capped. Falsifier in the log: while widened, the planned eye distance equals the limit.</summary>
    public static float GuardLens(Cam eff, ref float zoom, float fov, float f0)
    {
        if (!CamCore.LongLens(eff) || !Settings.NpcRangeGuard || NpcRange is not { } r || !(r > 100)) return fov;
        double limit = CamCore.NpcRangeShare * r;
        float lens = fov;
        if (Settings.LensBreathe)
        {
            fov = CamCore.BreatheLens(zoom, lens, f0, limit);
            int on = fov > lens + 1e-4f ? 1 : 0;
            if (on != s_breathing)
            {
                if (on == 1) Log.Line($"long lens widened on {eff}: zoom {zoom:0} would put the camera at {CamCore.LensDistance(zoom, lens, f0):0}, past the character draw distance {r:0}; camera held at {limit:0}, lens {lens / CamCore.Deg:0.#} -> {fov / CamCore.Deg:0.#} degrees (planned distance {CamCore.LensDistance(zoom, fov, f0):0})");
                else if (s_breathing == 1) Log.Line($"long lens back to {lens / CamCore.Deg:0.#} degrees on {eff} (zoom {zoom:0}, the camera inside the draw distance)");
                s_breathing = on;
            }
            if (on == 1) Counters.Add("lens.widened");
        }
        double cap = CamCore.ZoomCap(limit, fov, f0);
        if (cap > 1 && zoom > cap)
        {
            if (s_capCount++ % 600 == 0) Log.Line($"zoom {zoom:0} capped to {cap:0} on {eff}: the game draws characters only within {r:0} of the camera");
            Counters.Add("lens.zoom_capped");
            zoom = (float)cap;
        }
        return fov;
    }

    /// <summary>Keep in view (the plugin's v0.17.0 / v0.17.2): decides 15 times a second against the ground (<see cref="Ground"/>), and the shown
    /// tilt and zoom ease toward the decision every frame (no 3-degree steps). Returns the extra tilt (radians, + down) and the distance factor.</summary>
    public static (double Extra, double ZoomK) KeepInView(Vector3 point, float yaw, float pitch, float distance, float dt)
    {
        var p = new KeepView.Params(MaxExtra: Math.Clamp(Settings.KeepInViewMaxTilt, 5, 60) * CamCore.Deg);
        if (!Settings.KeepInView || Ground is null) KeepView.Release(ref s_kv, dt, p);
        else if ((s_kvClock += dt) >= 1.0 / 15)
        {
            double step = s_kvClock;
            s_kvClock = 0;
            var eye = KeepView.Eye(point, yaw, pitch + s_kv.Extra, distance * s_kv.ZoomK);
            bool blocked = KeepView.Blocked(point, eye, Ground, p, out double worst);
            var back = s_kv;   // one step back toward the player's own camera: zoom first, then tilt
            if (back.ZoomK < 1) back.ZoomK = Math.Min(1, back.ZoomK + p.ZoomRate * 0.5 * step);
            else back.Extra = Math.Max(0, back.Extra - p.ReturnRate * step);
            bool backClear = !KeepView.Blocked(point, KeepView.Eye(point, yaw, pitch + back.Extra, distance * back.ZoomK), Ground, p, out _);
            KeepView.Step(ref s_kv, blocked, backClear, step, p, pitch);
            if (blocked && !s_kvSaid) { s_kvSaid = true; Counters.Add("keepview.blocked"); Log.Line($"keep in view: the ground hides the character ({worst:0.0} units over the line): tilting up, then coming in"); }
            if (!s_kv.Engaged && s_kvSaid) { s_kvSaid = false; Counters.Add("keepview.clear"); Log.Line("keep in view: clear again, back to the camera's own view"); }
            if (s_kv.Engaged) Counters.Add("keepview.working");
        }
        double k = Math.Min(1, 6 * Math.Max(0, dt));
        s_kvShownExtra += (s_kv.Extra - s_kvShownExtra) * k;
        s_kvShownZoom += (s_kv.ZoomK - s_kvShownZoom) * k;
        return (s_kvShownExtra, s_kvShownZoom);
    }

    /// <summary>Puts the game's lens and roll back when they are still ours (once, after a stand-down or Off).</summary>
    public static void HandBack(WorldCamera cam, bool quiet = false)
    {
        if (float.IsNaN(s_ourFov)) return;
        if (cam.FieldOfView == s_ourFov && !float.IsNaN(s_gameFov)) cam.FieldOfView = s_gameFov;
        else Counters.Add("handback.lens_changed_elsewhere");
        if (s_ourRoll != 0 && cam.Roll == s_ourRoll) cam.Roll = 0;
        if (!quiet) Log.Line($"lens handed back: {cam.FieldOfView / CamCore.Deg:0.#} degrees");
        s_ourFov = float.NaN;
        s_ourRoll = 0;
        Counters.Add(quiet ? "handback.under_shot" : "handback");
    }

    static void Publish(WorldCamera cam, Vector3 point, string camera)
    {
        CameraFocus.Point = point;
        CameraFocus.Eye = cam.Eye;
        CameraFocus.Distance = Vector3.Distance(point, CameraFocus.Eye);
        CameraFocus.FieldOfView = cam.FieldOfView;
        CameraFocus.Camera = camera;
        CameraFocus.Frame++;
    }

    #region Filmer (0.13.0)

    static FilmerState s_film;
    static readonly Random s_filmRng = new();
    static Vector3 s_filmAt, s_filmVelocity;
    static CharacterId s_filmId;
    static long s_filmTick;

    /// <summary>Mods that say what their riders do (CameraApi.Rider), by caller.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Func<CharacterId, float[]?>> Riders = new();

    /// <summary>The rider as their mod draws them this frame, or null: on foot.</summary>
    static FilmSubject? Rider(CharacterId id)
    {
        foreach (var (caller, ask) in Riders)
        {
            try
            {
                if (FilmerCore.Read(ask(id)) is { } s) return s;
            }
            catch (Exception e) { Riders.TryRemove(caller, out _); Log.Exception("CameraApi.Rider of " + caller, e); }
        }
        return null;
    }

    /// <summary>Filmer, each frame (FilmerCore): along with the character the camera follows. The game's zoom sets how close.</summary>
    static void DrawFilmer(WorldCamera cam, WorldSnapshot shown, float dt)
    {
        if (float.IsNaN(s_ourFov) || cam.FieldOfView != s_ourFov) s_gameFov = cam.FieldOfView;
        var me = shown.Characters.FirstOrDefault(x => x.Id == s_charId);
        var id = me?.Id ?? CharacterId.None;
        // the game's own time: a paused game that is stepped tick by tick (frame-by-frame filming) moves the filmer with it
        long tick = shown.Tick, by = tick - s_filmTick;
        s_filmTick = tick;
        float step = !Paused ? dt : by is > 0 and < 30 ? by / 30f : 0;
        FilmSubject subject;
        if (me is not null && Rider(id) is { } rider) subject = rider;
        else
        {   // on foot the game says where they are thirty times a second: evened out here
            var at = me?.Position ?? cam.Target;
            if (id != s_filmId || Vector3.Distance(at, s_filmAt) > FilmerCore.Jump) (s_filmAt, s_filmVelocity) = (at, Vector3.Zero);
            if (step > 0)
            {
                var was = s_filmAt;
                s_filmAt += (at - s_filmAt) * (1 - MathF.Exp(-12 * step));
                s_filmVelocity += ((s_filmAt - was) / step - s_filmVelocity) * (1 - MathF.Exp(-8 * step));
            }
            subject = new(s_filmAt, s_filmVelocity, me?.Down == true ? FilmAct.Down : FilmAct.Ride, s_film.Landings, 0, false, false);
        }
        if (subject.Rides) (s_filmAt, s_filmVelocity) = (subject.At, subject.Velocity);
        s_filmId = id;
        float zoom = (float)Math.Clamp(BirdCore.ZoomShare(cam.Distance), .5, 3);
        if (!s_film.Ready) { s_film = FilmerCore.Start(cam.Eye, subject, me?.Yaw ?? cam.Yaw + MathF.PI, BaseFov, Ground, s_filmRng); Log.Line($"filmer: starts ({(subject.Rides ? "a rider" : "on foot")})"); }
        else if (FilmerCore.Step(ref s_film, subject, step, zoom, BaseFov, me?.Yaw, Ground, Settings.FilmerSpots, s_filmRng) is { } said)
        {
            Counters.Add("filmer." + said);
            Log.Line(FormattableString.Invariant($"filmer: {said} ({subject.Velocity.Length() / 10:0.0} m/s, {Vector3.Distance(s_film.Eye, subject.At) / 10:0.0} m off)"));
        }
        var (eye, look) = FilmerCore.Drawn(s_film);
        var (yaw, pitch, distance) = BirdCore.Pose(eye, look, CamCore.MaxPitchDeg * CamCore.Deg);
        (cam.Target, cam.Yaw, cam.Pitch, cam.Distance) = (look, yaw, pitch, distance);
        float fov = Settings.WideLens ? CamCore.WideFov(s_film.Fov, Settings.WideZoom) : s_film.Fov;
        cam.FieldOfView = s_ourFov = fov;
        s_ourRoll = Settings.Dutch ? (float)Math.Clamp(Settings.DutchDeg, -45, 45) * CamCore.Deg : 0;
        cam.Roll = s_ourRoll;
        BirdYaw = subject.Rides ? float.NaN : yaw;        // a rider may be steered by the way the player's own camera looks: that stays theirs
        Counters.Add("drawn.Filmer");
        Publish(cam, subject.At, "Filmer");
    }

    #endregion

    #region Bird's Eye (0.7.0)

    /// <summary>The camera bird (BirdCore) and its own random numbers (only Bird's Eye draws from them).</summary>
    static BirdState s_bird;
    static readonly Random s_birdRng = new();

    /// <summary>0.7.1: the zoom share the bird flies at (eased toward the game's zoom; NaN = not yet), and the yaw it drew last (NaN = Bird's
    /// Eye is not drawing). The strategy rig is turned to that yaw (YawTurn), so camera-relative walking (Meitou's keys, PZA's WASD &
    /// Controller Support, which steers by the rig's yaw) goes the way the picture looks.</summary>
    static double s_birdShare = double.NaN;
    public static float BirdYaw = float.NaN;

    /// <summary>Bird's Eye, each frame: the bird flies round the character the camera follows (the original's bird steering, scaled to the
    /// scene, BirdCore), the look stays on that character; while the game is paused the bird holds still. The ground hiding the character
    /// makes it climb and come in (Keep in view's own line test).</summary>
    static void DrawBird(WorldCamera cam, WorldSnapshot shown, float dt)
    {
        if (float.IsNaN(s_ourFov) || cam.FieldOfView != s_ourFov) s_gameFov = cam.FieldOfView;
        var chars = shown.Characters;
        var me = chars.FirstOrDefault(x => x.Id == s_charId);
        var subject = me?.Position ?? cam.Target;
        Vector3? mate = Mate(chars, me);
        // 0.8.6: when the subject is high above terrain (riding Stobe or flying), orbit at the subject's altitude instead of hugging the desert floor
        Func<float, float, float>? birdGround = Ground is { } g
            ? (x, z) => { float gy = g(x, z); return float.IsFinite(gy) ? MathF.Max(gy, subject.Y) : subject.Y; }
            : null;

        var preset = BirdZoom(cam.Distance, dt, subject, birdGround);   // 0.7.1: read before the bird's distance is written over the rig's zoom
        if (!s_bird.Ready) { s_bird = BirdCore.Start(cam.Eye, subject, birdGround, preset, s_birdRng); Log.Line("bird's eye: the bird takes off from your camera"); }
        double step = Paused ? 0 : dt;
        bool blocked = Settings.KeepInView && KeepView.Blocked(s_bird.Look, s_bird.Pos, Ground, new KeepView.Params(MaxExtra: Math.Clamp(Settings.KeepInViewMaxTilt, 5, 60) * CamCore.Deg), out _);
        if (BirdCore.Step(ref s_bird, step, subject, mate, birdGround, blocked, preset, s_birdRng) is { } said) BirdSaid(said);
        s_bird.Look = BirdCore.LookStep(s_bird.Look, s_bird.Pos, subject, step, preset);
        if (blocked) Counters.Add("bird.blocked");
        if (me is null) Counters.Add("bird.no_character");

        var (yaw, pitch, distance) = BirdCore.Pose(s_bird.Pos, s_bird.Look, CamCore.MaxPitchDeg * CamCore.Deg);
        float fov = CamCore.Fov(Cam.BirdsEye, Settings, BaseFov, Settings.WideLens);
        cam.Target = s_bird.Look;
        cam.Yaw = yaw;
        cam.Pitch = pitch;
        cam.Distance = distance;
        cam.FieldOfView = fov;
        s_ourFov = fov;
        s_ourRoll = Settings.Dutch ? (float)Math.Clamp(Settings.DutchDeg, -45, 45) * CamCore.Deg : 0;
        cam.Roll = s_ourRoll;
        BirdYaw = yaw;
        Counters.Add("drawn.BirdsEye");
        Publish(cam, subject, "BirdsEye");
    }

    /// <summary>0.7.1: the mouse wheel zooms Bird's Eye. The game's zoom (the rig's boom, <paramref name="zoom"/>) sets how wide and high the
    /// bird flies (BirdCore.ZoomShare: 0.3x to 3x the preset); the share eases over about a quarter second and the bird's circle grows or
    /// shrinks with it, so a wheel notch never jerks the view. The game keeps the zoom, so it is remembered as Meitou's own.</summary>
    static BirdPreset BirdZoom(float zoom, float dt, Vector3 subject, Func<float, float, float>? birdGround)
    {
        double want = BirdCore.ZoomShare(zoom);
        double was = s_birdShare;
        s_birdShare = double.IsNaN(was) ? want : was + (want - was) * Math.Min(1, 4 * Math.Max(0, dt));
        float wasExtra = s_birdExtra;
        s_birdExtra = wasExtra + (s_extraZoom - wasExtra) * Math.Min(1f, 4f * Math.Max(0f, dt));
        if (!double.IsNaN(was))
        {
            double ratio = (s_birdShare * s_birdExtra) / Math.Max(1e-9, was * wasExtra);
            if (Math.Abs(ratio - 1.0) > 1e-6)
            {
                BirdCore.Rescale(ref s_bird, ratio, subject, birdGround);
                Counters.Add("bird.zoom");
            }
        }
        var p = BirdCore.Scaled(BirdPreset.Default with { WalkHold = Settings.BirdWalkHold }, s_birdShare);
        if (s_birdExtra <= 1.0001f) return p;
        double e = s_birdExtra;
        return p with
        {
            LeashMin = p.LeashMin * e,
            LeashMax = p.LeashMax * e,
            CeilMin = p.CeilMin * e,
            CeilMax = p.CeilMax * e,
            MaxSpeed = p.MaxSpeed * e,
            Cruise = Math.Min(p.MaxSpeed * e, p.Cruise * Math.Sqrt(e)),
        };
    }

    /// <summary>Another of the player's characters near the subject (the nearest within the leash), for the bird's swing past a mate.</summary>
    static Vector3? Mate(IReadOnlyList<CharacterSnapshot> chars, CharacterSnapshot? me)
    {
        if (me is null) return null;
        Vector3? best = null;
        float bd = (float)(BirdPreset.Default.LeashMax * BirdPreset.Default.LeashMax);
        foreach (var c in chars)
        {
            if (!c.IsPlayer || c.Id == me.Id) continue;
            float d = Vector3.DistanceSquared(c.Position, me.Position);
            if (d < bd) { bd = d; best = c.Position; }
        }
        return best;
    }

    /// <summary>One line and one counter per mode change (a rule that fires logs; changes come seconds apart).</summary>
    static void BirdSaid(string said)
    {
        Counters.Add("bird.mode." + s_bird.Mode);
        Log.Line($"bird's eye: {said} (radius {s_bird.Radius:0}, {(s_bird.Spin > 0 ? "left" : "right")} turn, height share {s_bird.HeightShare:0.00})");
    }

    #endregion

    static void Cinematic(float dt)
    {
        if (Paused) { Counters.Add("cinematic.paused"); return; }   // the camera playing now holds until the game runs again
        s_cineLeft -= dt;
        if (s_cineLeft > 0) return;
        s_cine = CamCore.NextInPlaylist(s_cine, Settings.CinematicHipLevel, Settings.Isometric);
        s_cineLeft = Math.Max(1, Settings.CinematicSeconds);
        Counters.Add("cinematic.next");
        Log.Line("Cinematic: " + s_cine);
        if (Settings.CinematicPopups) Notice(Strings.TF("msg.cine", Strings.CamName(s_cine)));
    }

    #endregion

    #region Rig yaw (StrategyCamera.Update postfix)

    /// <summary>One strategy camera tick: the turning and settling cameras turn the rig. Only the game session's rig.</summary>
    public static void OnStrategyUpdate(StrategyCamera strat, float dt, ActionState a)
    {
        if (Host is not { } host || Access.ViewOf(host) is not { } view || !ReferenceEquals(view.Camera.Strategy, strat)) return;
        StepExtraZoom(strat, view.Camera.IsFree);
        double now = s_clock.Elapsed.TotalSeconds;
        if (a.Held(InputAction.RotateLeft) || a.Held(InputAction.RotateRight) || (a.Held(InputAction.Orbit) && a.MouseDelta != Vector2.Zero))
            s_userTurn = now;
        var c = Followed(view, dt);
        s_charYaw = c?.Yaw ?? float.NaN;
        if (Current == Cam.Off || StandDown is not null || view.Camera.IsFree) return;

        float turn = YawTurn(Effective, strat.Yaw, dt, now - s_userTurn, c?.Yaw, s_charSpeed);
        if (MathF.Abs(turn) >= 1e-6f)
        {
            strat.Rotate(turn);
            Counters.Add("turn." + Effective);
        }
        PinZoom(strat);
        BandZoom(strat);
    }

    /// <summary>0.4.0: the plugin's ZoomMin / ZoomMax while a PZA camera is on, and NpcRangeGuard without LensBreathe (the zoom itself capped at the
    /// draw distance, as the plugin did). On the rig, so the wheel feels the end.</summary>
    public static void BandZoom(StrategyCamera strat)
    {
        if (Current == Cam.Off || s_far) return;
        float d = strat.Distance, want = d;
        if (Settings.ZoomMin > 0 && want < Settings.ZoomMin) want = (float)Settings.ZoomMin;
        if (Settings.ZoomMax > 0 && want > Settings.ZoomMax) want = (float)Settings.ZoomMax;
        var eff = Effective;
        if (CamCore.LongLens(eff) && Settings.NpcRangeGuard && !Settings.LensBreathe && NpcRange is { } r && r > 100)
        {
            float f0 = BaseFov;
            double cap = CamCore.ZoomCap(CamCore.NpcRangeShare * r, CamCore.Fov(eff, Settings, f0, false), f0);
            if (cap > 1 && want > cap) want = (float)cap;
        }
        if (MathF.Abs(want - d) <= 1e-3f) return;
        if (!Access.PlaceStrategy(strat, strat.PivotXz, strat.Yaw, strat.Pitch, want)) return;
        Counters.Add("zoom.band");
    }

    /// <summary>Zoom stops (the plugin's v0.15.0): the boom pinned to the camera's current stop; a wheel notch that moves it past the tolerance
    /// steps one stop that way. In Cinematic, the plugin's Cinematic zoom lock (v0.16.0, 0.4.0 here): each camera sits at its Mid stop and the
    /// wheel can't change it; without the lock the zoom is free there.</summary>
    public static void PinZoom(StrategyCamera strat)
    {
        if (s_far) return;   // 0.12.0
        var eff = Effective;
        if (Current == Cam.Cinematic)
        {
            if (!Settings.CinematicZoomLock || !ZoomStops.Has(eff)) return;
            float mid = (float)StopsFor(eff)[1];
            if (MathF.Abs(strat.Distance - mid) <= 1e-3f) return;
            if (!Access.PlaceStrategy(strat, strat.PivotXz, strat.Yaw, strat.Pitch, mid)) return;
            Counters.Add("cinematic.zoom_locked");
            return;
        }
        if (!Settings.ZoomStops || !ZoomStops.Has(eff)) return;
        var stops = StopsFor(eff);
        int was = s_zsIdx[(int)eff], idx = ZoomStops.Step(stops, was, strat.Distance);
        s_zsIdx[(int)eff] = idx;
        if (idx != was && was >= 0) { Counters.Add("stops.step"); Log.Line($"zoom stop {eff}: {(idx > was ? "out" : "in")} to {(new[] { "near", "mid", "far" })[idx]} ({stops[idx]:0})"); }
        if (MathF.Abs(strat.Distance - (float)stops[idx]) > 1e-3f)
        {
            Access.PlaceStrategy(strat, strat.PivotXz, strat.Yaw, strat.Pitch, (float)stops[idx]);
            Counters.Add("stops.pinned");
        }
    }

    /// <summary>The rig's turn this tick for a camera (radians, positive = left). <paramref name="charYaw"/> null = no character followed.
    /// Public for the offline check.</summary>
    public static float YawTurn(Cam eff, float yaw, float dt, double sinceUserTurn, float? charYaw, float charSpeed)
    {
        var s = Settings;
        switch (eff)
        {
            case Cam.Isometric or Cam.PixelIsometric when sinceUserTurn >= s.YawSettle:
                return CamCore.EaseTurn(yaw, CamCore.Settle(yaw, s.IsoYawStep, s.IsoYawOffset), 6, dt);
            case Cam.Diorama or Cam.DioramaLow when s.YawStep > 0 && sinceUserTurn >= s.YawSettle:
                return CamCore.EaseTurn(yaw, CamCore.Settle(yaw, s.YawStep, 0), 6, dt);
            case Cam.SideView when sinceUserTurn >= s.YawSettle:
                return CamCore.EaseTurn(yaw, CamCore.Settle(yaw, s.SideYawStep, SideOffsetDeg), 6, dt);
            case Cam.Turntable when sinceUserTurn >= s.TurntablePause && !Paused:
                return (float)((Current == Cam.Cinematic ? s.CinematicTurntableSpeed : s.TurntableSpeed) * CamCore.Deg * dt);
            case Cam.Chase when charYaw is { } cy && charSpeed >= s.ChaseMinSpeed && sinceUserTurn >= s.ChasePause:
                return CamCore.EaseTurn(yaw, CamCore.ChaseYaw(cy, s.ChaseFront), s.ChaseEase, dt);
            case Cam.HipLevel when charYaw is { } hy && sinceUserTurn >= s.ChasePause:
                return CamCore.EaseTurn(yaw, CamCore.HipYaw(hy, s.HipAngle), s.HipEase, dt);
            case Cam.Profile when charYaw is { } py && sinceUserTurn >= s.ChasePause:
                return CamCore.EaseTurn(yaw, CamCore.ProfileYaw(py, yaw, (int)Math.Round(s.ProfileSide)), s.ProfileEase, dt);
            case Cam.BirdsEye or Cam.Filmer when float.IsFinite(BirdYaw):   // 0.7.1: the rig faces the way the bird looks (walking keys follow the picture)
                return CamCore.EaseTurn(yaw, BirdYaw, 0, dt);
        }
        return 0;
    }

    /// <summary>The character the camera follows (F), else the first selected; its speed from the last tick (units per second).</summary>
    static CharacterSnapshot? Followed(View view, float dt)
    {
        CharacterId? id = PzaUi.Player is { } p ? Access.Follow(p) : null;
        if (id is null && PzaUi.SelectedCharacters() is { Count: > 0 } sel) id = sel[0];
        if (id is not { } want || view.Snapshot?.Characters.FirstOrDefault(x => x.Id == want) is not { } c)
        {
            if (CamCore.FollowsCharacter(Effective)) Counters.Add("no_character");
            s_charId = CharacterId.None;
            s_charSpeed = 0;
            return null;
        }
        if (c.Id == s_charId && dt > 0) s_charSpeed = Vector3.Distance(c.Position with { Y = 0 }, s_charPos with { Y = 0 }) / dt;
        else s_charSpeed = 0;
        (s_charId, s_charPos) = (c.Id, c.Position);
        return c;
    }

    #endregion

    /// <summary>The F10 debug row: the next camera (the plugin's CycleHotkey).</summary>
    public static string DebugNext()
    {
        var next = (Cam)(((int)Current + 1) % Enum.GetValues<Cam>().Length);
        Queue(() => Pick(next, "F10"), "F10");
        return "Camera: " + next;
    }
}

/// <summary>The SETTINGS tab's rows: the plugin's settings column (v0.9.0), in its order.</summary>
public static class Rows
{
    public readonly record struct Row(string Key, double Step, double Min, double Max);

    public static readonly Row[] All =
    [
        new(nameof(CamSettings.ShiftLeftPct), 5, -40, 40),
        new(nameof(CamSettings.Tilt), 5, 10, 85),
        new(nameof(CamSettings.LowTilt), 5, -10, 85),
        new(nameof(CamSettings.IsoFov), 1, 4, 40),
        new(nameof(CamSettings.HipAngle), 15, -180, 180),
        new(nameof(CamSettings.TurntableSpeed), 3, -90, 90),
        new(nameof(CamSettings.CinematicSeconds), 1, 2, 60),
        new(nameof(CamSettings.DutchDeg), 1, -30, 30),
        new(nameof(CamSettings.WideZoom), 0.05, 0.25, 1),
        new(nameof(CamSettings.ProfileSide), 1, -1, 1),
    ];

    /// <summary>0.3.0: the VIEW tab's rows (the settle steps that make the camera end on 45-degree steps, and Keep in view's tilt).</summary>
    public static readonly Row[] View =
    [
        new(nameof(CamSettings.YawStep), 15, 0, 180),
        new(nameof(CamSettings.IsoYawStep), 15, 0, 180),
        new(nameof(CamSettings.KeepInViewMaxTilt), 5, 5, 60),
    ];

    /// <summary>0.5.0: the SHOTS tab's rows (the time each phase asks of PZA's SlowMo, and the lengths).</summary>
    public static readonly Row[] Shots =
    [
        new(nameof(CamSettings.ShotPickSpeed), 0.05, 0.05, 1),
        new(nameof(CamSettings.ShotSpeed), 0.05, 0.05, 1),
        new(nameof(CamSettings.ShotBetweenSpeed), 0.05, 0.05, 1),
        new(nameof(CamSettings.ShotImpactSpeed), 0.05, 0.05, 1),
        new(nameof(CamSettings.ShotSeconds), 0.1, 0.2, 10),
        new(nameof(CamSettings.ShotImpactSeconds), 0.25, 0.25, 5),
        new(nameof(CamSettings.KillCamPush), 5, 0, 80),      // 0.6.1
        new(nameof(CamSettings.KillCamEase), 0.1, 0.5, 3),   // 0.6.1
        new(nameof(CamSettings.ShotReturnSeconds), 0.1, 0, 3),
        new(nameof(CamSettings.ShotAperture), 0.1, 0.7, 16),   // 0.6.0
    ];

    public static Row Find(string key) => All.Concat(View).Concat(Shots).First(r => r.Key == key);
}
