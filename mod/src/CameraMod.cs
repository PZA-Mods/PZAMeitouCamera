// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// The code mod's entry (meitou.json "entry"). Patches are applied inside Initialize, before the game's JIT warm-up (MeitouClient docs/modding.md
// "Harmony"). Anything missing -> the mod stays off with a line saying why; the game goes on.
using System.Reflection;
using Meitou.Game.Host.Input;
using Meitou.Localisation;
using Meitou.Modding;
using Meitou.Simulation;

namespace PZA.Camera.Meitou;

public sealed class CameraMod : IMod
{
    public void Initialize(ModContext context)
    {
        Log.Sink = context.Log;
        Driver.Group = context.AddSettings(Driver.Settings);   // saved values are applied before this returns
        // 0.2.2: Meitou keeps only the Settings page's own changes in meitou.user.json; what the window changes (places, opacity, the tiny
        // form, the SETTINGS rows, the toggles, the Low angle) is kept in pza.camera.settings.json in the mod's folder (PZA's Meitou UI 0.3.1)
        var kept = PZA.MeitouUi.PzaSettings.Keep(Driver.Group, context.Folder);
        foreach (var line in kept) Log.Line(line);

        string version = typeof(CameraMod).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        int plus = version.IndexOf('+');
        if (plus >= 0) version = version[..plus];
        Log.Line($"{version} for Meitou, by PZA: Shift+K the window, Shift+J saves the Low angle (rebindable in Controls); camera at load: {(Driver.Settings.StartOn ? "Diorama" : "off")}");

        foreach (var line in Strings.Init(context.Folder, Loc.Language?.Code ?? "en", Driver.Settings.Language)) Log.Line(line);

        if (!Start(context.Harmony)) return;
        CinemaGrade.Init(context);
        RegisterKeys(context);
        context.AddCameraModifier(new KitCameraModifier());
        PZA.MeitouUi.PzaUi.Log = s => Log.Line(s);
        PZA.MeitouUi.PzaUi.EachFrame = CamWindow.EachFrame;
        CamWindow.Setup();
        PZA.MeitouUi.PzaUi.Install(context);
        Driver.Ready = true;
        // 0.5.0: the shots watch landed hits (the running shot's impact; the kill cam shots)
        context.AddSystem("pza.camera.shotwatch", _ => new ShotWatch(), SystemAnchor.End);
        context.AddCombatHitFeed(BattleCam.OnCombatHits);
        Log.Line($"called-shot shots {(Driver.Settings.Shots ? "on" : "off")} (CameraApi version {CameraApi.Version}); kill cam shots {(Driver.Settings.KillCamShots ? "on" : "off")}");
        Log.Line(BoltWatch.Install(context.Harmony));
        KitConsole.Version = version;
        Log.Line(KitConsole.Register(context));
        context.AddDebugCommand("PZA's Camera: next camera", _ => Driver.DebugNext());
        context.AddDebugCommand("PZA's Camera: Auto-Director (Battle Cam)", _ => { Driver.Queue(() => BattleCam.Toggle("F10"), "F10 battle"); return "PZA's Camera: Battle Cam"; });
        context.AddDebugCommand("PZA's Camera: far zoom", _ => { Driver.Queue(() => Driver.ToggleFar("F10"), "F10 far"); return "PZA's Camera: far zoom"; });
        context.AddDebugCommand("PZA's Camera: preview a called shot", _ => { Driver.Queue(() => Shots.Preview("F10"), "F10 preview"); return "PZA's Camera: preview"; });
        context.AddDebugCommand("PZA's Camera: window (Shift+K)", _ => { Driver.Queue(CamWindow.HotkeyToggle, "F10"); return "PZA's Camera window"; });
    }

    /// <summary>0.10.0+: registers rebindable Controls rows via Meitou's public AddKeyAction (replaces GameHotkeys.Key prefix and Shift+K/J polling).</summary>
    public static void RegisterKeys(ModContext context)
    {
        context.AddKeyAction("window", "Director's Kit window",
            _ => { Counters.Add("key.shift_k"); Driver.Queue(Driver.OnShiftK, "key:window"); },
            Binding.Of(Key.K).With(KeyModifiers.Shift));
        context.AddKeyAction("capture_low", "Save angle as Low",
            _ => { Counters.Add("key.shift_j"); Driver.Queue(() => Driver.CaptureLow("key:capture_low"), "key:capture_low"); },
            Binding.Of(Key.J).With(KeyModifiers.Shift));
        context.AddKeyAction("cycle_camera", "Next camera",
            _ => { Counters.Add("key.cycle"); Driver.Queue(() => Driver.CycleCamera("key:cycle"), "key:cycle"); });
        context.AddKeyAction("cinema_bars", "Cinema bars (Letterbox)",
            _ => { Counters.Add("key.bars"); Driver.Queue(() => CinemaGrade.ToggleManualBars("key:bars"), "key:bars"); });
        context.AddKeyAction("battle_cam", "Auto-Director (Battle Cam)",
            _ => { Counters.Add("key.battle"); Driver.Queue(() => BattleCam.Toggle("key:battle"), "key:battle"); },
            Binding.Of(Key.D6).With(KeyModifiers.Shift));
        context.AddKeyAction("far_zoom", "Far zoom (all the way out / back)",
            _ => { Counters.Add("key.far"); Driver.Queue(() => Driver.ToggleFar("key:far_zoom"), "key:far_zoom"); },
            Binding.Of(Key.End).With(KeyModifiers.Shift));
        Log.Line("registered 6 rebindable key actions in Controls (window, capture_low, cycle_camera, cinema_bars, battle_cam, far_zoom)");
    }

    /// <summary>Resolves the game's members and patches; false (with a line) when anything is missing. Public for the offline check.</summary>
    public static bool Start(HarmonyLib.Harmony harmony)
    {
        var missing = Access.ResolveAll();
        if (missing.Count > 0)
        {
            Log.Line("stays OFF: the game lacks " + string.Join("; ", missing) + " (built for Meitou 0.20.1)");
            return false;
        }
        try
        {
            foreach (var line in Access.ResolveOptional()) Log.Line(line);
            foreach (var line in Patches.Apply(harmony)) Log.Line(line);
            return true;
        }
        catch (Exception e)
        {
            Log.Line("stays OFF: patching failed (" + e.GetType().Name + ": " + e.Message + ")");
            return false;
        }
    }
}
