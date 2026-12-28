using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Mnemosyne.Builder;
using Mnemosyne.Core;
using Navmesh;
using System.Collections.Concurrent;
using System.Numerics;

namespace Mnemosyne.Cli;

// Where could a character walk off a ledge instead of walking round, and how much would it save?
// Offline: simulates the fall off every open edge of a zone's mesh (DropFinder), keeps the drops whose
// walk round is long, links them into the loaded mesh in memory, and routes trips with and without them.
// Nothing is written and the service is not involved.
//
// Only drops between places that already have a walking route are kept: one onto ground with no route
// back could strand the character. Those are counted, not used.
//
// usage: Mnemosyne.Cli drops <zone-substring-or-.navmesh> [--trips=<file of "x,y,z>x,y,z" lines>]
//                            [--max=9] [--save=10] [--penalty=5] [--random=300] [--within=60]
public static class Drops
{
    private const float Spacing = 1f; // between tries along an edge
    private const float Merge = 3f;   // one drop per takeoff-and-landing square this size

    public static int Run(string[] args)
    {
        string? Flag(string name) => args.FirstOrDefault(a => a.StartsWith(name + "="))?[(name.Length + 1)..];
        float Number(string name, float fallback) => float.TryParse(Flag(name), out var v) ? v : fallback;
        if (args.Length < 2 || Probe.ResolveZoneOrReport(args[1]) is not { } entry)
            return 1;
        if (ZoneNames.Lookup(entry.Key)?.Bg is not { Length: > 0 } bg || GamePaths.FindSqpackDir() is not { } sqpack)
        {
            Console.WriteLine("no bg path or game install for this zone");
            return 1;
        }
        float maxDrop = Number("--max", 9), minSaving = Number("--save", 10), penalty = Number("--penalty", 5);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var mesh = Probe.LoadServed(entry.Path, entry.Key);
        var game = new Lumina.GameData(sqpack);
        SceneExtractor.FileReader = path =>
        {
            try { return game.GetFile<Lumina.Data.FileResource>(path)?.Data; }
            catch { return null; }
        };
        NavmeshCustomization.FlyingSupportedResolver = _ => false;
        var finder = new DropFinder(new SceneExtractor(LgbSceneReader.Read(game, bg, 0)));
        Console.WriteLine($"zone: {entry.Key}, {finder.TriangleCount} collision triangles ({clock.Elapsed.TotalSeconds:f0} s)");

        // four game clients share this PC: leave them most of it
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        var walkers = new ThreadLocal<MeshPathfinder>(() => new MeshPathfinder(mesh.Mesh));

        var trips = new List<(string Kind, Vector3 A, Vector3 B)>();
        if (Flag("--trips") is { } file)
            foreach (var line in File.ReadLines(file))
            {
                var ends = line.Split('>').Select(p => p.Split(',').Select(float.Parse).ToArray()).ToArray();
                trips.Add(("logged", new(ends[0]), new(ends[1])));
            }

        // Only ground players walk on: the mesh also covers roofs, rocks and the far side of walls.
        // Home is the logged trips' own ground, or the largest island without any.
        clock.Restart();
        var edges = OpenEdges(mesh.Mesh).ToList();
        var walker = walkers.Value!;
        var homes = trips.Count > 0 ? trips.Select(t => t.A).ToList()
            : Enumerable.Range(0, 30).Select(i => edges[(int)((long)i * edges.Count / 30)].Point).ToList();
        var sample = trips.Count > 0 ? homes : Enumerable.Range(0, 100).Select(i => edges[(int)((long)i * edges.Count / 100)].Point).ToList();
        var home = homes.MaxBy(h => sample.Count(s => walker.SameIsland(h, s)));
        var tries = edges.AsParallel().AsOrdered().WithDegreeOfParallelism(parallel.MaxDegreeOfParallelism)
            .Where(e => walkers.Value!.SameIsland(home, e.Point)).ToList();
        Console.WriteLine($"home {home:f0}: {tries.Count} of {edges.Count} edge points are on its ground ({clock.Elapsed.TotalSeconds:f0} s)");

        clock.Restart();
        var outcomes = new ConcurrentDictionary<string, int>();
        void Count(string what) => outcomes.AddOrUpdate(what, 1, (_, n) => n + 1);
        var landed = new ConcurrentBag<Drop>();
        Parallel.ForEach(tries, parallel, t =>
        {
            var (outcome, drop) = finder.Try(t.Point, t.Out, maxDrop);
            Count(outcome.ToString());
            if (drop == null)
                return;
            // the mesh is a little off the real floor, and stops short of walls
            var (poly, at) = walkers.Value!.NearestOnMesh(drop.Landing, new(0.75f, 0.6f, 0.75f));
            if (poly == 0 || !Reachable(mesh.Mesh, poly))
                Count("  landed off the mesh");
            else
                landed.Add(drop with { Landing = at });
        });
        (int, int, int) Square(Vector3 p) => ((int)MathF.Floor(p.X / Merge), (int)MathF.Floor(p.Y / Merge), (int)MathF.Floor(p.Z / Merge));
        // in a fixed order, so the same zone gives the same drops every run
        var merged = landed.OrderBy(d => d.Takeoff.X).ThenBy(d => d.Takeoff.Z).ThenBy(d => d.Takeoff.Y)
            .OrderBy(d => d.Slides).DistinctBy(d => (Square(d.Takeoff), Square(d.Landing))).ToList();
        Console.WriteLine($"tried ({clock.Elapsed.TotalSeconds:f0} s):");
        foreach (var (what, n) in outcomes.OrderByDescending(o => o.Value))
            Console.WriteLine($"  {n,7} {what}");

        clock.Restart();
        var kept = new ConcurrentBag<(Drop Drop, float Saves)>();
        int nearby = 0, noWay = 0;
        Parallel.ForEach(merged, parallel, d =>
        {
            if (walkers.Value!.FindWalkPath(d.Takeoff, d.Landing, []) is not { Partial: false } round)
                Interlocked.Increment(ref noWay);
            else if (Length(round.Waypoints) - Vector3.Distance(d.Takeoff, d.Landing) is var saves && saves < minSaving)
                Interlocked.Increment(ref nearby);
            else
                kept.Add((d, saves));
        });
        var drops = kept.OrderByDescending(k => k.Saves).ThenBy(k => k.Drop.Takeoff.X).ThenBy(k => k.Drop.Takeoff.Z).ToList();
        Console.WriteLine($"{merged.Count} separate drops ({clock.Elapsed.TotalSeconds:f0} s): {nearby} save under {minSaving:f0} y, "
            + $"{noWay} land where no walking route leads, {drops.Count} kept");
        foreach (var (low, high) in new[] { (0f, 2f), (2f, 4f), (4f, 6f), (6f, 9f), (9f, 1000f) })
            if (drops.Count(k => k.Drop.Height >= low && k.Drop.Height < high) is > 0 and var n)
                Console.WriteLine($"  {n,5} fall {low:f0}-{high:f0} y ({drops.Count(k => !k.Drop.Slides && k.Drop.Height >= low && k.Drop.Height < high)} clean)");
        foreach (var (d, saves) in drops.Take(8))
            Console.WriteLine($"  {d.Takeoff:f1} -> {d.Landing:f1}, {(d.Slides ? "slides" : "falls")} {d.Height:f1} y, walk round {saves:f0} y longer");

        var spots = tries.Select(t => t.Point).ToList();
        var random = new Random(1);
        var within = Number("--within", 60);
        for (int i = 0; i < (int)Number("--random", 300); ++i)
        {
            trips.Add(("random", spots[random.Next(spots.Count)], spots[random.Next(spots.Count)]));
            // and a short one, the length of a walk to a mob or an NPC
            var from = spots[random.Next(spots.Count)];
            var near = spots.Where(p => Vector3.Distance(p, from) is var d && d >= 15 && d <= within).ToList();
            if (near.Count > 0)
                trips.Add(($"random within {within:f0} y", from, near[random.Next(near.Count)]));
        }
        var before = new float?[trips.Count];
        Parallel.For(0, trips.Count, parallel, i =>
        {
            if (walkers.Value!.FindWalkPath(trips[i].A, trips[i].B, []) is { Partial: false } walk)
                before[i] = Length(walk.Waypoints);
        });

        Compare("clean drops only", false);
        Compare("with slides", true);
        return 0;

        // adds these drops to the ones already linked and routes every trip again
        void Compare(string title, bool slides)
        {
            foreach (var (d, _) in drops.Where(k => k.Drop.Slides == slides))
                NavmeshCustomization.LinkPoints(mesh, d.Takeoff, d.Landing, global::Navmesh.Navmesh.AreaId.Shortcut);
            clock.Restart();
            var links = mesh.Links.ToHashSet();
            var filter = new DropCost(penalty);
            var after = new (float Length, int Drops, float Highest)?[trips.Count];
            var linked = new ThreadLocal<MeshPathfinder>(() => new MeshPathfinder(mesh.Mesh)); // after the links: islands are cached
            Parallel.For(0, trips.Count, parallel, i =>
            {
                if (before[i] == null || linked.Value!.FindWalkPath(trips[i].A, trips[i].B, filter) is not { Partial: false } walk)
                    return;
                var used = walk.Waypoints.Zip(walk.Waypoints.Skip(1)).Where(s => links.Contains((s.First, s.Second))).ToList();
                after[i] = (Length(walk.Waypoints), used.Count, used.Count == 0 ? 0 : used.Max(s => s.First.Y - s.Second.Y));
            });

            Console.WriteLine($"{title} ({clock.Elapsed.TotalSeconds:f0} s), each drop counted as {penalty:f0} y extra:");
            foreach (var group in Enumerable.Range(0, trips.Count).GroupBy(i => trips[i].Kind))
            {
                var routed = group.Where(i => before[i] != null).ToList();
                var using_ = routed.Where(i => after[i] is { Drops: > 0 }).ToList();
                var better = using_.Where(i => after[i]!.Value.Length + penalty * after[i]!.Value.Drops < before[i]).ToList();
                float walked = routed.Sum(i => before[i]!.Value), saved = better.Sum(i => before[i]!.Value - after[i]!.Value.Length);
                Console.WriteLine($"  {group.Key}: {routed.Count} of {group.Count()} walkable, {better.Count} shorter with a drop, "
                    + $"{using_.Count - better.Count} took one for nothing, {routed.Count(i => after[i] == null)} lost; "
                    + $"{walked:f0} y walked, {saved:f0} y saved ({(walked > 0 ? saved / walked : 0):p1})");
                foreach (var i in routed.Where(i => after[i] == null))
                    Console.WriteLine($"    lost {trips[i].A:f1} -> {trips[i].B:f1}, was {before[i]:f0} y; search gave up: "
                        + $"{linked.Value!.FindWalkPath(trips[i].A, trips[i].B, filter)?.BudgetExhausted}");
                foreach (var i in better.OrderByDescending(i => before[i] - after[i]!.Value.Length).Take(5))
                    Console.WriteLine($"    {trips[i].A:f0} -> {trips[i].B:f0}: {before[i]:f0} y to {after[i]!.Value.Length:f0} y, "
                        + $"{after[i]!.Value.Drops} drop(s), highest {after[i]!.Value.Highest:f1} y");
            }
        }
    }

    private static float Length(List<Vector3> path) => path.Zip(path.Skip(1), Vector3.Distance).Sum();

    private static bool Reachable(DtNavMesh mesh, long poly)
    {
        mesh.GetTileAndPolyByRefUnsafe(poly, out _, out var p);
        return (p.flags & global::Navmesh.Navmesh.FLAG_UNREACHABLE) == 0;
    }

    /// <summary>Points along every poly edge with nothing joined to it, with the way out.</summary>
    private static IEnumerable<(Vector3 Point, Vector3 Out)> OpenEdges(DtNavMesh mesh)
    {
        for (int t = 0; t < mesh.GetMaxTiles(); ++t)
        {
            var tile = mesh.GetTile(t);
            if (tile?.data?.header == null)
                continue;
            for (int p = 0; p < tile.data.header.polyCount; ++p)
            {
                var poly = tile.data.polys[p];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND || (poly.flags & global::Navmesh.Navmesh.FLAG_UNREACHABLE) != 0)
                    continue;
                var joined = new HashSet<int>();
                for (int l = tile.polyLinks[poly.index]; l != DtNavMesh.DT_NULL_LINK; l = tile.links[l].next)
                    joined.Add(tile.links[l].edge);
                var verts = Enumerable.Range(0, poly.vertCount).Select(i => poly.verts[i] * 3)
                    .Select(v => new Vector3(tile.data.verts[v], tile.data.verts[v + 1], tile.data.verts[v + 2])).ToArray();
                var middle = verts.Aggregate(Vector3.Zero, (a, v) => a + v) / verts.Length;
                for (int e = 0; e < verts.Length; ++e)
                {
                    if (joined.Contains(e))
                        continue;
                    Vector3 a = verts[e], b = verts[(e + 1) % verts.Length];
                    var way = new Vector3(b.Z - a.Z, 0, a.X - b.X);
                    if (way.LengthSquared() < 1e-6f)
                        continue;
                    way = Vector3.Normalize(way);
                    if (Vector3.Dot(way, a - middle) < 0)
                        way = -way;
                    var count = Math.Max(1, (int)(Vector3.Distance(a, b) / Spacing));
                    for (int i = 0; i < count; ++i)
                        yield return (Vector3.Lerp(a, b, (i + 0.5f) / count), way);
                }
            }
        }
    }

    // a drop costs extra, so a route takes one only when it is worth it
    private sealed class DropCost(float penalty) : IDtQueryFilter
    {
        private readonly DtQueryDefaultFilter _inner = new();

        public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly) => _inner.PassFilter(refs, tile, poly);

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly,
            long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly) =>
            _inner.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly)
            + (curPoly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION
                && nextPoly?.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION ? penalty : 0);
    }
}
