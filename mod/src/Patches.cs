// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// The Harmony patches. Each body is wrapped: a throw is logged (at most once a second) and never reaches the game. All run on the host thread
// (input resolve, control tick, frame, key events), one after another, so the Driver's plain statics are safe.
using HarmonyLib;
using Meitou.Game.Host.Cameras;
using Meitou.Game.Host.Input;
using PZA.MeitouUi;

namespace PZA.Camera.Meitou;

public static class Patches
{
    /// <summary>Applies all of them or none; returns one line per patch.</summary>
    public static List<string> Apply(Harmony h)
    {
        var lines = new List<string>();
        try
        {
            h.Patch(Access.ApplyCamera, postfix: Hook(nameof(ApplyCameraPostfix)));
            lines.Add("patched GameHost.ApplyCamera postfix (what the game drew from the rig)");
            h.Patch(Access.PlaceSceneCameras, postfix: Hook(nameof(PlaceSceneCamerasPostfix)));
            lines.Add("patched GameLoop.PlaceSceneCameras postfix (the drawn camera: tilt, lens, distance, off-centre, roll)");
            h.Patch(Access.StrategyUpdate, postfix: Hook(nameof(StrategyUpdatePostfix)));
            lines.Add("patched StrategyCamera.Update postfix (the rig's yaw: turning and settling cameras)");
            // First: PZA's WASD Control clears the walking actions in its own Resolve postfix; this one only reads, so it goes before it
            h.Patch(Access.Resolve, postfix: new HarmonyMethod(AccessTools.Method(typeof(Patches), nameof(ResolvePostfix))) { priority = Priority.First });
            lines.Add("patched InputBindings.Resolve postfix (Shift+K, Shift+J)");
            h.Patch(Access.HotkeyKey, prefix: Hook(nameof(HotkeyPrefix)));
            lines.Add("patched GameHotkeys.Key prefix (Shift+K / Shift+J no longer also put down / rescue)");
        }
        catch
        {
            h.UnpatchAll(h.Id);
            throw;
        }
        // 0.8.3, optional: Esc leaves a shot (before any window or mod sees it)
        try
        {
            var uiKey = AccessTools.TypeByName("Meitou.Game.PlayerInterface") is { } pi ? AccessTools.Method(pi, "UiKey") : null;
            if (uiKey is not null && uiKey.ReturnType == typeof(bool))
            {
                h.Patch(uiKey, prefix: Hook(nameof(UiKeyPrefix)));
                lines.Add("shot exit: patched PlayerInterface.UiKey prefix (Esc leaves a shot)");
            }
            else lines.Add("shot exit: PlayerInterface.UiKey not found: a right click, the walking keys and a controller still leave a shot");
        }
        catch (Exception e) { lines.Add("shot exit: Esc not patched: " + e.GetType().Name + ": " + e.Message); }
        // 0.6.0, optional: Photo Mode starts from a shot's (or a camera's) view and lens, and leaving it gives the player's own lens back
        if (Access.PhotoEnter is { } enter)
        {
            try
            {
                h.Patch(enter, prefix: Hook(nameof(PhotoEnterPrefix)), postfix: Hook(nameof(PhotoEnterPostfix)));
                lines.Add("Photo Mode handover: patched PhotoMode.Enter prefix + postfix");
            }
            catch (Exception e) { lines.Add("Photo Mode handover off: " + e.GetType().Name + ": " + e.Message); }
        }
        return lines;
    }

    static void PhotoEnterPrefix(out (bool Ours, float GameFov) __state)
    {
        __state = default;
        try { __state = Driver.BeforePhoto(); }
        catch (Exception e) { Log.Exception("PhotoMode.Enter prefix", e); }
    }

    static void PhotoEnterPostfix(object __instance, bool __result, (bool Ours, float GameFov) __state)
    {
        try { if (__result) Driver.AfterPhoto(__instance, __state); }
        catch (Exception e) { Log.Exception("PhotoMode.Enter postfix", e); }
    }

    static HarmonyMethod Hook(string name) => new(AccessTools.Method(typeof(Patches), name));

    static void ApplyCameraPostfix(object __instance, CameraState s)
    {
        // the instance is the GameHost, or (0.26.3 nightly .2) the CameraSync that holds it
        try { if (PzaHostShape.HostOf(__instance, Access.GameHost) is { } host) Driver.OnApplied(host, s); }
        catch (Exception e) { Log.Exception("ApplyCamera postfix", e); }
    }

    static void PlaceSceneCamerasPostfix()
    {
        try { Driver.OnFrame(); }
        catch (Exception e) { Log.Exception("PlaceSceneCameras postfix", e); }
    }

    static void StrategyUpdatePostfix(StrategyCamera __instance, float dt, ActionState a)
    {
        try { Driver.OnStrategyUpdate(__instance, dt, a); }
        catch (Exception e) { Log.Exception("StrategyCamera.Update postfix", e); }
    }

    static void ResolvePostfix(TickInput input, ActionState __result)
    {
        try { Driver.OnResolve(input); CamExit.OnResolve(input, __result); }
        catch (Exception e) { Log.Exception("Resolve postfix", e); }
    }

    /// <summary>false = Esc left a shot: the game does nothing more with it.</summary>
    static bool UiKeyPrefix(Key key, bool ctrl, ref bool __result)
    {
        try
        {
            if (!CamExit.OnUiKey(key, ctrl)) return true;
            __result = true;
            return false;
        }
        catch (Exception e) { Log.Exception("UiKey prefix", e); return true; }
    }

    /// <summary>false = skip the game's handler: only for K / J with Shift held (plain K / J stay Meitou's Put down / Rescue).</summary>
    static bool HotkeyPrefix(Key key, bool shift)
    {
        try
        {
            if (!Driver.OwnsKey(key, shift)) return true;
            Counters.Add("hotkey.blocked_shift_" + key);
            return false;
        }
        catch (Exception e)
        {
            Log.Exception("GameHotkeys prefix", e);
            return true;
        }
    }
}
