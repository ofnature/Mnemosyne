using Navmesh;
using System.Numerics;

namespace Mnemosyne.Builder;

/// <summary>One place a character can walk off a ledge. Slides: the body touched a wall or a slope too
/// steep to stand on along the way, so the landing depends on how the game slides it.</summary>
public sealed record Drop(Vector3 Takeoff, Vector3 Landing, bool Slides)
{
    public float Height => Takeoff.Y - Landing.Y;
}

public enum DropOutcome { Lands, Slides, NoLedge, WalkBlocked, Stuck, TooDeep, TooShallow }

// Walks a character off the edge of the mesh and lets it fall, against the zone's real collision.
//
// The body is a ball of radius 0.5 centred 1.01 above the feet: ground up to 0.51 passes under it and
// anything taller is a wall. That matches the logged walks (routes with steps up to 0.51 y arrived,
// taller ones stalled) and is what MappingTheRealm uses; gravity and the speed kept when walking off an
// edge are its published values too, not yet measured here.
//
// What the body touches while falling pushes it aside, and ground steeper than 55 degrees carries it
// downhill. How the game does either is not measured, so those drops are marked Slides.
public sealed class DropFinder
{
    public const float MinDrop = 0.6f;

    private const float BodyRadius = 0.48f; // a hair under 0.5, so standing against a wall is not a hit
    private const float BodyCentre = 1.01f;
    private const float StepHeight = 0.51f;
    private const float WalkStep = 0.05f;
    private const float WalkReach = 1.5f;   // the mesh ends about a body radius short of the real edge
    private const float WalkOffSpeed = 4.5f;
    private const float Gravity = 30f;
    private const float MaxFallSpeed = 25.1f;
    private const float FallStep = 1 / 60f;
    private const float FallTime = 4f;      // still moving after this: wedged, or sliding along something
    private const float SteepNormal = 0.572f; // cos 55 degrees
    private const float Cell = 2f;

    private readonly record struct Tri(Vector3 A, Vector3 B, Vector3 C);
    private readonly List<Tri> _tris = [];
    private readonly Dictionary<(int, int), List<int>> _grid = [];

    public int TriangleCount => _tris.Count;

    public DropFinder(SceneExtractor scene)
    {
        foreach (var mesh in scene.Meshes.Values)
            foreach (var instance in mesh.Instances)
                foreach (var part in mesh.Parts)
                {
                    var world = part.Vertices.Select(v =>
                    {
                        var w = instance.WorldTransform.TransformCoordinate(v);
                        return new Vector3(w.X, w.Y, w.Z);
                    }).ToArray();
                    foreach (var prim in part.Primitives)
                        if (!prim.Flags.HasFlag(SceneExtractor.PrimitiveFlags.Fishable)) // water holds nobody up
                            Add(new(world[prim.V1], world[prim.V2], world[prim.V3]));
                }
    }

    private void Add(Tri t)
    {
        var min = Vector3.Min(t.A, Vector3.Min(t.B, t.C)) / Cell;
        var max = Vector3.Max(t.A, Vector3.Max(t.B, t.C)) / Cell;
        for (int x = (int)MathF.Floor(min.X); x <= (int)MathF.Floor(max.X); ++x)
            for (int z = (int)MathF.Floor(min.Z); z <= (int)MathF.Floor(max.Z); ++z)
            {
                if (!_grid.TryGetValue((x, z), out var cell))
                    _grid[(x, z)] = cell = [];
                cell.Add(_tris.Count);
            }
        _tris.Add(t);
    }

    /// <summary>Walk from a point on the mesh's edge in a horizontal unit direction, and fall.</summary>
    public (DropOutcome Outcome, Drop? Drop) Try(Vector3 edge, Vector3 direction, float maxDrop)
    {
        if (Ground(edge, edge.Y - 0.6f, edge.Y + 0.6f) is not { } start)
            return (DropOutcome.NoLedge, null);
        var takeoff = edge with { Y = start.Y };

        var feet = takeoff;
        for (var walked = WalkStep; ; walked += WalkStep)
        {
            if (walked > WalkReach)
                return (DropOutcome.NoLedge, null);
            var next = takeoff + direction * walked;
            next.Y = feet.Y;
            var ground = Ground(next, feet.Y - StepHeight, feet.Y + StepHeight);
            if (ground is { } g && !(Steep(g.Normal) && g.Y < feet.Y))
                next.Y = g.Y;
            if (Contact(next) != null || ground is { } up && Steep(up.Normal) && up.Y > feet.Y)
                return (DropOutcome.WalkBlocked, null);
            var falls = ground is not { } under || Steep(under.Normal) && under.Y < feet.Y;
            feet = next;
            if (falls)
                break;
        }

        var slides = false;
        var speed = 0f;
        var heading = direction;
        for (var time = 0f; time < FallTime; time += FallStep)
        {
            if (takeoff.Y - feet.Y > maxDrop)
                return (DropOutcome.TooDeep, null);
            speed = MathF.Min(speed + Gravity * FallStep, MaxFallSpeed);
            var next = feet + heading * (WalkOffSpeed * FallStep) - new Vector3(0, speed * FallStep, 0);
            for (int i = 0; i < 4 && Contact(next) is { } push; ++i)
            {
                next += push;
                slides = true;
            }
            if (Ground(next, MathF.Min(next.Y, feet.Y) - 0.01f, MathF.Max(next.Y, feet.Y) + 0.01f) is { } ground)
            {
                next.Y = ground.Y;
                if (!Steep(ground.Normal))
                {
                    if (Contact(next) != null)
                        return (DropOutcome.Stuck, null);
                    var height = takeoff.Y - next.Y;
                    return height < MinDrop ? (DropOutcome.TooShallow, null)
                        : height > maxDrop ? (DropOutcome.TooDeep, null)
                        : (slides ? DropOutcome.Slides : DropOutcome.Lands, new(takeoff, next, slides));
                }
                slides = true;
                speed = 0;
                heading = Vector3.Normalize(ground.Normal with { Y = 0 });
            }
            feet = next;
        }
        return (DropOutcome.Stuck, null);
    }

    private static bool Steep(Vector3 normal) => normal.Y < SteepNormal;

    /// <summary>The highest surface under a point between two heights.</summary>
    private (float Y, Vector3 Normal)? Ground(Vector3 p, float low, float high)
    {
        (float Y, Vector3 Normal)? best = null;
        if (!_grid.TryGetValue(((int)MathF.Floor(p.X / Cell), (int)MathF.Floor(p.Z / Cell)), out var cell))
            return null;
        foreach (var i in cell)
        {
            var (a, b, c) = _tris[i];
            var d = (b.Z - c.Z) * (a.X - c.X) + (c.X - b.X) * (a.Z - c.Z);
            if (MathF.Abs(d) < 1e-6f)
                continue; // vertical
            var u = ((b.Z - c.Z) * (p.X - c.X) + (c.X - b.X) * (p.Z - c.Z)) / d;
            var v = ((c.Z - a.Z) * (p.X - c.X) + (a.X - c.X) * (p.Z - c.Z)) / d;
            if (u < -1e-4f || v < -1e-4f || u + v > 1.0001f)
                continue;
            var y = u * a.Y + v * b.Y + (1 - u - v) * c.Y;
            if (y < low || y > high || y <= best?.Y)
                continue;
            var normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            best = (y, normal.Y < 0 ? -normal : normal);
        }
        return best;
    }

    /// <summary>The shortest way out of the nearest thing the body, standing here, is inside of.</summary>
    private Vector3? Contact(Vector3 feet)
    {
        Vector3? push = null;
        var nearest = BodyRadius;
        var centre = feet + new Vector3(0, BodyCentre, 0);
        for (int x = (int)MathF.Floor((centre.X - BodyRadius) / Cell); x <= (int)MathF.Floor((centre.X + BodyRadius) / Cell); ++x)
            for (int z = (int)MathF.Floor((centre.Z - BodyRadius) / Cell); z <= (int)MathF.Floor((centre.Z + BodyRadius) / Cell); ++z)
                if (_grid.TryGetValue((x, z), out var cell))
                    foreach (var i in cell)
                    {
                        var t = _tris[i];
                        if (MathF.Min(t.A.Y, MathF.Min(t.B.Y, t.C.Y)) > centre.Y + BodyRadius || MathF.Max(t.A.Y, MathF.Max(t.B.Y, t.C.Y)) < centre.Y - BodyRadius)
                            continue;
                        var away = centre - Closest(centre, t);
                        var distance = away.Length();
                        if (distance >= nearest)
                            continue;
                        nearest = distance;
                        push = distance > 1e-4f ? away / distance * (BodyRadius - distance + 1e-3f) : new Vector3(0, BodyRadius, 0);
                    }
        return push;
    }

    // closest point on a triangle (Ericson, Real-Time Collision Detection 5.1.5)
    private static Vector3 Closest(Vector3 p, Tri t)
    {
        var (a, b, c) = t;
        var ab = b - a;
        var ac = c - a;
        var ap = p - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0)
            return a;
        var bp = p - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3)
            return b;
        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
            return a + ab * (d1 / (d1 - d3));
        var cp = p - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6)
            return c;
        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
            return a + ac * (d2 / (d2 - d6));
        var va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
            return b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6)));
        var denom = 1 / (va + vb + vc);
        return a + ab * (vb * denom) + ac * (vc * denom);
    }
}
