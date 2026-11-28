using DotRecast.Detour;
using System.Numerics;

namespace Mnemosyne.Core;

/// <summary>A one-way ride: run into <see cref="Entry"/>, be set down at <see cref="Exit"/>.</summary>
public readonly record struct TransitHop(Vector3 Entry, Vector3 Exit, float Length, uint Id);

/// <summary>A route that rides. <see cref="Rides"/> holds, per ride, the index of its landing
/// waypoint (the waypoint before it is the trigger) and the hop it uses. <see cref="WalkSeconds"/>
/// is the walking route's time, infinite when the goal cannot be walked to at all.</summary>
public sealed record TransitRoute(List<Vector3> Waypoints, List<(int Landing, uint HopId)> Rides, float Seconds, float WalkSeconds);

/// <summary>
/// The Cosmoliner (Builder.Ziplines) as a network: which landings a character can walk from to
/// which nearby triggers, worked out once per zone (<see cref="Build"/>, a few hundred walk searches,
/// so off the request path) and then planned over per query with a dozen searches
/// (<see cref="Plan"/>).
///
/// <para>Unlike override links, which MeshPathfinder only tries when walking cannot reach the goal,
/// a zipline also competes with a perfectly walkable route, so this weighs time: walking at the
/// caller's ground speed, riding at <see cref="RideSpeed"/>. With a walking route a ride route is
/// kept only when it beats it by <see cref="MinSaving"/>; without one (Sinus Ardorum's regions are
/// joined only by the lines on its mesh) any ride route wins.</para>
/// </summary>
public sealed class TransitPlanner
{
    /// <summary>Yalms a second while carried. Faster than a mount (the user, 2026-11-14; mounted
    /// ground speed is about 9-10 y/s), not measured yet: Ariadne logs each ride's duration to
    /// settle it.</summary>
    public const float RideSpeed = 18f;

    /// <summary>Seconds to board: walking into the box, the game taking over, the set-down.</summary>
    public const float BoardSeconds = 3f;

    /// <summary>A ride route must take at most this share of the walking time.</summary>
    public const float MinSaving = 0.8f;

    /// <summary>How far from a landing the network looks for the next trigger on foot.</summary>
    public const float LinkRadius = 200f;

    /// <summary>Triggers tried from the start, and landings tried toward the goal, nearest first.</summary>
    public const int Candidates = 5;

    /// <summary>A walk that stops this close to a trigger reaches it. Departure pads stand a couple
    /// of yalms above a station's floor, and the mesh does not always climb onto them (Sinus
    /// Ardorum's north stop: the walk ends 3.8 y short at the foot of one pad); the last step is
    /// left to the character. A line that cannot be boarded that way is reported by the follower and
    /// dropped (ZoneService), so a wrong guess costs one attempt.</summary>
    public const float NearMissXZ = 6f;
    public const float NearMissY = 3f;

    /// <summary>How far from a stranded landing pad (horizontally) the walk off it may start.</summary>
    public const float StepOffReach = 8f;

    /// <summary>Triggers this close to a landing are its station's; stepping off is tried only for them.</summary>
    public const float StationReach = 80f;

    public IReadOnlyList<TransitHop> Hops { get; }
    private readonly List<(int To, IReadOnlyList<Vector3> Leg, float Length)>[] _edges;

    private TransitPlanner(IReadOnlyList<TransitHop> hops, List<(int, IReadOnlyList<Vector3>, float)>[] edges)
    {
        Hops = hops;
        _edges = edges;
    }

    /// <summary>The walk legs between lines: from each landing to every trigger within
    /// <see cref="LinkRadius"/> that the mesh (or a near miss) reaches.</summary>
    public static TransitPlanner Build(MeshPathfinder pathfinder, IReadOnlyList<TransitHop> hops, IDtQueryFilter? filter = null)
    {
        var edges = new List<(int, IReadOnlyList<Vector3>, float)>[hops.Count];
        for (int i = 0; i < hops.Count; ++i)
        {
            edges[i] = [];
            List<Vector3>? floor = null; // the landing's step-off points, found on first need
            for (int j = 0; j < hops.Count; ++j)
            {
                if (i == j || Vector3.Distance(hops[i].Exit, hops[j].Entry) > LinkRadius)
                    continue;
                var leg = Walk(pathfinder, hops[i].Exit, hops[j].Entry, filter);
                if (leg == null && Vector3.Distance(hops[i].Exit, hops[j].Entry) <= StationReach)
                {
                    floor ??= StepOffPoints(pathfinder, hops[i].Exit);
                    leg = floor.Select(p => Walk(pathfinder, p, hops[j].Entry, filter)).FirstOrDefault(l => l != null) is { } off
                        ? [hops[i].Exit, .. off]
                        : null;
                }
                if (leg != null)
                    edges[i].Add((j, leg, Length(leg)));
            }
        }
        return new TransitPlanner(hops, edges);
    }

    public int EdgeCount => _edges.Sum(e => e.Count);

    /// <param name="direct">The walking route, or null when the goal cannot be walked to.</param>
    /// <param name="usable">Hops that may be ridden (lines reported as not running are left out).</param>
    public TransitRoute? Plan(MeshPathfinder pathfinder, Vector3 from, Vector3 to, IReadOnlyList<Vector3>? direct,
        float walkSpeed, Func<TransitHop, bool>? usable = null, IDtQueryFilter? filter = null)
    {
        if (Hops.Count == 0 || walkSpeed <= 0)
            return null;
        var walkSeconds = direct is { Count: >= 2 } ? Length(direct) / walkSpeed : float.PositiveInfinity;
        var ok = Enumerable.Range(0, Hops.Count).Select(h => usable?.Invoke(Hops[h]) ?? true).ToArray();
        float Ride(int h) => Hops[h].Length / RideSpeed + BoardSeconds;

        // the start's way onto the network and the network's way to the goal: a few searches each
        var boarding = Enumerable.Range(0, Hops.Count).Where(h => ok[h])
            .OrderBy(h => Vector3.DistanceSquared(from, Hops[h].Entry)).Take(Candidates)
            .Select(h => (h, Leg: Walk(pathfinder, from, Hops[h].Entry, filter))).Where(x => x.Leg != null).ToList();
        var alighting = Enumerable.Range(0, Hops.Count).Where(h => ok[h])
            .OrderBy(h => Vector3.DistanceSquared(to, Hops[h].Exit)).Take(Candidates)
            .Select(h => (h, Leg: Walk(pathfinder, Hops[h].Exit, to, filter))).Where(x => x.Leg != null)
            .ToDictionary(x => x.h, x => x.Leg!);
        if (boarding.Count == 0 || alighting.Count == 0)
            return null;

        // Dijkstra over "landed from hop i"; node Hops.Count is the goal
        int goal = Hops.Count;
        var cost = Enumerable.Repeat(float.PositiveInfinity, goal + 1).ToArray();
        var previous = Enumerable.Repeat(-1, goal + 1).ToArray();
        var legInto = new IReadOnlyList<Vector3>?[goal + 1];
        var open = new PriorityQueue<int, float>();
        foreach (var (h, leg) in boarding)
            Relax(-1, 0, h, Length(leg!) / walkSpeed + Ride(h), leg!);
        var settled = new bool[goal + 1];
        while (open.TryDequeue(out var node, out _))
        {
            if (settled[node])
                continue;
            settled[node] = true;
            if (node == goal)
                break;
            if (alighting.TryGetValue(node, out var home))
                Relax(node, cost[node], goal, Length(home) / walkSpeed, home);
            foreach (var (j, leg, length) in _edges[node])
                if (ok[j])
                    Relax(node, cost[node], j, length / walkSpeed + Ride(j), leg);
        }

        void Relax(int fromNode, float fromCost, int target, float stepCost, IReadOnlyList<Vector3> leg)
        {
            if (fromCost + stepCost >= cost[target])
                return;
            cost[target] = fromCost + stepCost;
            previous[target] = fromNode;
            legInto[target] = leg;
            open.Enqueue(target, cost[target]);
        }

        if (float.IsPositiveInfinity(cost[goal]) || cost[goal] >= walkSeconds * MinSaving)
            return null;

        var chain = new List<int>();
        for (int n = goal; n != -1; n = previous[n])
            chain.Add(n);
        chain.Reverse();

        var waypoints = new List<Vector3>();
        var rides = new List<(int, uint)>();
        foreach (var n in chain)
        {
            var leg = legInto[n]!;
            // a leg starts where the last ride landed, snapped onto the mesh: drop that repeat
            var repeatsLast = waypoints.Count > 0 && leg.Count > 0 && Vector3.Distance(waypoints[^1], leg[0]) < 0.75f;
            waypoints.AddRange(repeatsLast ? leg.Skip(1) : leg);
            if (n == goal)
                continue;
            var hop = Hops[n];
            if (waypoints.Count == 0 || Vector3.Distance(waypoints[^1], hop.Entry) > 0.5f)
                waypoints.Add(hop.Entry); // run all the way into the box, not just onto the mesh beside it
            waypoints.Add(hop.Exit);
            rides.Add((waypoints.Count - 1, hop.Id));
        }
        return new TransitRoute(waypoints, rides, cost[goal], walkSeconds);
    }

    /// <summary>A complete walk, or one that stops within a near miss of a trigger (the last step
    /// onto its pad added).</summary>
    private static IReadOnlyList<Vector3>? Walk(MeshPathfinder pathfinder, Vector3 a, Vector3 b, IDtQueryFilter? filter)
    {
        var walk = pathfinder.FindWalkPath(a, b, filter);
        if (walk is { Partial: false })
            return walk.Waypoints;
        if (walk is not { Waypoints.Count: > 0 } partial)
            return null;
        var end = partial.Waypoints[^1];
        var dx = end.X - b.X;
        var dz = end.Z - b.Z;
        if (dx * dx + dz * dz > NearMissXZ * NearMissXZ || MathF.Abs(end.Y - b.Y) > NearMissY)
            return null;
        return [.. partial.Waypoints, b];
    }

    /// <summary>Where to walk from when the mesh cut a landing pad off from its station. Sinus
    /// Ardorum's east stop sets you down on a pad a yalm above the station floor, past the 0.5 y step,
    /// so a walk from it stayed on the pad's own few yalms. The floor around it: points a few yalms
    /// out and down, one per distinct poly the snap lands on, each within <see cref="StepOffReach"/>
    /// of the pad.</summary>
    private static List<Vector3> StepOffPoints(MeshPathfinder pathfinder, Vector3 landing)
    {
        var points = new List<Vector3>();
        var seen = new HashSet<long> { pathfinder.NearestPolyRef(landing) };
        foreach (var radius in new[] { 2.5f, 4f, 6f })
            foreach (var drop in new[] { 1f, 2.5f })
                for (int k = 0; k < 16; ++k)
                {
                    var angle = k * MathF.Tau / 16;
                    var p = landing + new Vector3(MathF.Sin(angle) * radius, -drop, MathF.Cos(angle) * radius);
                    var (poly, on) = pathfinder.NearestOnMesh(p, new Vector3(0.5f, 3f, 0.5f));
                    if (poly == 0 || !seen.Add(poly))
                        continue;
                    var dx = on.X - landing.X;
                    var dz = on.Z - landing.Z;
                    if (dx * dx + dz * dz <= StepOffReach * StepOffReach && MathF.Abs(on.Y - landing.Y) <= NearMissY)
                        points.Add(on);
                }
        return points;
    }

    private static float Length(IReadOnlyList<Vector3> points)
    {
        var length = 0f;
        for (int i = 1; i < points.Count; ++i)
            length += Vector3.Distance(points[i - 1], points[i]);
        return length;
    }
}
