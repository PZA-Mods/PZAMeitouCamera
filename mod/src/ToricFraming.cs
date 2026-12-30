// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// Toric Space two-shot framing (Lino & Christie, SIGGRAPH 2015: "Intuitive and Efficient Camera Control with the Toric Space").
// Every camera eye on the Toric manifold T(alpha, theta, phi) around two targets A and B subtends the EXACT same screen-space horizontal
// separation angle alpha (e.g. rule-of-thirds framing), so when a wall, rock, or bystander blocks the default two-shot eye, the camera can
// slide smoothly along the manifold to dodge the obstacle without breaking the composition.
using System.Numerics;

namespace PZA.Camera.Meitou;

public static class ToricFraming
{
    /// <summary>Default rule-of-thirds screen-space half-offset (targets sit at -1/3 and +1/3 across the screen).</summary>
    public const float DefaultScreenThird = 1f / 3f;
    public const float DefaultAspect = 16f / 9f;

    /// <summary>Desired horizontal separation angle alpha (radians) so A and B sit at +-<paramref name="screenThird"/> across the screen.</summary>
    public static float TargetAlpha(float fovY, float aspect = DefaultAspect, float screenThird = DefaultScreenThird)
    {
        if (!float.IsFinite(fovY) || fovY < 0.1f || fovY > 2.9f) fovY = 50f * CamCore.Deg;
        if (!float.IsFinite(aspect) || aspect < 0.5f || aspect > 4f) aspect = DefaultAspect;
        float tanHalfH = MathF.Tan(fovY * 0.5f) * aspect;
        float alpha = 2f * MathF.Atan(Math.Clamp(screenThird, 0.12f, 0.45f) * tanHalfH);
        return Math.Clamp(alpha, 12f * CamCore.Deg, 95f * CamCore.Deg);
    }

    /// <summary>Places one camera eye on the Toric Space manifold T(alpha, theta, phi) for targets <paramref name="a"/> and <paramref name="b"/>.
    /// <paramref name="theta"/> in (-1, 1) slides along the inscribed-angle circle (-0.5 = behind A, 0 = broadside, +0.5 = behind B);
    /// <paramref name="phi"/> (radians) tilts the circle upward around the A-B axis; <paramref name="side"/> (+1 / -1) picks left or right of A->B.
    /// Returns null if A and B coincide or inputs are non-finite.</summary>
    public static Vector3? EyeOnManifold(Vector3 a, Vector3 b, float alpha, float theta, float phi, int side)
    {
        var ab = b - a;
        float len = ab.Length();
        if (!float.IsFinite(len) || len < 2f) return null;
        if (!float.IsFinite(alpha) || alpha < 5f * CamCore.Deg || alpha > 140f * CamCore.Deg) return null;
        if (!float.IsFinite(theta) || !float.IsFinite(phi)) return null;

        float sd = side < 0 ? -1f : 1f;
        var u = ab / len;
        // Orthonormal basis around the A-B axis: right in the horizontal plane, up perpendicular to both u and right
        var rightRaw = new Vector3(-u.Z, 0f, u.X);
        var right = rightRaw.LengthSquared() > 1e-6f ? Vector3.Normalize(rightRaw) : Vector3.UnitX;
        var up = Vector3.Normalize(Vector3.Cross(u, right));
        if (up.Y < 0f) up = -up;

        // Inscribed-angle circle passing through A and B with subtended angle alpha:
        // Radius R = L / (2 sin alpha), center offset from midpoint = (L / (2 tan alpha)) along the tilted side normal.
        float sinA = MathF.Sin(alpha);
        float cosA = MathF.Cos(alpha);
        float radius = len / (2f * sinA);
        float offset = len * cosA / (2f * sinA);

        // Rotate the circle plane around the A-B axis by elevation angle phi
        var planeN = Vector3.Normalize(right * (sd * MathF.Cos(phi)) + up * MathF.Sin(phi));
        var mid = (a + b) * 0.5f;
        var center = mid + planeN * offset;

        // Arc on the far side of the circle (opposite the chord A-B): at theta = 0, eye is at center + planeN * radius (broadside);
        // the chord endpoints A and B sit at angle +-(pi - alpha) from planeN, so scaling by (pi - alpha) keeps the eye strictly on the valid arc.
        float maxArc = MathF.PI - alpha;
        float gamma = Math.Clamp(theta, -0.82f, 0.82f) * maxArc;
        var eye = center + (planeN * MathF.Cos(gamma) + u * MathF.Sin(gamma)) * radius;
        return float.IsFinite(eye.X + eye.Y + eye.Z) ? eye : null;
    }

    /// <summary>Generates Toric Space candidate poses for a two-shot on <paramref name="side"/> (+1 / -1), ordered from the canonical
    /// three-quarter behind-attacker framing outwards along the Toric circle and up in elevation so obstacle dodging stays visually continuous.</summary>
    public static IEnumerable<Pose> Candidates(in ShotScene s, int side, float gameFov, Func<float, float, float>? ground)
    {
        var a = ShotCore.Chest(s.Attacker);
        var b = ShotCore.Subject(s.Victim, s.VictimDown);
        float fov = gameFov is > 0.1f and < 2.9f ? gameFov : 50f * CamCore.Deg;
        float alpha = TargetAlpha(fov);
        var mid = (a + b) * 0.5f;

        // theta = -0.35 sits behind the attacker's shoulder in a classic 3/4 two-shot; sweep outward if occluded
        ReadOnlySpan<float> thetas = [-0.35f, -0.20f, -0.50f, 0.0f, -0.65f, 0.25f];
        ReadOnlySpan<float> phis = [16f * CamCore.Deg, 30f * CamCore.Deg];

        var list = new List<Pose>(thetas.Length * phis.Length);
        foreach (float phi in phis)
            foreach (float th in thetas)
                if (EyeOnManifold(a, b, alpha, th, phi, side) is { } eye)
                    list.Add(ShotCore.Lift(ShotCore.FromEye(mid, eye, fov), ground));
        return list;
    }

    /// <summary>Subtended angle (radians) between <paramref name="a"/> and <paramref name="b"/> as seen from <paramref name="eye"/> (for verification).</summary>
    public static float SubtendedAngle(Vector3 eye, Vector3 a, Vector3 b)
    {
        var va = a - eye;
        var vb = b - eye;
        float la = va.Length(), lb = vb.Length();
        if (la < 1e-5f || lb < 1e-5f) return 0f;
        return MathF.Acos(Math.Clamp(Vector3.Dot(va, vb) / (la * lb), -1f, 1f));
    }
}
