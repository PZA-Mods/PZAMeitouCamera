// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// The console command `kit` (help | status), the PZA multiplayer shape (handoff multiplayer-howto section 9): anyone may run both. No admin
// commands: the camera is each player's own, with nothing on a server or in the save. ModContext.AddConsoleCommand is Meitou 0.25.0+ and this
// mod is built against 0.20.1, so the command is added by reflection.
using System.Linq.Expressions;
using System.Reflection;

namespace PZA.Camera.Meitou;

public static class KitConsole
{
    public const string Key = "kit";
    public const string Usage = "kit [help | status | camera <name>]";
    public static string Version = "?";

    /// <summary>Adds the command; returns the line for the log. Never throws.</summary>
    public static string Register(object context)
    {
        try
        {
            var add = context.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "AddConsoleCommand" && m.GetParameters().Length == 4);
            if (add is null) return "console: this Meitou has no mod console commands (0.25.0+): no 'kit' command";
            add.Invoke(context, [Key, Usage, "PZA's Director's Kit: help, status, camera <name> (anyone; no admin commands).", MakeRunner(add.GetParameters()[3].ParameterType)]);
            return "console: command 'kit' added (kit help)";
        }
        catch (Exception e)
        {
            var x = e is TargetInvocationException { InnerException: { } i } ? i : e;
            return $"console: the command 'kit' could not be added ({x.GetType().Name}: {x.Message})";
        }
    }

    /// <summary>The console's Func&lt;ConsoleCommandContext, string&gt; for <paramref name="funcType"/>: its Arguments read by name.</summary>
    public static Delegate MakeRunner(Type funcType)
    {
        var context = funcType.GetGenericArguments()[0];
        var arguments = context.GetProperty("Arguments") ?? throw new MissingMemberException(context.Name, "Arguments");
        var p = Expression.Parameter(context, "c");
        var run = typeof(KitConsole).GetMethod(nameof(Run), [typeof(IReadOnlyList<string>)])!;
        return Expression.Lambda(funcType, Expression.Call(run, Expression.Property(p, arguments)), p).Compile();
    }

    /// <summary>The answer to the words after <c>kit</c>: <c>status</c> (also with none), <c>help</c>, else the help.</summary>
    public static string Run(IReadOnlyList<string> args)
    {
        string sub = args.Count == 0 ? "status" : args[0].ToLowerInvariant();
        if (sub == "camera")
        {   // kit camera filmer: that camera, also when it is on already; kit camera off
            if (args.Count < 2 || !Enum.TryParse(args[1], true, out Cam cam) || !Enum.IsDefined(cam)) return string.Join(" ", Enum.GetNames<Cam>());
            Driver.Queue(() => { if (Driver.Current != cam) Driver.Pick(cam, "console"); }, "console");
            return "ok: " + Strings.CamName(cam);
        }
        return sub == "status" ? Status() : Strings.T("con.help");
    }

    static string Status()
    {
        string YesNo(bool b) => Strings.T(b ? "con.on" : "con.off");
        return Strings.TF("con.status", Version, Driver.Current == Cam.Off ? Strings.T("con.off") : Strings.CamName(Driver.Current),
            YesNo(Driver.Settings.Shots), YesNo(Driver.Settings.KillCamShots), YesNo(Driver.Joined));
    }
}
