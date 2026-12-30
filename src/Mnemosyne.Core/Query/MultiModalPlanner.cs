using System.Numerics;

namespace Mnemosyne.Core;

public enum TravelMode { Walk, Fly }

public sealed record PathLeg(TravelMode Mode, List<Vector3> Waypoints, float Length, float Seconds);

public sealed record TravelPlan(List<PathLeg> Legs, float TotalSeconds, string Summary)
{
    /// <summary>Every waypoint in order, legs joined at their shared transition points.</summary>
    public List<Vector3> Flatten()
    {
        var all = new List<Vector3>();
        foreach (var leg in Legs)
            foreach (var w in leg.Waypoints)
                if (all.Count == 0 || Vector3.DistanceSquared(all[^1], w) > 0.01f)
                    all.Add(w);
        return all;
    }
}

// PLAN milestone 11: decide the travel MODE instead of making the caller pick. Compares a
// pure ground route against an air-assisted one (walk out -> mount -> fly -> land -> walk in)
// on TIME, using the speeds calibrated from real play, and returns typed legs.
// The cave case falls out naturally: air directly above an indoor goal is blocked, so the
// landing lands on the surface and the tail walk routes in through the actual entrance.
public sealed class MultiModalPlanner(MeshPathfinder ground, FlightPathfinder? flight)
{
    /// <summary>How far below an airborne start to look for the ground the backbone runs on.
    /// Generous: cruising altitude over a valley is a long way up.</summary>
    public const float GroundSnapHeight = 200f;

    public const float MountSeconds = 3.0f;    // summon animation, roughly
    public const float DismountSeconds = 1.0f;
    private const float AscendStep = 4f;
    private const float MinClearHeight = 8f;   // ground clutter band you rise through anyway
    private const float LowRoofHeight = 3f;    // a landing checks for awnings and canopies from here
    private const float LowRoofStep = 1f;
    private const float LandingRoom = 2f;      // open space a mount needs on every side to come down
    private const float LandingSlide = 15f;    // how far short of the goal a landing may move for one
    private const float CounterReach = 5f;     // how far beside a roofed-over pocket to stop: across a shop counter
    private const float CruiseHeight = 32f;    // altitude the flight legs use

    /// <summary>Why the air-assisted option was rejected (diagnostics).</summary>
    public string AirReason { get; private set; } = "";

    /// <summary>Where a trip to <paramref name="to"/> should really end. A target in a closed pocket
    /// has no ground route to land along, so the flight went for the exact spot and ended on what
    /// was over it: the canopy of a merchant's stall (Camp Dragonhead, 2026-12-21). Stop beside it
    /// instead, as near as <paramref name="tolerance"/> allows - and under a roof at a counter's
    /// reach even when the caller allows less, because the exact spot cannot be flown to anyway
    /// (Wineport's merchant, 2026-12-24).</summary>
    public Vector3 Destination(Vector3 from, Vector3 to, float tolerance, IReadOnlyList<OverrideLink> links)
    {
        var range = HasClearSky(to, LowRoofHeight) ? tolerance : MathF.Max(tolerance, CounterReach);
        return range > 0 && ground.ApproachPoint(from, to, range, links) is { } beside ? beside : to;
    }

    public TravelPlan? Plan(Vector3 from, Vector3 to, float groundSpeed, float flySpeed,
        IReadOnlyList<OverrideLink> links)
    {
        groundSpeed = MathF.Max(groundSpeed, 0.5f);
        flySpeed = MathF.Max(flySpeed, 0.5f);

        // option A: stay on the ground
        TravelPlan? walkPlan = null;
        var walkLeg = TryWalkLeg(from, to, links, groundSpeed);
        if (walkLeg is { } leg)
            walkPlan = new([leg], leg.Seconds, $"walk {leg.Length:f0}m");

        // option B: air-assisted
        var airPlan = PlanAirAssisted(from, to, walkLeg, groundSpeed, flySpeed, links);

        if (walkPlan == null && airPlan == null)
            return null;
        if (walkPlan == null)
            return airPlan;
        if (airPlan == null)
            return walkPlan;
        return airPlan.TotalSeconds < walkPlan.TotalSeconds ? airPlan : walkPlan;
    }

    // Uses the ground route as the backbone and replaces its middle with flight: walk until
    // the sky opens, fly the long haul, land at the last open-sky point on the route, walk the
    // rest. The tail is therefore a segment of an already-valid ground path - and the
    // cave/indoor case falls out for free, because the sky is closed near such goals so the
    // landing point slides back along the route to the entrance.
    private TravelPlan? PlanAirAssisted(Vector3 from, Vector3 to, PathLeg? walkLeg,
        float groundSpeed, float flySpeed, IReadOnlyList<OverrideLink> links)
    {
        if (flight == null)
        {
            AirReason = "no flight volume";
            return null;
        }

        // No ground route: land along the target's own side of the gap, or failing that fly gate to gate.
        var arrival = walkLeg == null ? ArrivalRoute(from, to, links) : null;
        var route = walkLeg?.Waypoints ?? arrival ?? [from, to];
        // Under a roof the flight cannot leave: the way out on foot comes first, and the gap after it.
        var wayOut = walkLeg == null ? WayOut(from, to, links) : null;
        var gapIdx = 0;
        if (wayOut != null)
        {
            gapIdx = wayOut.Count - 1;
            route = [.. wayOut, .. route.Skip(1)];
        }
        int takeoffIdx = -1, landingIdx = -1;
        for (int i = gapIdx; i < route.Count; ++i)
            if (HasClearSky(route[i]))
            {
                takeoffIdx = i;
                break;
            }
        for (int i = route.Count - 1; i >= 0; --i)
            if (HasClearSky(route[i]))
            {
                landingIdx = i;
                break;
            }
        if (takeoffIdx < 0 || landingIdx <= takeoffIdx || arrival != null && takeoffIdx > gapIdx)
        {
            AirReason = takeoffIdx < 0 ? "no open sky along the route" : "open sky at only one point";
            return null;
        }

        // Open sky is judged from the clutter band up, and a tent's canopy hangs below that: a
        // flight to the merchant under it ended on its roof, unable to dismount (Camp Dragonhead,
        // 2026-12-21). Land a little earlier on the route instead, clear of the canopy - and of its
        // edge, which caught a mount coming down right beside it (Buscarron's Druthers, 2026-12-24).
        // With no such room nearby, open sky over the point itself still beats landing on a roof.
        var firstLanding = arrival != null ? gapIdx + 1 : takeoffIdx; // an arrival route's first stretch is the gap itself
        if ((walkLeg != null || arrival != null) && !HasLandingRoom(route[landingIdx])
            && (LandingBefore(route, firstLanding, landingIdx, HasLandingRoom)
                ?? (HasClearSky(route[landingIdx], LowRoofHeight) ? null
                    : LandingBefore(route, firstLanding, landingIdx, p => HasClearSky(p, LowRoofHeight)))) is { } early)
        {
            route = [.. route[..early.Index], early.Point, .. route[early.Index..]];
            landingIdx = early.Index;
        }

        var takeoffGround = route[takeoffIdx];
        var landingGround = route[landingIdx];
        var air = flight.FindPath(takeoffGround + new Vector3(0, CruiseHeight, 0),
            landingGround + new Vector3(0, CruiseHeight, 0), out var partial);
        if (partial || air.Count < 2)
        {
            AirReason = $"no air route ({flight.LastOutcome})";
            return null;
        }

        var legs = new List<PathLeg>();
        float seconds = MountSeconds + DismountSeconds;

        if (takeoffIdx > 0) // walk to the first spot with open sky
        {
            var head = MakeLeg(TravelMode.Walk, route.GetRange(0, takeoffIdx + 1), groundSpeed);
            legs.Add(head);
            seconds += head.Seconds;
        }

        List<Vector3> flightPoints = [takeoffGround, .. air, landingGround]; // climb, cruise, descend
        var flyLeg = MakeLeg(TravelMode.Fly, flightPoints, flySpeed);
        legs.Add(flyLeg);
        seconds += flyLeg.Seconds;

        float tailLength = 0;
        if (landingIdx < route.Count - 1) // walk the remainder of the ground route
        {
            var tail = MakeLeg(TravelMode.Walk, route.GetRange(landingIdx, route.Count - landingIdx), groundSpeed);
            legs.Add(tail);
            seconds += tail.Seconds;
            tailLength = tail.Length;
        }

        float headLength = legs.Where(l => l.Mode == TravelMode.Walk).Sum(l => l.Length) - tailLength;
        var summary = (headLength > 1 ? $"walk {headLength:f0}m + " : "")
            + $"mount + fly {flyLeg.Length:f0}m"
            + (tailLength > 1 ? $" + walk {tailLength:f0}m" : "");
        return new(legs, seconds, summary);
    }

    // The start, then the walk in to the target from the nearest ground to the start that joins it. Ground
    // in two halves (Eastern La Noscea) left a far flight to a merchant indoors only the roof to aim at.
    private List<Vector3>? ArrivalRoute(Vector3 from, Vector3 to, IReadOnlyList<OverrideLink> links)
    {
        if (ground.FindWalkPath(to, from, links) is not { Partial: true, Waypoints: [.., var near] })
            return null;
        return ground.FindWalkPath(near, to, links) is { Partial: false, Waypoints.Count: >= 2 } walk
            ? [from, .. walk.Waypoints] : null;
    }

    // On foot from under a roof to the first spot with room to take off, when the target cannot be walked
    // to and the flight finds no way out by itself. Null when neither is needed or there is no such spot.
    // Flights from Wineport's roofed terrace to the far half of the zone went nowhere (2026-12-30).
    private List<Vector3>? WayOut(Vector3 from, Vector3 to, IReadOnlyList<OverrideLink> links)
    {
        if (HasClearSky(from) || flight!.FindPath(from, to, out _).Count >= 2
            || !ground.TryNearestGround(from, MinClearHeight, out var start)
            || ground.FindWalkPath(start, to, links) is not { Waypoints: { Count: >= 2 } walk })
            return null;
        return FirstAlong(walk, HasLandingRoom) ?? FirstAlong(walk, p => HasClearSky(p));
    }

    // The route as far as its first clear point, that point included.
    private static List<Vector3>? FirstAlong(List<Vector3> route, Func<Vector3, bool> clear)
    {
        for (var i = 1; i < route.Count; ++i)
        {
            var length = Vector3.Distance(route[i - 1], route[i]);
            for (var d = 0f; d < length; d += 0.5f)
            {
                var p = Vector3.Lerp(route[i - 1], route[i], d / length);
                if (clear(p))
                    return [.. route[..i], p];
            }
        }
        return null;
    }

    // The last point on the route before the landing that is clear, looking back no further than
    // LandingSlide; Index is where it goes into the route.
    private static (int Index, Vector3 Point)? LandingBefore(List<Vector3> route, int takeoffIdx, int landingIdx,
        Func<Vector3, bool> clear)
    {
        var back = 0f;
        for (var i = landingIdx; i > takeoffIdx; --i)
        {
            var length = Vector3.Distance(route[i], route[i - 1]);
            for (var d = 0.5f; d < length; d += 0.5f)
            {
                if (back + d > LandingSlide)
                    return null;
                var p = Vector3.Lerp(route[i], route[i - 1], d / length);
                if (clear(p))
                    return (i, p);
            }
            back += length;
        }
        return null;
    }

    // Nothing overhead at p, nor within a mount's reach on any side of it.
    private bool HasLandingRoom(Vector3 p)
    {
        if (!HasClearSky(p, LowRoofHeight))
            return false;
        for (var i = 0; i < 8; ++i)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.PI / 4);
            if (!HasClearSky(p + new Vector3(cos * LandingRoom, 0, sin * LandingRoom), LowRoofHeight))
                return false;
        }
        return true;
    }

    // is the sky above p open from `lowest` (the clutter band) up to cruise altitude?
    private bool HasClearSky(Vector3 p, float lowest = MinClearHeight)
    {
        if (flight == null)
            return false;
        for (float h = lowest; h <= CruiseHeight; h += h < MinClearHeight ? LowRoofStep : AscendStep)
        {
            if (h < MinClearHeight)
            {
                if (!flight.Nav.IsEmptyAt(p + new Vector3(0, h, 0)))
                    return false;
                continue;
            }
            int leaf = flight.Nav.LeafAt(p + new Vector3(0, h, 0));
            if (leaf < 0 || flight.Nav.Nodes[leaf].State != FlightNav.StateEmpty)
                return false;
        }
        return true;
    }

    // A complete walk leg, or null when the goal isn't reachable on foot. Note the
    // degenerate case: two points inside the SAME polygon produce a single-waypoint
    // straight path - that's a success (a straight line within one convex poly is safe),
    // not a failure, and rejecting it once threw away otherwise-valid air routes.
    private PathLeg? TryWalkLeg(Vector3 from, Vector3 to, IReadOnlyList<OverrideLink> links, float groundSpeed)
    {
        var walk = ground.FindWalkPath(from, to, links);
        if (walk is not { Partial: false })
        {
            // The caller is usually already airborne when they ask to fly, so `from` is off
            // the mesh and there is no ground route at all. Without one the backbone collapses
            // to a straight [from, to] line, the landing point has nowhere to slide back to,
            // and the route flies through the front door of the building it should land
            // outside. Snapping to the ground under the start restores the backbone: you are
            // going to land somewhere anyway, so plan the walk from where that would be.
            if (!ground.TryNearestGround(from, GroundSnapHeight, out var landed))
                return null;
            walk = ground.FindWalkPath(landed, to, links);
            if (walk is not { Partial: false })
                return null;
            from = landed;
        }
        var points = walk.Waypoints.Count >= 2 ? walk.Waypoints : [from, to];
        return MakeLeg(TravelMode.Walk, points, groundSpeed);
    }


    private static PathLeg MakeLeg(TravelMode mode, List<Vector3> waypoints, float speed)
    {
        float length = 0;
        for (int i = 1; i < waypoints.Count; ++i)
            length += Vector3.Distance(waypoints[i - 1], waypoints[i]);
        return new(mode, waypoints, length, length / speed);
    }
}
