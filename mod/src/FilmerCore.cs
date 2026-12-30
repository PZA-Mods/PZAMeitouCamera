// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.13.0 Filmer: a filmer riding along with the character the camera follows, made for PZA's Duneboard. Low and close behind, off to one side,
// late into the turns, the lens widening with speed; in the air it swings side-on and low; on a rail it runs alongside at board height; a kite in
// the wind pushes it back so the canopy fits; a hard landing shakes it a little; after a wipeout it stays put and watches. Every now and then it
// cuts to a spot down the way and lets the rider come past. On foot, or on anything else that moves, it is the same filmer without the tricks.
// Pure (no game types): the offline check drives it. Units: Kenshi's, about 10 a metre; seconds; radians.
using System.Numerics;

namespace PZA.Camera.Meitou;

/// <summary>What the subject does; the numbers are part of CameraApi.Rider.</summary>
public enum FilmAct { Ride = 0, Air = 1, Grab = 2, Grind = 3, Down = 4 }

/// <summary>The subject this frame: units, units per second; <paramref name="Landings"/> counts up at each landing, <paramref name="Hit"/> is its speed into the ground, m/s.</summary>
public readonly record struct FilmSubject(Vector3 At, Vector3 Velocity, FilmAct Act, int Landings, float Hit, bool Kite, bool Rides)
{
    /// <summary>With a kite out: the unit way from the rider up its lines (zero: not told).</summary>
    public Vector3 Line { get; init; }
}

public struct FilmerState
{
    public Vector3 Eye, Look, At;
    /// <summary>The way the subject goes, late (radians: a character's yaw); the filmer's place round them: side (-1, 1), how far round from behind, how far off, how high over the feet.</summary>
    public float Way, Side, Round, Far, High, Fov;
    /// <summary>Where round the subject the filmer is, as an angle over the land; with a kite out it goes to the side away from the kite.</summary>
    public float Turn, Off;
    /// <summary>On a fixed spot: where, seconds left; seconds to the next one.</summary>
    public Vector3 Spot;
    public double SpotLeft, Next;
    public float Shake;
    public double ShakeTime;
    public int Landings;
    public FilmAct Act;
    public bool Ready, Cut;
}

public static class FilmerCore
{
    const float Unit = 10, Deg = MathF.PI / 180;

    /// <summary>Farther than this in one frame is a teleport or another character, units.</summary>
    public const float Jump = 150;
    /// <summary>The least the eye keeps over the ground; the most a shake moves it.</summary>
    public const float Clear = 5, ShakeMost = 2.5f;
    /// <summary>Riding at least this fast (m/s) for a cut to a fixed spot; how long it may last; between two of them, seconds.</summary>
    public const float SpotFrom = 7;
    public const double SpotLasts = 5, SpotMin = 14, SpotMax = 26;

    /// <summary>The place round the subject for what they do: how far round from behind (0) to side-on (90), how far off, how high, degrees and units.</summary>
    public static (float Round, float Far, float High) Place(FilmAct act, float speed, bool kite)
    {
        float fast = Math.Clamp(speed / 22, 0, 1);
        var (round, far, high) = act switch
        {
            FilmAct.Air => (78f, 62 + 14 * fast, 3f),
            FilmAct.Grab => (84f, 50f, 4f),
            FilmAct.Grind => (74f, 46f, 7f),
            _ => (24f, 48 + 20 * fast, 17f),
        };
        if (kite) (round, far, high) = (Math.Max(round, 50), far * 2.6f, high * .8f);      // 21 m of line: from farther off, and low, looking up
        return (round * Deg, far, high);
    }

    /// <summary>The lens for the speed (m/s), from the game's own: up to a third wider.</summary>
    public static float Lens(float game, float speed, bool spot)
    {
        if (!float.IsFinite(game) || game < .1f) game = 50 * Deg;
        float k = spot ? .72f : 1 + .34f * Math.Clamp((speed - 3) / 22, 0, 1);
        return Math.Clamp(game * k, 15 * Deg, 100 * Deg);
    }

    /// <summary>A rider's answer, or null for one that cannot be used.</summary>
    public static FilmSubject? Read(float[]? a)
    {
        if (a is null || a.Length < 10) return null;
        for (int i = 0; i < 10; i++) if (!float.IsFinite(a[i])) return null;
        return new(new(a[0], a[1], a[2]), new(a[3], a[4], a[5]), (FilmAct)(int)Math.Clamp(a[6], 0, 4), (int)a[7], a[8], a[9] > 0, true)
        {
            // the way up the lines, told by its level part: a kite flies over the rider, never under them
            Line = a[9] > 0 && a.Length > 11 && a[10] * a[10] + a[11] * a[11] is > 0 and <= 1.001f and var flat ? new(a[10], MathF.Sqrt(MathF.Max(0, 1 - flat)), a[11]) : default
        };
    }

    static float Follow(float gap, double rate, double dt) => gap * (float)(1 - Math.Exp(-rate * dt));

    static float Over(Vector3 at, Func<float, float, float>? ground)
    {
        float g = ground?.Invoke(at.X, at.Z) ?? float.NaN;
        return float.IsFinite(g) ? MathF.Max(at.Y, g + Clear) : at.Y;
    }

    /// <summary>Whether the land hides <paramref name="to"/> from <paramref name="from"/>.</summary>
    static bool Hidden(Vector3 from, Vector3 to, Func<float, float, float>? ground)
    {
        if (ground is null) return false;
        for (int i = 1; i < 12; i++)
        {
            var p = Vector3.Lerp(from, to, i / 12f);
            float g = ground(p.X, p.Z);
            if (float.IsFinite(g) && g > p.Y - 1) return true;
        }
        return false;
    }

    /// <summary>The filmer starts from the camera as it is: on its side of the subject.</summary>
    public static FilmerState Start(Vector3 eye, in FilmSubject s, float yaw, float gameFov, Func<float, float, float>? ground, Random rng)
    {
        var way = s.Velocity with { Y = 0 };
        var f = new FilmerState { Ready = true, At = s.At, Look = s.At + new Vector3(0, 11, 0), Landings = s.Landings, Act = s.Act, Next = 8 + 8 * rng.NextDouble() };
        f.Way = way.Length() > 8 ? MathF.Atan2(way.X, way.Z) : yaw;
        var off = eye - s.At;
        f.Side = off.X * MathF.Cos(f.Way) - off.Z * MathF.Sin(f.Way) < 0 ? -1 : 1;
        (f.Round, f.Far, f.High) = Place(s.Act, s.Velocity.Length() / Unit, s.Kite);
        f.Fov = Lens(gameFov, 0, false);
        f.Turn = Turn(f, s);
        f.Eye = Around(f, s.At);
        f.Eye.Y = Over(f.Eye, ground);
        return f;
    }

    static Vector3 Around(in FilmerState f, Vector3 at)
    {
        return at + new Vector3(MathF.Sin(f.Turn) * f.Far, f.High, MathF.Cos(f.Turn) * f.Far);
    }

    /// <summary>The lines' length, units; how far to the side of the lines the filmer stands, so they are seen going up and not end-on.</summary>
    const float Lines = 210, Beside = 28 * Deg;

    static float Turn(in FilmerState f, in FilmSubject s) => Flies(s) ? MathF.Atan2(-s.Line.X, -s.Line.Z) + f.Side * Beside : f.Way + MathF.PI - f.Side * f.Round;

    static bool Flies(in FilmSubject s) => s.Kite && s.Line.LengthSquared() > .25f && s.Line.X * s.Line.X + s.Line.Z * s.Line.Z > .01f;

    /// <summary>What the filmer looks at with a kite out: half way between the rider and the canopy, as seen from the eye.</summary>
    static Vector3 Between(Vector3 eye, Vector3 chest, in FilmSubject s)
    {
        var (a, b) = (chest - eye, chest + s.Line * Lines - eye);
        float far = a.Length();
        if (far < 1 || b.Length() < 1) return chest;
        var mid = Vector3.Normalize(a) + Vector3.Normalize(b) * .9f;
        return mid.LengthSquared() < .1f ? chest : eye + Vector3.Normalize(mid) * far;
    }

    /// <summary>One frame; returns a line for the log when the filmer does something else. <paramref name="zoom"/>: the wheel's share (1: as designed).</summary>
    public static string? Step(ref FilmerState f, in FilmSubject s, double dt, float zoom, float gameFov, float? facing, Func<float, float, float>? ground, bool spots, Random rng)
    {
        f.Cut = false;
        if (!(dt > 0)) return null;                          // paused: everything holds still
        dt = Math.Min(dt, .1);
        string? said = null;
        if (Vector3.Distance(s.At, f.At) > Jump) { f = Start(f.Eye, s, facing ?? f.Way, gameFov, ground, rng); f.Cut = true; return "somewhere else: starts again"; }
        f.At = s.At;
        float speed = s.Velocity.Length() / Unit;
        var flat = new Vector2(s.Velocity.X, s.Velocity.Z);
        float? way = flat.Length() > 8 ? MathF.Atan2(flat.X, flat.Y) : facing;

        if (s.Act != f.Act) { said = s.Act.ToString(); f.Act = s.Act; }
        if (s.Landings != f.Landings)
        {
            f.Landings = s.Landings;
            if (s.Hit > 3) (f.Shake, f.ShakeTime) = (Math.Clamp((s.Hit - 3) * .5f, 0, ShakeMost), 0);
        }

        var chest = s.At + new Vector3(0, s.Act == FilmAct.Down ? 3 : 11, 0);
        if (s.Act == FilmAct.Down)
        {   // stays where it was, only lifted clear of the land, and watches
            f.SpotLeft = 0;
            f.Look += (chest - f.Look) * (float)(1 - Math.Exp(-5 * dt));
            f.Eye.Y += Follow(Over(f.Eye, ground) - f.Eye.Y, 6, dt);
            f.Next = SpotMin;
            f.Fov += Follow(Lens(gameFov, 0, false) - f.Fov, 1.5, dt);
        }
        else
        {
            if (way is { } w) f.Way = CamCore.Wrap(f.Way + Follow(CamCore.Wrap(w - f.Way), s.Act is FilmAct.Air or FilmAct.Grab ? .8 : 2.4, dt));     // late into the turn: it is seen carving across
            var (round, far, high) = Place(s.Act, speed, s.Kite);
            if (Flies(s)) (far, high) = (95 + 115 * s.Line.Y * s.Line.Y, 9);       // the higher the kite, the farther off
            double swing = s.Act == FilmAct.Ride ? 1.6 : 3.2;
            f.Round += Follow(round - f.Round, swing, dt);
            f.Far += Follow(far * Math.Clamp(zoom, .5f, 3) - f.Far, 2, dt);
            f.High += Follow(high * Math.Clamp(zoom, .7f, 2.5f) - f.High, swing, dt);
            float turn = CamCore.Wrap(Turn(f, s) - f.Turn);
            f.Turn = CamCore.Wrap(f.Turn + (Flies(s) || f.Off > 0 ? Follow(turn, 1.4, dt) : turn));
            f.Off = Flies(s) ? 3 : Math.Max(0, f.Off - (float)dt);                 // the kite is away: back behind them gently
            var eye = Around(f, s.At);
            eye.Y = Over(eye, ground);
            for (int i = 0; i < 6 && Hidden(chest, eye, ground); i++) eye.Y += 9;

            if (f.SpotLeft > 0)
            {
                f.SpotLeft -= dt;
                var past = new Vector2(s.At.X - f.Spot.X, s.At.Z - f.Spot.Z);
                bool gone = Vector2.Dot(past, flat) > 0 && past.Length() > 170 * (s.Kite ? 2 : 1);
                if (f.SpotLeft <= 0 || gone || Hidden(f.Spot, chest, ground)) { f.SpotLeft = 0; f.Eye = eye; f.Cut = true; said = "back along with them"; }
            }
            else if (spots && s.Rides && s.Act == FilmAct.Ride && speed > SpotFrom)
            {
                f.Next -= dt;
                if (f.Next <= 0)
                {
                    f.Next = SpotMin + (SpotMax - SpotMin) * rng.NextDouble();
                    if (Down(s, flat, ground, rng) is { } spot) { (f.Spot, f.SpotLeft, f.Eye, f.Cut) = (spot, SpotLasts, spot, true); said = "a spot down the way"; }
                }
            }

            if (f.SpotLeft > 0) { f.Eye = f.Spot; f.Look = f.Cut ? chest : f.Look + s.Velocity * (float)dt + (chest - f.Look) * (float)(1 - Math.Exp(-7 * dt)); }
            else
            {   // it goes along with the subject and settles into its place there
                f.Eye = f.Cut ? eye : f.Eye + s.Velocity * (float)dt;
                f.Eye += (eye - f.Eye) * (float)(1 - Math.Exp(-6 * dt));
                f.Eye.Y = Over(f.Eye, ground);
                var aim = chest + new Vector3(flat.X, 0, flat.Y) * .06f + new Vector3(0, s.Kite ? 34 * Math.Clamp(zoom, .5f, 1.5f) : 0, 0);
                if (Flies(s)) aim = Between(f.Eye, chest, s);
                f.Look = f.Cut ? aim : f.Look + s.Velocity * (float)dt;
                f.Look += (aim - f.Look) * (float)(1 - Math.Exp(-6 * dt));
            }
            float lens = Lens(gameFov, speed, f.SpotLeft > 0);
            f.Fov = f.Cut ? lens : f.Fov + Follow(lens - f.Fov, 1.5, dt);
        }
        f.ShakeTime += dt;
        if (f.ShakeTime > .6) f.Shake = 0;
        return said;
    }

    /// <summary>A place by the way ahead, low, from which the subject is seen now and will come past; null when the land has none.</summary>
    static Vector3? Down(in FilmSubject s, Vector2 flat, Func<float, float, float>? ground, Random rng)
    {
        if (ground is null) return null;
        var way = Vector2.Normalize(flat);
        float ahead = flat.Length() * 2.3f, aside = s.Kite ? 90 : 26;
        int first = rng.Next(2) == 0 ? -1 : 1;
        foreach (int side in new[] { first, -first })
        {
            var p = new Vector2(s.At.X, s.At.Z) + way * ahead + new Vector2(way.Y, -way.X) * side * aside;
            float g = ground(p.X, p.Y);
            if (!float.IsFinite(g)) continue;
            // on water the land lies far under it: as low as the rider will be there, no lower
            var at = new Vector3(p.X, MathF.Max(g + 9, s.Kite ? s.At.Y + 9 : g + 9), p.Y);
            if (!Hidden(at, s.At + new Vector3(0, 11, 0), ground)) return at;
        }
        return null;
    }

    /// <summary>The eye and the look with the shake in them.</summary>
    public static (Vector3 Eye, Vector3 Look) Drawn(in FilmerState f)
    {
        if (f.Shake <= 0) return (f.Eye, f.Look);
        float t = (float)f.ShakeTime, k = f.Shake * MathF.Exp(-7 * t);
        var by = new Vector3(MathF.Sin(t * 61) * .4f, MathF.Sin(t * 47), MathF.Sin(t * 53 + 1) * .4f) * k;
        return (f.Eye + by, f.Look + by * .5f);
    }
}
