// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.9.0 "Bolt cam" (players' wish, 2026-12-23): the camera rides a crossbow bolt of your own that is going to kill, then holds on the target.
//   When a bolt leaves (Meitou's ApplyFire, tick thread, serial) it is flown ahead in the mind: does its line meet the target where the target
//   will be, and what would it do there? The second question is put to the game's own rules (HitResolver, the bolt's own armour rolls) on a COPY of
//   the target's body; the real one is only read. If the answer is a kill (or a knockout, its own switch), the host thread is told and the shot
//   "BoltFollow" starts. A forecast, not a promise: somebody may step in the way, and the camera then simply comes back.
// Nothing here changes the game. A member that is missing switches only the bolt cam off, with one line in the log.
using System.Collections;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Combat;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace PZA.Camera.Meitou;

public static class BoltWatch
{
    /// <summary>A bolt passes the target's middle at most this far off and still counts as a hit (game units, ten to a metre).</summary>
    public const float Reach = 4.5f;
    /// <summary>Shorter flights are over before a camera could ride them (seconds of game time).</summary>
    public const float LeastFlight = 0.12f;

    public enum Outcome { Nothing, Knockout, Kill }

    delegate MedicalContext ContextOf(CombatSystem combat, World world, int slot, CharacterCold cold);
    static ContextOf? s_context;
    static FieldInfo? s_flight, s_list;
    static AccessTools.FieldRef<CombatSystem, CombatConstants>? s_constants;
    static MethodInfo? s_clone;
    static FieldInfo? s_parts, s_wounds, s_lock, s_partTeller;
    static FieldInfo[] s_quiet = [], s_bolt = [];
    static readonly string[] BoltFields = ["Id", "Target", "TargetGeneration", "Position", "Direction", "Speed", "RangeLeft", "Damage"];

    /// <summary>Everything was found: the switch means something.</summary>
    public static bool Ready { get; private set; }

    /// <summary>Finds the members and patches; one line for the log.</summary>
    public static string Install(Harmony h)
    {
        var gone = Resolve();
        var fire = AccessTools.Method(typeof(CombatSystem), "ApplyFire");
        if (fire is null) gone.Add("CombatSystem.ApplyFire");
        if (gone.Count > 0) return "bolt cam: off, this Meitou version lacks " + string.Join(", ", gone);
        try { h.Patch(fire, postfix: new HarmonyMethod(AccessTools.Method(typeof(BoltWatch), nameof(FirePostfix)))); }
        catch (Exception e) { return "bolt cam: off, the patch did not go on: " + e.Message; }
        Ready = true;
        return $"patched CombatSystem.ApplyFire postfix (the bolt cam, {(Driver.Settings.BoltCam ? "on" : "off")})";
    }

    /// <summary>What is missing (empty: all there). Public for the offline check.</summary>
    public static List<string> Resolve()
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var gone = new List<string>();
        FieldInfo? F(Type t, string n) { var f = AccessTools.Field(t, n); if (f is null) gone.Add(t.Name + "." + n); return f; }
        s_flight = F(typeof(CombatSystem), "_projectiles");
        s_list = s_flight is null ? null : F(s_flight.FieldType, "_projectiles");
        if (s_list is not null && s_list.FieldType.IsGenericType) s_bolt = [.. BoltFields.Select(n => F(s_list.FieldType.GetGenericArguments()[0], n)!)];
        else gone.Add("the bolts in flight");
        if (F(typeof(CombatSystem), "_combat") is not null) s_constants = AccessTools.FieldRefAccess<CombatSystem, CombatConstants>("_combat");
        try { s_context = AccessTools.Method(typeof(CombatSystem), "MakeContext")!.CreateDelegate<ContextOf>(); }
        catch (Exception) { gone.Add("CombatSystem.MakeContext"); }
        s_clone = AccessTools.Method(typeof(object), "MemberwiseClone");
        (s_parts, s_wounds, s_lock) = (F(typeof(MedicalState), "_parts"), F(typeof(MedicalState), "_wounds"), F(typeof(MedicalState), "_summaryLock"));
        // newer versions tell the character table about each change of a body and count them: a copy tells nobody
        s_quiet = [.. new[] { "_columns", "_changes" }.Select(n => AccessTools.Field(typeof(MedicalState), n)).OfType<FieldInfo>()];
        s_partTeller = AccessTools.Field(typeof(HealthPart), "_changes");
        foreach (var f in typeof(MedicalState).GetFields(all))
            if (!f.FieldType.IsValueType && f != s_parts && f != s_wounds && f != s_lock && !s_quiet.Contains(f)) gone.Add("(new in MedicalState: " + f.Name + ")");
        foreach (var f in typeof(HealthPart).GetFields(all))
            if (!f.FieldType.IsValueType && f != s_partTeller && f.FieldType != typeof(BodyPartTemplate) && !f.Name.StartsWith("<Replacement")) gone.Add("(new in HealthPart: " + f.Name + ")");
        return gone;
    }

    static void FirePostfix(CombatSystem __instance, World world, in Effect e)
    {
        try
        {
            if (!Driver.Settings.BoltCam || !world.Characters.IdOf(e.Source).Equals(Own(e.Source, world))) return;
            if (s_list!.GetValue(s_flight!.GetValue(__instance)) is not IList { Count: > 0 } list || list[^1] is not { } bolt) return;
            var v = s_bolt.Select(f => f.GetValue(bolt)).ToArray();
            int slot = (int)v[1]!;
            if (slot != e.Target || world.Characters.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold) return;
            var hot = world.Characters.Previous[slot];
            if (Meets((Vector3)v[3]!, (Vector3)v[4]!, (float)v[5]!, (float)v[6]!, hot.Position + Vector3.UnitY * Chest, hot.Velocity) is not { } flight) { Counters.Add("boltcam.miss"); return; }
            var what = Forecast(__instance, world, slot, cold, (int)v[0]!, (float)v[7]!, AmmoOf(bolt));
            Counters.Add("boltcam." + what);
            if (s_told.Count >= 64) s_told.Clear();
            s_told[(int)v[0]!] = what;
            if (what == Outcome.Nothing || what == Outcome.Knockout && !Driver.Settings.BoltCamKnockouts || flight < LeastFlight) return;
            var (att, vic) = (world.Characters.IdOf(e.Source), world.Characters.IdOf(slot));
            Driver.Queue(() => Shots.BoltMoment(att, vic, what == Outcome.Kill ? "kill" : "knockout", flight), "bolt cam");
        }
        catch (Exception x) { Counters.Add("boltcam.threw"); Log.Exception("bolt cam", x); }
    }

    static readonly Dictionary<int, Outcome> s_told = new();   // tick thread only: what was forecast for each bolt in the air

    /// <summary>A bolt landed: was the forecast right? One line in the log for each that mattered.</summary>
    public static void Landed(World world, in CombatHit hit)
    {
        if (!Ready || hit.Source != CombatHitSource.Projectile || s_told.Count == 0 || !s_told.Remove(hit.Sequence, out var told)) return;
        if (!world.Characters.TryResolveNext(hit.Victim, out int slot) || world.Characters.Cold(slot)?.Medical is not { } m || !hit.VictimWasAlive || hit.VictimWasIncapacitated) return;
        var came = m.Dead ? Outcome.Kill : m.Incapacitated ? Outcome.Knockout : Outcome.Nothing;
        Counters.Add(came == told ? "boltcam.right" : "boltcam.wrong");
        if (came != Outcome.Nothing || told != Outcome.Nothing) Log.Line($"bolt cam: forecast {told}, came {came}");
    }

    const float Chest = 12;
    static CharacterId Own(int slot, World world) => world.Characters.Cold(slot) is { IsPlayer: true } ? world.Characters.IdOf(slot) : CharacterId.None;

    /// <summary>When the bolt meets the target, in seconds of game time; null when its line passes by or its range ends before.</summary>
    public static float? Meets(Vector3 from, Vector3 way, float speed, float range, Vector3 target, Vector3 moves)
    {
        if (!(speed > 1) || !(range > 0) || !float.IsFinite(way.X + way.Y + way.Z + target.X + target.Y + target.Z + moves.X + moves.Y + moves.Z)) return null;
        var closing = way * speed - moves; var gap = target - from;
        float t = Vector3.Dot(gap, closing) / MathF.Max(closing.LengthSquared(), 1e-3f);
        if (!(t > 0) || t * speed > range) return null;
        var miss = gap - closing * t;
        // a standing body is tall and thin: height counts a third
        return new Vector3(miss.X, miss.Y / 3, miss.Z).Length() <= Reach ? t : null;
    }

    readonly struct Cover(ulong seed, ulong victim, int bolt) : ICoverRoll
    {
        public float Roll(int piece) => CombatRolls.Float(seed, victim, CombatRoll.Cover, ((ulong)0xB017 << 48) ^ ((ulong)(uint)bolt << 8) ^ (uint)piece);
    }

    /// <summary>Special ammunition's own bleeding (newer versions; by name, so older ones load too).</summary>
    static float BleedOf(object? ammo) => ammo?.GetType().GetProperty("BleedMult")?.GetValue(ammo) is float x ? x : 1;

    static object? AmmoOf(object bolt) => AccessTools.Field(bolt.GetType(), "Ammo")?.GetValue(bolt);

    static Outcome Forecast(CombatSystem combat, World world, int slot, CharacterCold cold, int id, float damage, object? ammo)
    {
        if (cold.Race is null || cold.Medical is not { } body) return Outcome.Nothing;
        var copy = Copy(body);
        float toughness = cold.Stats is { } s ? s[StatsEnumerated.Toughness] * body.StatMultiplier(StatsEnumerated.Toughness) : 0;
        HitResolver.LandDetailed(copy, s_context!(combat, world, slot, cold), new DamagePacket(0, 0, damage, 0, RangedFormulas.BoltBleed * BleedOf(ammo), 0), cold.Fighter is { } f ? f.Armour : [],
            new Cover(world.Seed, Rng.Key(world.Characters.IdOf(slot)), id), toughness, false, true, s_constants!(combat), null);
        return copy.Dead ? Outcome.Kill : copy.Incapacitated ? Outcome.Knockout : Outcome.Nothing;
    }

    /// <summary>The body as it is, to try a hit on.</summary>
    static MedicalState Copy(MedicalState body)
    {
        var copy = (MedicalState)s_clone!.Invoke(body, null)!;
        foreach (var f in s_quiet) f.SetValue(copy, null);
        s_parts!.SetValue(copy, body.Parts.Select(p =>
        {
            var q = (HealthPart)s_clone.Invoke(p, null)!;
            s_partTeller?.SetValue(q, null);
            return q;
        }).ToArray());
        s_wounds!.SetValue(copy, new List<float>((List<float>)s_wounds.GetValue(body)!));
        s_lock!.SetValue(copy, Activator.CreateInstance(s_lock.FieldType));
        return copy;
    }
}
