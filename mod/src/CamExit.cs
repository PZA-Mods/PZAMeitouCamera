// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.8.3: the player's way out of a shot, the game side (ExitCore has the rules). Three places read the input, all on the host thread:
//   PlayerInterface.UiKey prefix       Esc, before any window or mod sees it (taken, so the game menu does not open with it)
//   InputBindings.Resolve postfix      a right click, a fresh walking-key press (whatever the game binds to the four moves)
//   once a drawn frame                 a controller (XInput, Windows only): a stick pushed past half, or B / Back / Start
// Leaving also ends PZA's SlowMo's kill cam moment (SlowLink.EndKillCam), which would otherwise go on alone. No hotkey of ours.
using System.Runtime.InteropServices;
using Meitou.Game.Host.Input;
using PZA.MeitouUi;

namespace PZA.Camera.Meitou;

public static class CamExit
{
    static bool s_walking, s_noPad;
    static ExitCore.PadState s_pad;

    /// <summary>The player leaves the shot on screen; false when there is none to leave.</summary>
    public static bool Leave(string why)
    {
        if (!Shots.PlayerExit(why)) return false;
        SlowLink.EndKillCam(why);
        return true;
    }

    /// <summary>The UiKey prefix: true = Esc was ours.</summary>
    public static bool OnUiKey(Key key, bool ctrl) => key == Key.Escape && !ctrl && !PzaUi.Typing && Leave("Esc");

    /// <summary>Every control tick, after the game read its bindings.</summary>
    public static void OnResolve(TickInput input, ActionState? actions)
    {
        bool walking = actions is not null && (actions.Held(InputAction.MoveForward) || actions.Held(InputAction.MoveBack)
            || actions.Held(InputAction.MoveLeft) || actions.Held(InputAction.MoveRight));
        bool fresh = ExitCore.Walk(ref s_walking, walking);
        if (!Shots.Skippable || PzaUi.Typing) return;
        if (input.WasPressed(MouseButton.Right)) Leave("right click");
        else if (input.WasPressed(Key.Escape)) Leave("Esc");
        // 0.8.7: not for a kill cam shot (a couple of seconds in a fight fought with the walking keys): only Esc, a right click and the pad's buttons
        else if (fresh && Shots.Caller != Shots.KillCamCaller) Leave("walking key");
    }

    // ---- the controller (XInput, Windows only) ----
    [StructLayout(LayoutKind.Sequential)]
    struct XState { public uint Packet; public ushort Buttons; public byte LT, RT; public short LX, LY, RX, RY; }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    static extern uint XInputGetState(uint index, out XState state);

    /// <summary>Once a drawn frame.</summary>
    public static void Pad()
    {
        if (s_noPad) return;
        if (!Shots.Skippable) { ExitCore.Pad(ref s_pad, false, 0, false); return; }
        if (!OperatingSystem.IsWindows()) { s_noPad = true; return; }
        try
        {
            ushort buttons = 0;
            bool pushed = false;
            for (uint i = 0; i < 4; i++)
            {
                if (XInputGetState(i, out var s) != 0) continue;
                buttons |= s.Buttons;
                pushed |= Shots.Caller != Shots.KillCamCaller && (ExitCore.Pushed(s.LX, s.LY) || ExitCore.Pushed(s.RX, s.RY));
            }
            if (ExitCore.Pad(ref s_pad, true, buttons, pushed) is { } why) Leave(why);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            s_noPad = true;
            Log.Line("shot exit: no XInput here (" + e.GetType().Name + "); Esc, a right click and the walking keys still work");
        }
    }
}
