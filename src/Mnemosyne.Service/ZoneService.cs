using DotRecast.Detour;
using Mnemosyne.Core;
using Mnemosyne.Protocol;
using Navmesh;
using Navmesh.NavVolume;
using System.Numerics;

namespace Mnemosyne.Service;

// Implements the ops from docs/mnemosyne-protocol.md against vnavmesh's mesh cache.
// Zones are loaded on demand and kept warm in a small LRU.
public sealed partial class ZoneService
{
    public const string AppName = "mnemosyne";
    public const string AppVersion = "0.1.0";

    private sealed class LoadedZone
    {
        public required string Key;
        public required DtNavMesh Mesh;
        public required MeshPathfinder Pathfinder;
        public required ZoneOverrides Overrides;
        public required bool HasVolume;
        public required string FastPath;
        public VoxelMap? Volume; // loaded on demand, in the background: never inside a request
        public Task? VolumeLoad; // the in-flight load; a request that finds it running gets meshNotReady
        public VoxelPathfind? VolumeQuery;
        public FlightPathfinder? Flight; // coarse octree planner; VolumeQuery is its fallback
        public readonly object Lock = new();
        public long LastUse;

        /// <summary>Write time of the overrides file this copy was built from. A newer file on
        /// disk means this copy is stale for every client sharing it.</summary>
        public DateTime OverridesStamp;

        // which file this copy came from, and when that file was written: a capture rebuilt by
        // this service, or a built mesh replaced by a capture, has to reach the warm copy too
        public string MeshPath = "";
        public DateTime MeshStamp;

        // What padding steers round: the zone's recorded obstacles, plus the uncarved solids the
        // service finds itself once the background audit has run (StartAutoObstacles).
        public volatile IReadOnlyList<ObstacleShape> PadObstacles = [];

        // The Cosmoliner's lines and the walks between them (TransitPlanner), worked out in the
        // background once the zone loads (StartTransit); null until then, and in zones without one.
        // LinesDown: lines a follower reported as not carrying it - not built yet on that world -
        // left out until the time given.
        public volatile TransitPlanner? Transit;
        public readonly System.Collections.Concurrent.ConcurrentDictionary<uint, DateTime> LinesDown = new();

        // reachableCells floods, keyed by start poly: the component walk is the expensive half
        // of that query, and consumers ask repeatedly from the same spot with different windows.
        // Capped, because a component is a big set of poly refs and a sweeping consumer asks
        // from many places. All access is under Lock, and the whole cache dies with the zone —
        // which is what invalidates it when an override edit reloads the mesh.
        private const int MaxCachedFloods = 4;
        private readonly Dictionary<long, HashSet<long>> _reachFloods = [];
        private readonly Queue<long> _reachFloodOrder = [];

        public HashSet<long> FloodFrom(long startRef, Func<HashSet<long>> compute)
        {
            if (_reachFloods.TryGetValue(startRef, out var hit))
                return hit;

            var computed = compute();
            _reachFloods[startRef] = computed;
            _reachFloodOrder.Enqueue(startRef);
            while (_reachFloodOrder.Count > MaxCachedFloods)
                _reachFloods.Remove(_reachFloodOrder.Dequeue());
            return computed;
        }
    }

    // sized for a fleet: the user runs 4 game clients, potentially in 4 different zones,
    // and the viewer browses a fifth
    private const int MaxLoaded = 10;
    // The Cosmoliner is only asked about walks longer than this: boarding a line for a short hop never pays.
    private const float MinRideRoute = 150f;
    // Ground speed for weighing a ride before any has been calibrated (SpeedTracker), y/s.
    private const float DefaultWalkSpeed = 7f;

    // fly search budget: ~125k nodes/s, so this keeps worst-case fly queries ~1.5s.
    // Exhaustion yields a partial path toward the goal; clients re-query from its end.
    private const int FlyStepBudget = 200_000;
    private static readonly DotRecast.Core.Numerics.RcVec3f SnapExtents = new(5, 5, 5);
    private readonly Dictionary<string, LoadedZone> _zones = [];
    private readonly object _lock = new();
    private readonly IDtQueryFilter _filter = new DtQueryDefaultFilter();

    public Response Handle(Request req, int clientId = 0)
    {
        try
        {
            return req.Op switch
            {
                "hello" => new HelloResponse
                {
                    Id = req.Id,
                    Ok = true,
                    Protocol = MnemosynePipe.ProtocolVersion,
                    App = AppName,
                    Version = AppVersion,
                    MeshVersion = (int)global::Navmesh.Navmesh.Version,
                    ExePath = ServiceBuild.Exe,
                    BuiltAt = ServiceBuild.BuiltAt,
                },
                "listZones" => ListZones(req),
                "zoneStatus" => ZoneStatus(req, clientId),
                "getMesh" => GetMesh(req),
                "findPath" => NoteFailedRoute(FindPath(req, clientId), req, clientId),
                "notifyMeshBuilt" => NotifyMeshBuilt(req),
                "updateGameState" => UpdateGameState(req, clientId),
                "getGameState" => GetGameState(req),
                "nearestPoint" => NearestPoint(req),
                "isPointOnMesh" => IsPointOnMesh(req),
                "pointOnFloor" => PointOnFloor(req),
                "buildBitmap" => BuildBitmap(req),
                "buildZone" => BuildZone(req),
                "reportTraversal" => ReportTraversal(req),
                "reachableCells" => ReachableCells(req),
                "meshNear" => MeshNear(req),
                _ => Error(req, $"unknown op '{req.Op}'"),
            };
        }
        catch (Exception ex)
        {
            return Error(req, ex.Message);
        }
    }

    private static Response Error(Request req, string message, string? result = null) =>
        new() { Id = req.Id, Ok = false, Error = message, Result = result ?? Results.Failed };

    /// <summary>The classified `result` vocabulary (protocol doc, "Classified answers").
    /// A consumer acts on these once instead of disambiguating a bare "no" by experiment.</summary>
    public static class Results
    {
        public const string Ok = "ok";
        public const string TargetOffMesh = "targetOffMesh";
        public const string StartOffMesh = "startOffMesh";
        public const string NoRouteOnMesh = "noRouteOnMesh";
        public const string MeshNotReady = "meshNotReady";
        public const string Unreachable = "unreachable";
        public const string AvoidIgnored = "avoidIgnored";
        /// <summary>A fly route could not reach the goal through the volume, so the remainder
        /// is a walk leg appended to it. The waypoints are complete; the character has to be
        /// on the ground for the tail. Common at doorways, which the volume seals and the mesh
        /// does not - and indoors is not flyable anyway.</summary>
        public const string WalkedTail = "walkedTail";
        /// <summary>A fly request answered with a ground route, because walking it is quicker
        /// once the air detour is costed at the calibrated flight speed. The waypoints are a
        /// walk route - stay on the ground.</summary>
        public const string GroundFaster = "groundFaster";
        /// <summary>The search ran out of its step budget before it could decide, so the
        /// waypoints are the best route found toward the goal and `partial` is true. Distinct
        /// from NoRouteOnMesh, which is a *proof* that no route exists: one is retryable from
        /// the last waypoint, the other will not change until the mesh does.</summary>
        public const string BudgetExhausted = "budgetExhausted";
        /// <summary>Bad request or a fault - not a routing outcome. Kept distinct so a
        /// consumer never retries a malformed call as if the mesh were merely cold.</summary>
        public const string Failed = "failed";
    }

    private static Response ListZones(Request req) => new ListZonesResponse
    {
        Id = req.Id,
        Ok = true,
        Zones = [.. MeshCache.Enumerate().Select(e => new ZoneDto
        {
            CacheKey = e.Key,
            Version = (int)e.Version,
            Customization = e.CustomizationVersion,
            Size = new FileInfo(e.Path).Length,
            Mtime = new FileInfo(e.Path).LastWriteTimeUtc.ToString("O"),
        })],
    };

    // cache keys are filename stems built from game data, but never trust them as paths
    private static string? KeyToPath(string? cacheKey)
    {
        if (string.IsNullOrEmpty(cacheKey) || cacheKey.IndexOfAny(['/', '\\', ':']) >= 0 || cacheKey.Contains(".."))
            return null;
        return Path.Combine(MeshCache.DefaultDirectory, cacheKey + ".navmesh");
    }

    // ---- builder fallback: zones missing from vnavmesh's cache get built from game files ----

    public static string BuiltDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mnemosyne", "built");

    /// <summary>Meshes built from a live scene capture, kept apart from offline builds because
    /// they mean something stronger. A capture is the exact variant a player was standing in -
    /// right festival layers, right shared-group states - and has been shown byte-identical to
    /// vnavmesh's own build of the same key. An offline build is a baseline approximation that
    /// skips festival layers entirely, so the two must not compete on equal terms.</summary>
    public static string CapturedDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mnemosyne", "captured");

    private readonly string? _sqpackDir = GamePaths.FindSqpackDir();
    private readonly object _buildLock = new();

    // -1 when idle, 0..1 while a build runs (vnavmesh's Nav.BuildProgress contract)
    private volatile float _buildProgress = -1;
    public float BuildProgress => _buildProgress;

    // Which key is building right now, if any. Read without the build lock on purpose: the
    // whole point is that a request can find out a build is running *without* waiting for
    // it. A cold build takes tens of seconds; blocking meant every client's next request
    // blew its 10 s timeout and dropped the pipe - four at once, with a fleet.
    private volatile string? _buildingKey;

    public bool IsBuilding(string? cacheKey) =>
        _buildingKey is { } key && (cacheKey == null || key == cacheKey);

    // A zone that cannot be built (missing bg, malformed collision, out of memory) would
    // otherwise be re-kicked by every single request forever. Remember the failure and stop
    // trying for a while - long enough not to thrash, short enough that a fixed install or
    // a game patch gets another go without a service restart.
    private readonly Dictionary<string, long> _buildFailures = [];
    private const long BuildRetryCooldownMs = 5 * 60 * 1000;

    /// <summary>What happened when an op asked for a build. Everything except
    /// <see cref="NotBuildable"/> means "come back later", i.e. meshNotReady.</summary>
    public enum BuildKick
    {
        NotBuildable,   // no game files, no bg path, or it failed recently
        Started,        // a build for this key is now running
        InProgress,     // this key was already building
        Busy,           // a different key is building; this one gets its turn on a later poll
    }

    private static string? BuiltPathFor(string? cacheKey) =>
        KeyToPath(cacheKey) is null ? null : Path.Combine(BuiltDirectory, cacheKey + ".navmesh");

    private static string? CapturedPathFor(string? cacheKey) =>
        KeyToPath(cacheKey) is null ? null : Path.Combine(CapturedDirectory, cacheKey + ".navmesh");

    private static bool IsCurrentMeshFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            var (magic, version, _) = MeshCache.ReadHeader(path);
            return magic == global::Navmesh.Navmesh.Magic && version == global::Navmesh.Navmesh.Version;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // A capture of this exact key beats everything: it is the variant the player was actually
    // in, and matches vnavmesh's own build byte for byte when both exist. vnavmesh's cache is
    // next - a real build of (probably) the same variant. The offline baseline is last, because
    // it skips festival layers and can be missing whole tiles: measured 31 against 41 in Limsa.
    private string? FindZoneFile(string? cacheKey)
    {
        var captured = CapturedPathFor(cacheKey);
        if (captured != null && IsCurrentMeshFile(captured))
            return captured;
        var vnav = KeyToPath(cacheKey);
        if (vnav != null && IsCurrentMeshFile(vnav))
            return vnav;
        var built = BuiltPathFor(cacheKey);
        if (built == null || !IsCurrentMeshFile(built))
            return null;
        if (IsOutdatedBuild(built))
            StartRefresh(cacheKey!, built); // served as it is until the new one lands
        return built;
    }

    // ---- meshes an older builder made, rebuilt on first use ---------------------------------
    // A builder fix reaches only the zones built after it: revision 3's missing fences were in
    // 114 stored meshes (2026-12-21). The rebuild runs beside normal builds and reports no
    // progress, because the zone is served throughout; GetOrLoad picks up the new file.
    private string? _refreshingKey;

    private static bool IsOutdatedBuild(string builtPath) =>
        StoredRevision(builtPath) < Mnemosyne.Builder.ZoneBuilder.Revision;

    private void StartRefresh(string cacheKey, string builtPath)
    {
        if (_sqpackDir is not { } sqpack || ZoneNames.Lookup(cacheKey)?.Bg is not { Length: > 0 } bgPath)
            return;
        lock (_buildLock)
        {
            if (_refreshingKey != null || !IsOutdatedBuild(builtPath)
                || (_buildFailures.TryGetValue(cacheKey, out var failedAt) && Environment.TickCount64 - failedAt < BuildRetryCooldownMs))
                return;
            _refreshingKey = cacheKey;
        }
        new Thread(() =>
        {
            try
            {
                Console.WriteLine($"'{cacheKey}': built by an older builder - rebuilding, serving the old mesh meanwhile");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var navmesh = Mnemosyne.Builder.ZoneBuilder.BuildAuto(sqpack, bgPath);
                DropCopies([builtPath]);
                SaveMesh(navmesh, builtPath);
                Console.WriteLine($"rebuilt '{cacheKey}' in {sw.Elapsed.TotalSeconds:f1} s -> {builtPath}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"rebuild failed for '{cacheKey}': {ex.Message} - still serving the old mesh");
                lock (_buildLock)
                    _buildFailures[cacheKey] = Environment.TickCount64;
            }
            finally
            {
                lock (_buildLock)
                    _refreshingKey = null;
            }
        }) { IsBackground = true, Name = $"refresh {cacheKey}" }.Start();
    }

    /// <summary>Remove copies of outdated builds from vnavmesh's cache. Ariadne once seeded our
    /// builds there, and that cache outranks the built store, so a copy would hide the rebuild
    /// for good. Run before serving, while the outdated originals are still there to compare.</summary>
    public static void DropOutdatedCopies()
    {
        if (Directory.Exists(BuiltDirectory))
            DropCopies(Directory.GetFiles(BuiltDirectory, "*.navmesh").Where(IsOutdatedBuild));
    }

    private static void DropCopies(IEnumerable<string> builds)
    {
        if (!Directory.Exists(MeshCache.DefaultDirectory))
            return;
        var originals = builds.ToLookup(p => new FileInfo(p).Length);
        if (originals.Count == 0)
            return;
        foreach (var file in new DirectoryInfo(MeshCache.DefaultDirectory).GetFiles("*.navmesh"))
        {
            if (!originals.Contains(file.Length))
                continue;
            try
            {
                var bytes = File.ReadAllBytes(file.FullName);
                if (!originals[file.Length].Any(p => File.ReadAllBytes(p).AsSpan().SequenceEqual(bytes)))
                    continue;
                file.Delete();
                Console.WriteLine($"dropped '{file.Name}' from vnavmesh's cache: a copy of an outdated build");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"could not drop '{file.Name}' from vnavmesh's cache: {ex.Message}");
            }
        }
    }

    private static void SaveMesh(global::Navmesh.Navmesh navmesh, string path)
    {
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
        using (var writer = new BinaryWriter(stream))
            navmesh.Serialize(writer);
        File.Move(temp, path, true);
        File.WriteAllText(RevisionPathFor(path), Mnemosyne.Builder.ZoneBuilder.Revision.ToString());
    }

    /// <summary>Start a build for this key if one is possible and none is running, and
    /// return immediately. Callers answer "meshNotReady" and poll zoneStatus; nothing waits
    /// on a build.</summary>
    private BuildKick KickBuild(string cacheKey, SceneCaptureDto? scene = null)
    {
        if (_sqpackDir == null)
            return BuildKick.NotBuildable;
        if (scene == null && ZoneNames.Lookup(cacheKey)?.Bg is not { Length: > 0 })
            return BuildKick.NotBuildable;
        lock (_buildLock)
        {
            if (_buildingKey != null)
                return _buildingKey == cacheKey ? BuildKick.InProgress : BuildKick.Busy;
            // a capture overrides both the cooldown and the "already built" shortcut: the
            // caller is telling us the file on disk is the wrong variant
            if (scene == null && _buildFailures.TryGetValue(cacheKey, out var failedAt))
            {
                if (Environment.TickCount64 - failedAt < BuildRetryCooldownMs)
                    return BuildKick.NotBuildable;
                _buildFailures.Remove(cacheKey);
            }
            if (scene == null && IsCurrentMeshFile(BuiltPathFor(cacheKey)!))
                return BuildKick.NotBuildable; // finished while we were being asked
            _buildingKey = cacheKey;
            _buildProgress = 0;
        }
        // long-running and CPU-bound: its own thread, never a pool thread
        new Thread(() => RunBuild(cacheKey, scene)) { IsBackground = true, Name = $"build {cacheKey}" }.Start();
        return BuildKick.Started;
    }

    private void RunBuild(string cacheKey, SceneCaptureDto? scene)
    {
        string? built = null;
        try
        {
            built = BuildNow(cacheKey, scene);
        }
        finally
        {
            lock (_buildLock)
            {
                if (built == null)
                    _buildFailures[cacheKey] = Environment.TickCount64;
                _buildingKey = null;
                _buildProgress = -1;
            }
        }
    }

    // builds from game files when possible; returns the built file path or null.
    // `scene` is Ariadne's live capture (buildZone) - when present it replaces the offline
    // LGB reconstruction, so the mesh matches the variant the player is actually in.
    private string? BuildNow(string cacheKey, SceneCaptureDto? scene = null)
    {
        if (_sqpackDir == null)
            return null;
        var bgPath = ZoneNames.Lookup(cacheKey)?.Bg;
        if (scene == null && bgPath is not { Length: > 0 })
            return null;
        if (scene != null && bgPath is { Length: > 0 } && CaptureShortfall(scene, bgPath) is { } shortfall)
        {
            // A capture taken while the zone was still loading builds a mesh missing whole floors,
            // and as a capture it outranks the complete offline build (Mount Rokkon, 2026-10-18).
            // Keep a stored capture if there is one, else build from game files.
            var stored = CapturedPathFor(cacheKey)!;
            Console.WriteLine($"'{cacheKey}': capture refused - {shortfall}; "
                + (File.Exists(stored) ? "keeping the stored capture" : "building from game files instead"));
            if (File.Exists(stored))
                return stored;
            scene = null;
        }
        var builtPath = (scene != null ? CapturedPathFor(cacheKey) : BuiltPathFor(cacheKey))!;
        Directory.CreateDirectory(Path.GetDirectoryName(builtPath)!);
        {
            // a capture is always worth building: it describes a variant no file on disk does
            if (scene == null && IsCurrentMeshFile(builtPath))
                return builtPath; // raced with another request
            try
            {
                var source = scene != null
                    ? $"a live capture ({scene.InstanceCount} instances, {scene.FestivalLayers.Length} festival layers)"
                    : $"game files ({bgPath})";
                Console.WriteLine($"building '{cacheKey}' from {source}...");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                _buildProgress = 0;
                var navmesh = scene != null
                    ? Mnemosyne.Builder.ZoneBuilder.BuildCaptured(_sqpackDir, scene, bgPath,
                        (done, total) => _buildProgress = total > 0 ? (float)done / total : 0)
                    : Mnemosyne.Builder.ZoneBuilder.BuildAuto(_sqpackDir, bgPath!,
                    (done, total) => _buildProgress = total > 0 ? (float)done / total : 0);
                Directory.CreateDirectory(BuiltDirectory);
                SaveMesh(navmesh, builtPath);
                Console.WriteLine($"built '{cacheKey}' in {sw.Elapsed.TotalSeconds:f1} s -> {builtPath}");
                return builtPath;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"build failed for '{cacheKey}': {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>A live capture holding under this share of the collision meshes the zone's layout
    /// files place is one taken before the zone finished loading. Measured over 44 logged captures
    /// (2026-10-18): the known-bad ones held 0-53%, every good one 94% or more.</summary>
    private const float MinCaptureMeshShare = 0.75f;

    /// <summary>Why a capture is too incomplete to build, or null when it is fine (or the layout
    /// cannot be read to judge it).</summary>
    private string? CaptureShortfall(SceneCaptureDto scene, string bgPath)
    {
        try
        {
            // its own GameData: this runs on the build thread, the shared one serves requests
            var (_, layoutMeshes) = Mnemosyne.Builder.ZoneBuilder.LayoutCounts(new Lumina.GameData(_sqpackDir!), bgPath);
            var captured = scene.MeshPaths.Length;
            if (layoutMeshes == 0 || captured >= layoutMeshes * MinCaptureMeshShare)
                return null;
            return $"it holds {captured} of the {layoutMeshes} collision meshes the zone's layout places "
                + $"({100f * captured / layoutMeshes:f0}%), so it was taken before the zone finished loading";
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException)
        {
            return null; // unreadable layout: build the capture as before
        }
    }

    // ---- would a capture change this mesh? ------------------------------------------------
    // Each mesh this service writes records the builder revision beside it; vnavmesh's files and
    // our older ones have none (revision 0). A fix since a file's revision that applies to its
    // zone means a live capture would build something different - that is what lights Ariadne's
    // "Capture zone" button. One fix so far: revision 2's navimesh scaffold.
    private readonly Lazy<Lumina.GameData?> _game = new(() =>
        GamePaths.FindSqpackDir() is { } dir ? new Lumina.GameData(dir) : null);
    private readonly Dictionary<string, (DateTime Stamp, string? Reason)> _recapture = [];

    private static string RevisionPathFor(string meshPath) => meshPath + ".rev";

    private static int StoredRevision(string meshPath)
    {
        try
        {
            return File.Exists(RevisionPathFor(meshPath)) && int.TryParse(File.ReadAllText(RevisionPathFor(meshPath)).Trim(), out var r) ? r : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private string? RecaptureReason(string cacheKey, string meshPath)
    {
        var stamp = File.GetLastWriteTimeUtc(meshPath);
        lock (_recapture)
            if (_recapture.TryGetValue(meshPath, out var known) && known.Stamp == stamp)
                return known.Reason;

        string? reason = null;
        // a zone's customization changed since this mesh was built (Eulmore's step height,
        // 2026-10-02): the header records the version it was built with
        if (ZoneNames.Lookup(cacheKey)?.Bg is { Length: > 0 } zoneBg && _game.Value is { } zoneGame)
        {
            try
            {
                var (_, _, builtWith) = MeshCache.ReadHeader(meshPath);
                var territory = Mnemosyne.Builder.ZoneBuilder.TerritoryIdFor(zoneGame, zoneBg);
                var current = global::Navmesh.NavmeshCustomizationRegistry.ForTerritory(territory).Version;
                if (territory != 0 && builtWith != current)
                    reason = $"built with this zone's customization v{builtWith}; it is now v{current}";
            }
            catch (IOException)
            {
                // being rewritten: the next poll asks again
            }
        }
        if (reason == null && StoredRevision(meshPath) < 2 && ZoneNames.Lookup(cacheKey)?.Bg is { Length: > 0 } bg && _game.Value is { } game)
        {
            try
            {
                var scaffold = Mnemosyne.Builder.NavimeshScaffold.Find(game, bg).Count;
                if (scaffold > 0)
                    reason = $"built before navimesh scaffold was left out ({scaffold} collider(s) here)";
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                // unreadable layout: nothing to say either way
            }
        }
        if (reason == null && StoredRevision(meshPath) < 4)
            reason = "built before shallow water and step heights were fixed (logs and ledges it walks into)";
        lock (_recapture)
            _recapture[meshPath] = (stamp, reason);
        return reason;
    }

    private Response ZoneStatus(Request req, int clientId = 0)
    {
        var vnavPath = KeyToPath(req.CacheKey);
        if (vnavPath == null)
            return Error(req, "cacheKey required");
        // a current-version file (vnavmesh's or our built fallback) counts as cached
        var file = FindZoneFile(req.CacheKey);
        if (file != null)
        {
            var (_, version, customization) = MeshCache.ReadHeader(file);
            return new ZoneStatusResponse
            {
                Id = req.Id,
                Ok = true,
                Status = "cached",
                Version = (int)version,
                Customization = customization,
                Recapture = RecaptureReason(req.CacheKey!, file),
                Progress = BuildProgress,
                Building = BuildProgress >= 0,
                PathfindInProgress = PathfindQueued(clientId) > 0,
                PathfindNumQueued = PathfindQueued(clientId),
            };
        }
        if (File.Exists(vnavPath))
        {
            try
            {
                var (_, version, customization) = MeshCache.ReadHeader(vnavPath);
                return new ZoneStatusResponse { Id = req.Id, Ok = true, Status = "stale", Version = (int)version,
                    Customization = customization, Progress = BuildProgress, Building = BuildProgress >= 0,
                    PathfindInProgress = PathfindQueued(clientId) > 0, PathfindNumQueued = PathfindQueued(clientId) };
            }
            catch (IOException)
            {
                return new ZoneStatusResponse { Id = req.Id, Ok = true, Status = "stale" };
            }
        }
        return new ZoneStatusResponse
        {
            Id = req.Id,
            Ok = true,
            // "building" is a distinct status, not a flavour of missing: it tells a polling
            // client to keep waiting rather than to kick a build of its own.
            Status = IsBuilding(req.CacheKey) ? "building" : "missing",
            Progress = BuildProgress,
            Building = IsBuilding(req.CacheKey),
            PathfindInProgress = PathfindQueued(clientId) > 0,
            PathfindNumQueued = PathfindQueued(clientId),
        };
    }

    // ---- overrides baked into served files -----------------------------------------------
    // Ariadne's open design question, answered "bake" (protocol doc). A seeded vnavmesh cache
    // then carries the curated mesh too, so hand edits work during the transition rather than
    // only after the replacement. The viewer keeps applying overrides in memory for live
    // editing; this is the on-disk form for everyone else.

    public static string ServedDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mnemosyne", "served");

    private readonly object _bakeLock = new();

    /// <summary>The path to hand out for this zone: the source file when it has no overrides,
    /// otherwise a baked copy, rebuilt whenever the source or the overrides move ahead of it.</summary>
    private string BakeOverrides(string cacheKey, string sourcePath)
    {
        var overrides = OverrideStore.Load(cacheKey);
        // Obstacles are a pathfinding input, not a mesh edit - the padding pass reads them and
        // the mesh is deliberately left alone. A zone carrying only obstacles has nothing to
        // bake, and baking it would copy the file to produce a byte-identical result, then hand
        // that copy out in place of a capture that had been verified against vnavmesh.
        if (overrides.FlagEdits.Count == 0 && overrides.Links.Count == 0 && overrides.PruneSeed == null)
            return sourcePath;

        var bakedPath = Path.Combine(ServedDirectory, cacheKey + ".navmesh");
        var overridePath = Path.Combine(OverrideStore.Directory, OverrideStore.BgKey(cacheKey) + ".json");
        lock (_bakeLock)
        {
            try
            {
                if (IsCurrentMeshFile(bakedPath))
                {
                    var baked = File.GetLastWriteTimeUtc(bakedPath);
                    var sourceFresh = File.GetLastWriteTimeUtc(sourcePath) > baked;
                    var editsFresh = File.Exists(overridePath) && File.GetLastWriteTimeUtc(overridePath) > baked;
                    if (!sourceFresh && !editsFresh)
                        return bakedPath;
                }

                var mesh = MeshCache.Load(sourcePath);
                var changed = OverrideStore.Apply(mesh.Mesh, overrides);
                Directory.CreateDirectory(ServedDirectory);
                var temp = bakedPath + ".tmp";
                using (var stream = File.Create(temp))
                using (var writer = new BinaryWriter(stream))
                    mesh.Serialize(writer);
                File.Move(temp, bakedPath, true);
                Console.WriteLine($"baked {changed} override edits into '{cacheKey}' -> {bakedPath}");
                return bakedPath;
            }
            catch (Exception ex)
            {
                // a failed bake must not cost the consumer its mesh - serve the raw one
                Console.WriteLine($"bake failed for '{cacheKey}': {ex.Message} - serving the unbaked file");
                return sourcePath;
            }
        }
    }

    private Response GetMesh(Request req)
    {
        if (KeyToPath(req.CacheKey) == null)
            return Error(req, "cacheKey required");
        var file = FindZoneFile(req.CacheKey);
        if (file == null)
            return KickBuild(req.CacheKey!) != BuildKick.NotBuildable
                ? Error(req, "building", Results.MeshNotReady)
                : Error(req, "missing (and not buildable)");
        file = BakeOverrides(req.CacheKey!, file);
        var (_, version, customization) = MeshCache.ReadHeader(file);
        return new GetMeshResponse
        {
            Id = req.Id,
            Ok = true,
            Path = Path.GetFullPath(file),
            Version = (int)version,
            Customization = customization,
            Size = new FileInfo(file).Length,
        };
    }

    // ---- which requests fail, and for whom -------------------------------------------------
    // Ariadne logs a failed route as its result alone, so a burst of 50 "targetOffMesh" a second in
    // a dungeon could not be traced to what was asked for or who asked (The Burn, 2026-09-28: 564 of
    // them, from four possible callers). The service is the one place that sees every request with
    // its `to` and its connection. Logged once per client, result and yalm-rounded target per 10 s,
    // so a per-frame loop shows up as a handful of lines naming the points it keeps asking about.
    private readonly Dictionary<(int Client, string Result, int X, int Y, int Z), long> _failedRouteSeen = [];
    private const long FailedRouteQuietMs = 10_000;

    private Response NoteFailedRoute(Response response, Request req, int clientId)
    {
        if (response is FindPathResponse { Partial: false } walked && walked.Result is null or Results.Ok or Results.AvoidIgnored)
            NoteDetour(walked, req, clientId);
        if (response is not FindPathResponse route || (route.Result is null or Results.Ok && !route.Partial))
            return response;
        if (req.To is not { Length: 3 } to || req.From is not { Length: 3 } from)
            return response;

        var result = route.Result ?? (route.Partial ? "partial" : "failed");
        if (route.Partial && result == Results.Ok)
            result = "partial";
        var key = (clientId, result, (int)MathF.Round(to[0]), (int)MathF.Round(to[1]), (int)MathF.Round(to[2]));
        var now = Environment.TickCount64;
        lock (_failedRouteSeen)
        {
            if (_failedRouteSeen.TryGetValue(key, out var last) && now - last < FailedRouteQuietMs)
                return response;
            _failedRouteSeen[key] = now;
            if (_failedRouteSeen.Count > 4096)
                _failedRouteSeen.Clear();
        }

        string? who;
        lock (_gameStateLock)
            who = _gameStates.TryGetValue(clientId, out var state) ? state.Character : null;
        static string P(float[] v) => $"({v[0]:f1}, {v[1]:f1}, {v[2]:f1})";
        Console.WriteLine($"findPath [{result}] {who ?? $"client {clientId}"}: {P(from)} -> {P(to)}"
            + (route.Nearest is { Length: 3 } n ? $", nearest {P(n)}" : "")
            + (route.Waypoints is { Length: > 0 } w ? $", ends {P(w[^1])}" : "")
            + $" [{req.CacheKey}]");
        return response;
    }

    // ---- routes that wander -----------------------------------------------------------------
    // A route that succeeds is never logged, so "it walked a giant U to reach a mob" (Korha,
    // Hydatos, 2026-12-12) left nothing to replay: Ariadne writes no log to disk on three of the
    // four clients. A walking route over 1.25x the straight line plus 3 y (an L is 1.4x) is logged with its
    // waypoints, once per client and yalm-rounded target per 10 s like the failures above.
    private readonly Dictionary<(int Client, int X, int Y, int Z), long> _detourSeen = [];
    private const float DetourRatio = 1.25f;
    private const float DetourSlack = 3f;
    private const int DetourMaxPoints = 24;

    private void NoteDetour(FindPathResponse route, Request req, int clientId)
    {
        if (req.Fly == true || route.Waypoints is not { Length: >= 3 } wps || req.From is not { Length: 3 } from || req.To is not { Length: 3 } to)
            return;
        if (route.Legs is { Count: > 1 })
            return; // a Cosmoliner ride or a flight: long by design, and logged as such
        var straight = MathF.Sqrt((to[0] - from[0]) * (to[0] - from[0]) + (to[2] - from[2]) * (to[2] - from[2]));
        var length = 0f;
        for (int i = 1; i < wps.Length; ++i)
            length += Vector3.Distance(new(wps[i - 1][0], wps[i - 1][1], wps[i - 1][2]), new(wps[i][0], wps[i][1], wps[i][2]));
        if (length <= straight * DetourRatio + DetourSlack)
            return;

        var key = (clientId, (int)MathF.Round(to[0]), (int)MathF.Round(to[1]), (int)MathF.Round(to[2]));
        var now = Environment.TickCount64;
        lock (_detourSeen)
        {
            if (_detourSeen.TryGetValue(key, out var last) && now - last < FailedRouteQuietMs)
                return;
            _detourSeen[key] = now;
            if (_detourSeen.Count > 4096)
                _detourSeen.Clear();
        }

        string? who;
        lock (_gameStateLock)
            who = _gameStates.TryGetValue(clientId, out var state) ? state.Character : null;
        static string P(float[] v) => $"({v[0]:f1}, {v[1]:f1}, {v[2]:f1})";
        var points = string.Join(" ", wps.Take(DetourMaxPoints).Select(P)) + (wps.Length > DetourMaxPoints ? $" ... +{wps.Length - DetourMaxPoints}" : "");
        Console.WriteLine($"findPath [detour {length / MathF.Max(straight, 0.1f):f1}x] {who ?? $"client {clientId}"}: {P(from)} -> {P(to)}, "
            + $"{length:f0} y walked for {straight:f0} y straight{(route.Result == Results.AvoidIgnored ? " (avoidIgnored)" : "")}"
            + $" [{req.CacheKey}]: {points}");
    }

    // latest game state pushed by Ariadne (updateGameState); consumed by the viewer (getGameState)
    private sealed record GameState(string? CacheKey, uint TerritoryId, float[] Pos, float Rotation, bool Flying,
        long TickMs, string? Character, ulong ContentId);
    // keyed by connection: four game clients push independently and must not overwrite
    // each other (a single global slot made the viewer jump between characters)
    private readonly Dictionary<int, GameState> _gameStates = [];
    private readonly object _gameStateLock = new();
    private readonly SpeedTracker _speeds = new();
    private const double GameStateStaleMs = 5000;

    private Response UpdateGameState(Request req, int clientId)
    {
        if (req.Pos is not { Length: 3 })
            return Error(req, "pos must be [x, y, z]");
        var now = Environment.TickCount64;
        // speed calibration is machine-wide and already keyed per zone; four toons feeding
        // it is fine (and converges faster)
        _speeds.OnSample(req.CacheKey, new Vector3(req.Pos[0], req.Pos[1], req.Pos[2]), req.Flying ?? false, req.Speed, now);
        lock (_gameStateLock)
            _gameStates[clientId] = new GameState(req.CacheKey, req.TerritoryId ?? 0, req.Pos,
                req.Rotation ?? 0, req.Flying ?? false, now, req.Character, req.ContentId ?? 0);
        return new Response { Id = req.Id, Ok = true };
    }

    public void OnClientDisconnected(int clientId)
    {
        lock (_gameStateLock)
            _gameStates.Remove(clientId);
        lock (_pathfindLock)
            _pathfindActive.Remove(clientId);
    }

    private Response GetGameState(Request req)
    {
        var now = Environment.TickCount64;
        List<PlayerDto> players;
        lock (_gameStateLock)
        {
            foreach (var stale in _gameStates.Where(kv => now - kv.Value.TickMs > GameStateStaleMs)
                         .Select(kv => kv.Key).ToList())
                _gameStates.Remove(stale);
            players = [.. _gameStates.Select(kv => new PlayerDto
            {
                ClientId = kv.Key,
                Character = kv.Value.Character,
                ContentId = kv.Value.ContentId,
                CacheKey = kv.Value.CacheKey,
                TerritoryId = kv.Value.TerritoryId,
                Pos = kv.Value.Pos,
                Rotation = kv.Value.Rotation,
                Flying = kv.Value.Flying,
                Speed = _speeds.CurrentSpeed,
                AgeMs = now - kv.Value.TickMs,
            }).OrderBy(p => p.ClientId)];
        }

        // flat fields mirror the most recently updated player so legacy consumers keep working
        var latest = players.MinBy(p => p.AgeMs);
        var speeds = new SpeedsDto { Ground = _speeds.GroundSpeed, Fly = _speeds.FlySpeed };
        if (latest == null)
            return new GameStateResponse { Id = req.Id, Ok = true, Present = false, Speeds = speeds, Players = players };
        return new GameStateResponse
        {
            Id = req.Id,
            Ok = true,
            Present = true,
            CacheKey = latest.CacheKey,
            TerritoryId = latest.TerritoryId,
            Pos = latest.Pos,
            Rotation = latest.Rotation,
            Flying = latest.Flying,
            AgeMs = latest.AgeMs,
            Speed = latest.Speed,
            Speeds = speeds,
            Players = players,
        };
    }

    private Response NotifyMeshBuilt(Request req)
    {
        // drop any warm copy so the next findPath reloads the fresh build
        if (req.CacheKey is { Length: > 0 } key)
        {
            lock (_lock)
                _zones.Remove(key);
            Console.WriteLine($"notifyMeshBuilt: {key}");
        }
        return new Response { Id = req.Id, Ok = true };
    }

    private Response FindPath(Request req, int clientId)
    {
        PathfindEnter(clientId);
        try
        {
            return FindPathCore(req);
        }
        finally
        {
            PathfindExit(clientId);
        }
    }

    private Response FindPathCore(Request req)
    {
        if (req.From is not { Length: 3 } || req.To is not { Length: 3 })
            return Error(req, "from and to must be [x, y, z]");
        if (KeyToPath(req.CacheKey) == null)
            return Error(req, "cacheKey required");
        var path = FindZoneFile(req.CacheKey);
        if (path == null)
            return KickBuild(req.CacheKey!) != BuildKick.NotBuildable
                ? Error(req, "zone is building", Results.MeshNotReady)
                : Error(req, "missing (and not buildable)");

        var zone = GetOrLoad(req.CacheKey!, path);
        var from = new Vector3(req.From[0], req.From[1], req.From[2]);
        var to = new Vector3(req.To[0], req.To[1], req.To[2]);

        var avoidCenter = req.AvoidCenter is { Length: 3 } a ? new Vector3(a[0], a[1], a[2]) : (Vector3?)null;
        var avoidRadius = req.AvoidRadius ?? 0;
        // Nav.PathfindAvoid. vnavmesh gates this on the straight from->to segment entering
        // the circle, which silently ignores a hazard sitting on the actual (curved) route
        // - the common case, and one of the "it just walks into it" complaints. We filter
        // whenever a radius is asked for, and instead clamp the radius so it can never
        // exclude the start or the goal (standing in the hazard must not mean "no path").
        var effAvoidRadius = 0f;
        if (avoidRadius > 0 && avoidCenter is { } ac)
        {
            var room = MathF.Min(DistanceXZ(from, ac), DistanceXZ(to, ac)) - 0.5f;
            effAvoidRadius = MathF.Min(avoidRadius, MathF.Max(room, 0));
        }
        var avoidApplies = effAvoidRadius > 0;

        // `avoid`: several circles for walk legs (hunt marks), soft - a cost, not a wall (see
        // AvoidCostFilter). Each clamped like the single one, so none covers the start or goal.
        var walkCircles = new List<(Vector3 Center, float Radius)>();
        foreach (var c in req.Avoid ?? [])
        {
            if (c is not { Length: 4 } || c[3] <= 0)
                continue;
            var centre = new Vector3(c[0], c[1], c[2]);
            var radius = MathF.Min(c[3], MathF.Min(DistanceXZ(from, centre), DistanceXZ(to, centre)) - 0.5f);
            if (radius > 0)
                walkCircles.Add((centre, radius));
        }

        // `obstacles`: things standing on walkable mesh that this request alone should keep clear
        // of - revealed deep-dungeon traps, which Ariadne sends from the object table. Padded round
        // exactly like the solids the mesh never carved, so a route bends round a trap inside the
        // one corridor poly it shares with it, which no poly filter or cost can do.
        var padObstacles = RequestObstacles(req, zone.PadObstacles, from, to);

        lock (zone.Lock)
        {
            List<Vector3> waypoints = []; // every branch below sets it
            bool partial = false;
            bool avoidIgnored = false;
            FindPathResponse? walkFailure = null; // classification for a partial walk route
            Vector3? walkTailFrom = null;          // where a fly route had to land and walk on
            int flyLegCount = 0;                   // waypoints belonging to the fly leg
            bool groundWasFaster = false;          // a fly request answered with a ground route
            bool budgetExhausted = false;          // a search ran out of budget: this route is the best it found
            List<LegDto>? rideLegs = null;         // a walk route that rides the Cosmoliner, leg by leg
            double? rideSeconds = null;            // its planned time, rides included
            Vector3? disconnectedTo = null;        // `to` is in another island; this is the closest reachable ground
            if (req.Fly == true)
            {
                // The volume is tens of MB to decode - 5.4 s measured on a field zone - and a
                // client holds a 10 s request timeout, so it must never be paid for inside a
                // request. Kick it once, answer meshNotReady, and let the client poll: the same
                // shape as a zone that is still building.
                if (LoadVolumeInBackground(zone))
                    return Error(req, "volume loading", Results.MeshNotReady);

                var asked = to;
                if (zone.Volume != null)
                {
                    zone.Flight ??= new FlightPathfinder(zone.Volume);
                    to = new MultiModalPlanner(zone.Pathfinder, zone.Flight)
                        .Destination(from, to, req.Tolerance ?? 0, zone.Overrides.Links);
                }

                // Plan the whole trip, not just the flight. The ad-hoc version flew until
                // the volume search gave up and walked from wherever that happened to be -
                // which in game meant landing at the side of a building and running around to
                // the front door. The backbone planner instead takes off at the first open-sky
                // point on the ground route and lands at the *last* one, so the landing slides
                // back to the entrance and the walk tail is the short bit that has to be walked.
                // It also costs mount/dismount and compares against staying on foot, so a short
                // hop stops pretending flying is worth it.
                if (_speeds.FlySpeed is { } planFly and > 0.5f && _speeds.GroundSpeed is { } planGround and > 0.5f)
                {
                    if (zone.Volume != null)
                    {
                        zone.Flight ??= new FlightPathfinder(zone.Volume);
                        var planner = new MultiModalPlanner(zone.Pathfinder, zone.Flight);
                        var plan = planner.Plan(from, to, planGround, planFly, zone.Overrides.Links)
                            ?? (to != asked ? planner.Plan(from, asked, planGround, planFly, zone.Overrides.Links) : null);
                        if (plan != null)
                        {
                            var route = plan.Flatten();
                            PathPadding.Apply(zone.Mesh, route, req.Clearance ?? PathPadding.DefaultPad,
                                padObstacles);
                            Console.WriteLine($"'{zone.Key}': {plan.Summary} ({plan.TotalSeconds:f1}s)");

                            // Legs index into the flat array. Padding only ever touches the
                            // walk legs' interiors, so leg lengths are recomputed by walking
                            // the plan rather than trusted from before padding ran.
                            var legs = new List<LegDto>();
                            var cursor = 0;
                            foreach (var leg in plan.Legs)
                            {
                                var count = Math.Min(leg.Waypoints.Count, route.Count - cursor);
                                if (count <= 0)
                                    break;
                                legs.Add(new LegDto
                                {
                                    Mode = leg.Mode == TravelMode.Fly ? "fly" : "walk",
                                    Enter = leg.Mode == TravelMode.Fly ? "mount"
                                        : legs.Count == 0 ? null : "land",
                                    First = cursor,
                                    Count = count,
                                });
                                cursor += count;
                            }
                            if (cursor < route.Count && legs.Count > 0)
                                legs[^1].Count += route.Count - cursor; // padding inserted into the last leg

                            return new FindPathResponse
                            {
                                Id = req.Id,
                                Ok = true,
                                Waypoints = [.. route.Select(w => new[] { w.X, w.Y, w.Z })],
                                Partial = false,
                                Result = plan.Legs.Any(l => l.Mode == TravelMode.Fly)
                                    ? Results.Ok
                                    : Results.GroundFaster,
                                Legs = legs.Count > 1 ? legs : null,
                                EtaSeconds = plan.TotalSeconds,
                            };
                        }
                        Console.WriteLine($"'{zone.Key}': no multi-modal plan ({planner.AirReason}) - falling back to a raw volume search");
                    }
                }

                if (zone.Volume == null)
                    return Error(req, "zone has no flying volume");

                // primary: coarse octree Lazy Theta* (PLAN 9b) - km-scale hops in single-digit ms
                if (zone.Flight == null)
                {
                    var buildSw = System.Diagnostics.Stopwatch.StartNew();
                    zone.Flight = new FlightPathfinder(zone.Volume);
                    Console.WriteLine($"flight octree for '{zone.Key}': {zone.Flight.Nav.NodeCount} nodes in {buildSw.ElapsedMilliseconds} ms");
                }
                // the coarse octree has no notion of the avoid circle, so an avoid request
                // has to go down the voxel path (which is also what vnavmesh does)
                var flightPath = avoidApplies ? [] : zone.Flight.FindPath(from, to, out _);
                if (flightPath.Count >= 2)
                {
                    waypoints = flightPath;
                    partial = false;
                }
                else
                {
                    // fallback: fine-grained voxel A* (handles coarse-disconnected pockets)
                    zone.VolumeQuery ??= new VoxelPathfind(zone.Volume) { MaxSteps = FlyStepBudget };
                    var fromVoxel = VoxelSearch.FindNearestEmptyVoxel(zone.Volume, from, new Vector3(3, 3, 3));
                    var toVoxel = VoxelSearch.FindNearestEmptyVoxel(zone.Volume, to, new Vector3(3, 3, 3));
                    if (fromVoxel == VoxelMap.InvalidVoxel)
                    {
                        // Nothing flyable inside the snap box: widen it once and name the closest
                        // empty voxel there is - the same "here is the nearest thing to you" the
                        // walk side gives for an off-mesh start.
                        var fallback = VoxelSearch.FindNearestEmptyVoxel(zone.Volume, from, new Vector3(20, 20, 20));
                        Vector3? at = fallback == VoxelMap.InvalidVoxel ? null : VoxelSearch.FindClosestVoxelPoint(zone.Volume, fallback, from);
                        return OffMesh(req, Results.StartOffMesh, "no empty voxel near `from`",
                            at is { } p ? [p.X, p.Y, p.Z] : null);
                    }
                    if (toVoxel == VoxelMap.InvalidVoxel)
                    {
                        // The goal is not in the volume at all. Name the closest point the flight
                        // can *certainly* reach (a bounded walk over the coarse graph - see
                        // FlightPathfinder.NearestReachable), which is what a consumer needs to fly
                        // as close as it can and walk the rest.
                        var reach = zone.Flight?.NearestReachable(from, to);
                        return OffMesh(req, Results.TargetOffMesh, "no empty voxel near `to`",
                            reach is { } r ? [r.X, r.Y, r.Z] : null);
                    }
                    var voxelPath = zone.VolumeQuery.FindPath(fromVoxel, toVoxel, from, to, false, false,
                        CancellationToken.None, avoidCenter, effAvoidRadius); // raycast=true measured 9x SLOWER offline
                    if (voxelPath.Count == 0)
                    {
                        // The fine engine is the authority on whether the volume connects, so a
                        // failure here is a real no-route - but the coarse graph can still name
                        // the closest point the flight could have reached, and that is the useful
                        // half of the answer: the caller's walk fallback takes it from there.
                        var reachable = zone.Flight?.NearestReachable(from, to);
                        return new FindPathResponse
                        {
                            Id = req.Id,
                            Ok = false,
                            Error = "no volume path found",
                            Result = Results.NoRouteOnMesh,
                            Nearest = reachable is { } reach ? [reach.X, reach.Y, reach.Z] : null,
                        };
                    }
                    // The voxel search emits one waypoint per grid step, so the raw route
                    // zigzags through open air - 64 waypoints over 161 m for a 53 m hop, and
                    // it flies as badly as it reads. vnavmesh never smoothed these either.
                    waypoints = VolumePathSmoother.Smooth(zone.Volume, voxelPath);
                    partial = Vector3.Distance(waypoints[^1], to) > 10; // stopped short of the goal
                    budgetExhausted = partial; // the voxel search ran to its step cap and returned the best it had
                }

                // A flight route that stops short is usually not a budget problem - it is the
                // volume disagreeing with the mesh. Measured at the Yedlihmad doorway: the
                // navmesh leaves the door open and the voxel volume seals it, because the
                // opening is narrower than a voxel leaf. It is also just true that you cannot
                // fly indoors, so the honest route is fly to the threshold and walk in.
                //
                // Rather than hand back a route that dies at a doorway, walk the remainder.
                if (partial && waypoints.Count > 0)
                {
                    var landing = waypoints[^1];
                    var tail = zone.Pathfinder.FindWalkPath(landing, to, zone.Overrides.Links);
                    if (tail is { Partial: false, Waypoints.Count: >= 2 })
                    {
                        // skip the tail's first waypoint: it is the landing point we already have
                        waypoints.AddRange(tail.Waypoints.Skip(1));
                        PathPadding.Apply(zone.Mesh, waypoints, req.Clearance ?? PathPadding.DefaultPad,
                            padObstacles);
                        partial = false;
                        walkTailFrom = landing;
                        flyLegCount = waypoints.Count - (tail.Waypoints.Count - 1);
                    }
                }

                // Flying is not automatically faster. Near the ground the volume is mostly
                // solid, so an air route weaves between buildings: measured 142 m for a 53 m
                // hop in Yedlihmad while the ground route was 54 m. Flying is ~3x quicker per
                // yalm, so the fair comparison is time, not distance - and sometimes walking
                // wins outright. The caller asked to fly; answering with a slower route than
                // walking would be obeying the letter and missing the point.
                if (!partial && waypoints.Count > 1 && _speeds.FlySpeed is { } flySpeed and > 0.5f
                    && _speeds.GroundSpeed is { } groundSpeed and > 0.5f)
                {
                    var ground = zone.Pathfinder.FindWalkPath(from, to, zone.Overrides.Links);
                    if (ground is { Partial: false, Waypoints.Count: >= 2 })
                    {
                        var airEta = PathLength(waypoints) / flySpeed;
                        var groundEta = PathLength(ground.Waypoints) / groundSpeed;
                        if (groundEta < airEta)
                        {
                            Console.WriteLine($"'{zone.Key}': walking is faster here "
                                + $"({groundEta:f1}s over {PathLength(ground.Waypoints):f0}m vs "
                                + $"{airEta:f1}s over {PathLength(waypoints):f0}m flying) - answering with the ground route");
                            waypoints = ground.Waypoints;
                            PathPadding.Apply(zone.Mesh, waypoints, req.Clearance ?? PathPadding.DefaultPad,
                                padObstacles);
                            groundWasFaster = true;
                        }
                    }
                }

            }
            else
            {
                IDtQueryFilter? avoidFilter = avoidApplies ? new AvoidRadiusFilter(avoidCenter!.Value, effAvoidRadius) : null;
                if (walkCircles.Count > 0)
                    avoidFilter = new AvoidCostFilter(avoidFilter ?? new DtQueryDefaultFilter(), walkCircles);
                var result = zone.Pathfinder.FindWalkPath(from, to, zone.Overrides.Links, avoidFilter);
                // A hazard can plug the only corridor. Saying "no path" there is the worst
                // of both worlds - the caller loses the route AND the reason. Fall back to
                // the unconstrained route and label it, so the consumer can decide.
                if (avoidFilter != null && result is null or { Partial: true })
                {
                    var unconstrained = zone.Pathfinder.FindWalkPath(from, to, zone.Overrides.Links);
                    if (unconstrained is { Partial: false })
                    {
                        result = unconstrained;
                        avoidIgnored = true;
                    }
                }
                float tolerance = req.Tolerance ?? 0;
                if (result is null or { Partial: true } && tolerance > 0)
                {
                    // Nav.PathfindWithTolerance / SimpleMove.PathfindAndMoveCloseTo: the goal
                    // itself may be off-mesh, so retry against the nearest reachable point
                    // inside the radius instead of answering "no path" (see protocol doc).
                    if (zone.Pathfinder.TryNearestGround(to, tolerance, out var near)
                        && Vector3.Distance(near, to) <= tolerance)
                    {
                        var retry = zone.Pathfinder.FindWalkPath(from, near, zone.Overrides.Links, avoidFilter);
                        if (retry is { Partial: false })
                            result = retry;
                    }
                }
                // soft circles never seal a route; say so when the best one still runs through one
                if (result is { Partial: false } && walkCircles.Count > 0 && AvoidCostFilter.RouteEnters(result.Waypoints, walkCircles))
                    avoidIgnored = true;
                if (result == null)
                    return ClassifyWalkFailure(req, zone, from, to);

                // The Cosmoliner: ride it when that is quicker, or when it is the only way there
                // (TransitPlanner). A short walk is never worth boarding for, so it is not asked.
                TransitRoute? ride = null;
                if (zone.Transit is { } transit && (result.Partial || PathLength(result.Waypoints) > MinRideRoute))
                {
                    var now = DateTime.UtcNow;
                    ride = transit.Plan(zone.Pathfinder, from, to, result.Partial ? null : result.Waypoints,
                        _speeds.GroundSpeed is { } ground and > 0.5f ? ground : DefaultWalkSpeed,
                        hop => !(zone.LinesDown.TryGetValue(hop.Id, out var until) && until > now), avoidFilter);
                }
                if (ride != null)
                {
                    // Pad each walk on its own: padding may add waypoints, and a ride's trigger and
                    // landing must stay exactly where they are, at the ends of the walks around them.
                    var clearanceRide = req.Clearance ?? PathPadding.DefaultPad;
                    waypoints = [];
                    rideLegs = [];
                    var walkStart = 0;
                    var segmentStart = 0;
                    foreach (var (landing, _) in ride.Rides.Append((ride.Waypoints.Count, 0u)))
                    {
                        var walk = ride.Waypoints.GetRange(segmentStart, Math.Min(landing, ride.Waypoints.Count) - segmentStart);
                        if (clearanceRide > 0 && walk.Count > 2)
                            PathPadding.Apply(zone.Mesh, walk, clearanceRide, padObstacles);
                        waypoints.AddRange(walk);
                        if (waypoints.Count > walkStart)
                            rideLegs.Add(new LegDto { Mode = "walk", First = walkStart, Count = waypoints.Count - walkStart });
                        if (landing >= ride.Waypoints.Count)
                            break;
                        // the ride: one waypoint, where the game sets you down
                        rideLegs.Add(new LegDto { Mode = "ride", Enter = "zipline", First = waypoints.Count, Count = 1 });
                        waypoints.Add(ride.Waypoints[landing]);
                        walkStart = waypoints.Count;
                        segmentStart = landing + 1;
                    }
                    rideSeconds = ride.Seconds;
                    partial = false;
                    Console.WriteLine($"findPath '{zone.Key}': {ride.Rides.Count} Cosmoliner ride(s), {ride.Seconds:f0} s"
                        + (float.IsPositiveInfinity(ride.WalkSeconds) ? " (no walking route)" : $" against {ride.WalkSeconds:f0} s on foot"));
                }
                else if (result.DisconnectedTo is { } unreachable)
                {
                    // The islands proved `to` is in another component, and this route runs to the
                    // closest reachable ground instead. No search can do better than that - and
                    // this is exactly the case that used to pay for an exhaustive one.
                    disconnectedTo = unreachable;
                }
                else if (result.BudgetExhausted)
                {
                    // Not a proof of anything: the search ran out of budget with a route toward
                    // the goal. Answering noRouteOnMesh here would be a claim it has not earned.
                    budgetExhausted = true;
                }
                else if (result.Partial)
                {
                    // A partial walk route with the search finished means the two ends are in
                    // different components. Whether that is a mesh defect or an honest
                    // disconnect is the whole question a consumer needs answered, so answer it -
                    // but still hand back the waypoints, since walking toward the goal is usually
                    // right.
                    walkFailure = ClassifyWalkFailure(req, zone, from, to);
                }
                if (ride == null)
                {
                waypoints = result.Waypoints;
                partial = result.Partial;
                if (tolerance > 0 && waypoints.Count > 2)
                {
                    // trim the tail that is already inside the tolerance radius
                    int keep = waypoints.Count;
                    while (keep > 2 && Vector3.Distance(waypoints[keep - 2], to) <= tolerance)
                        --keep;
                    if (keep < waypoints.Count)
                        waypoints = waypoints.GetRange(0, keep);
                }

                // Push the route off the walls it hugs. Recast's cost is pure distance, so the
                // cheapest path clips every corner it rounds - measured at 0.00 m clearance on
                // 7 of 8 waypoints across Ul'dah, which is what a follower snags on. Runs after
                // the tolerance trim so the final waypoint, which the trim just chose, stays put.
                var clearance = req.Clearance ?? PathPadding.DefaultPad;
                if (clearance > 0)
                    PathPadding.Apply(zone.Mesh, waypoints, clearance, padObstacles);
                }
            }
            float pathLength = 0;
            for (int i = 1; i < waypoints.Count; ++i)
                pathLength += Vector3.Distance(waypoints[i - 1], waypoints[i]);
            var modeSpeed = req.Fly == true ? _speeds.FlySpeed : _speeds.GroundSpeed;
            return new FindPathResponse
            {
                Id = req.Id,
                Ok = true,
                Waypoints = [.. waypoints.Select(w => new[] { w.X, w.Y, w.Z })],
                Partial = partial,
                // "ok" only when the route is genuinely complete and unqualified; anything
                // else names itself so the consumer acts once instead of guessing.
                Result = avoidIgnored ? Results.AvoidIgnored
                    : groundWasFaster ? Results.GroundFaster
                    : walkTailFrom != null ? Results.WalkedTail
                    : disconnectedTo != null ? Results.NoRouteOnMesh
                    : budgetExhausted && partial ? Results.BudgetExhausted
                    : walkFailure?.Result ?? (partial ? Results.NoRouteOnMesh : Results.Ok),
                Nearest = walkFailure?.Nearest ?? (disconnectedTo is { } dc
                    ? new[] { dc.X, dc.Y, dc.Z }
                    : null),
                // Padding can insert waypoints into the tail, so the split is recomputed from
                // the final array rather than remembered from before it ran.
                Legs = rideLegs ?? (groundWasFaster
                    ? [new LegDto { Mode = "walk", Enter = "land", First = 0, Count = waypoints.Count }]
                    : walkTailFrom == null ? null :
                [
                    new LegDto { Mode = "fly", First = 0, Count = flyLegCount },
                    new LegDto
                    {
                        Mode = "walk",
                        Enter = "land", // the volume seals the doorway; the rest is on foot
                        First = flyLegCount,
                        Count = waypoints.Count - flyLegCount,
                    },
                ]),
                EtaSeconds = rideSeconds ?? (modeSpeed is { } v && v > 0.5f ? pathLength / v : null),
            };
        }
    }

    private static float PathLength(List<Vector3> path)
    {
        float length = 0;
        for (int i = 1; i < path.Count; ++i)
            length += Vector3.Distance(path[i - 1], path[i]);
        return length;
    }

    private static float DistanceXZ(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Load the flying volume off the request thread, once per zone however many clients
    /// ask for it. Returns true while a load is still in flight, so the caller can answer
    /// meshNotReady and let the client poll: the decode measured 5.4 s on a field zone against a
    /// 10 s client timeout, and the octree build that follows it belongs off the request path
    /// too. With the load out of the way, a fly request is a search again - which is what the
    /// caller's budget is for.</summary>
    private static bool LoadVolumeInBackground(LoadedZone zone)
    {
        if (zone.Volume != null)
            return false; // loaded
        if (!zone.HasVolume)
            return false; // nothing to load; the caller reports that
        if (zone.VolumeLoad is { IsCompleted: false })
            return true; // already in flight: this request waits for the next poll
        if (zone.VolumeLoad is { IsCompleted: true })
            return false; // finished without producing a volume; do not spin on it every request

        zone.VolumeLoad = Task.Run(() =>
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var volume = FastCache.LoadVolume(zone.FastPath);
                lock (zone.Lock)
                {
                    zone.Volume = volume;
                    if (volume != null)
                        zone.Flight = new FlightPathfinder(volume); // the octree, off the request too
                }
                Console.WriteLine($"volume for '{zone.Key}' loaded in {sw.ElapsedMilliseconds} ms (off-request)");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"volume load for '{zone.Key}' failed: {ex.Message}");
            }
        });
        return true;
    }

    /// <summary>When a zone's edits were last written, or default if it has none. One service
    /// serves the whole fleet from one loaded copy, so an edit has to reach every client - and
    /// a zone loaded before the edit would otherwise keep serving the old mesh until it was
    /// evicted, which with MaxLoaded = 10 can be never.</summary>
    private static DateTime OverridesStampFor(string cacheKey)
    {
        try
        {
            var path = Path.Combine(OverrideStore.Directory, OverrideStore.BgKey(cacheKey) + ".json");
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
        }
        catch (IOException)
        {
            return default; // being rewritten right now; the next request picks it up
        }
    }

    private static DateTime MeshStampFor(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (IOException)
        {
            return default;
        }
    }

    private LoadedZone GetOrLoad(string key, string path)
    {
        var stamp = OverridesStampFor(key);
        var meshStamp = MeshStampFor(path);
        lock (_lock)
        {
            if (_zones.TryGetValue(key, out var existing))
            {
                if (existing.OverridesStamp == stamp && existing.MeshPath == path && existing.MeshStamp == meshStamp)
                {
                    existing.LastUse = Environment.TickCount64;
                    return existing;
                }
                // Someone edited this zone - the viewer, a solids audit, a promoted traversal -
                // or its mesh was rebuilt. Found 2026-10-02: a capture this service rebuilt
                // (Kholusia, 4.8 -> 6.5 MB) stayed unserved, because only edits and a client's
                // notifyMeshBuilt dropped the warm copy. Drop it so every client gets the new one.
                Console.WriteLine(existing.OverridesStamp != stamp
                    ? $"'{key}': edits changed on disk, reloading for all clients"
                    : $"'{key}': mesh file changed ({Path.GetFileName(Path.GetDirectoryName(path))}), reloading for all clients");
                _zones.Remove(key);
            }
        }

        Console.WriteLine($"loading zone '{key}'...");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var loaded = FastCache.Load(path, withVolume: false);
        var overrides = OverrideStore.Load(key);
        var overriddenPolys = OverrideStore.Apply(loaded.Mesh, overrides);
        var zone = new LoadedZone
        {
            Key = key,
            Mesh = loaded.Mesh,
            Pathfinder = new MeshPathfinder(loaded.Mesh),
            Overrides = overrides,
            HasVolume = loaded.HasVolume,
            FastPath = loaded.FastPath,
            Volume = loaded.Volume, // non-null only when the slow path decoded it anyway
            LastUse = Environment.TickCount64,
            OverridesStamp = stamp,
            MeshPath = path,
            MeshStamp = meshStamp,
            PadObstacles = overrides.Obstacles,
        };
        Console.WriteLine($"loaded '{key}' in {sw.ElapsedMilliseconds} ms (fast: {loaded.FromFastCache}, hasVolume: {loaded.HasVolume}, overrides: {overrides.FlagEdits.Count} shapes/{overrides.Links.Count} links -> {overriddenPolys} polys)");

        lock (_lock)
        {
            if (_zones.TryGetValue(key, out var raced))
                return raced;
            while (_zones.Count >= MaxLoaded)
            {
                var oldest = _zones.Values.OrderBy(z => z.LastUse).First();
                _zones.Remove(oldest.Key);
                Console.WriteLine($"evicted zone '{oldest.Key}'");
            }
            _zones[key] = zone;
        }
        StartAutoObstacles(zone);
        StartTransit(zone);
        return zone;
    }

    // ---- solids the mesh did not carve, found by the service itself (2026-10-04) ----------
    // A thin solid - a tent pole, a lamppost, a market prop - leaves little or no hole in the mesh,
    // so padding (which pushes off mesh edges) cannot see it, and raising the clearance pushed
    // routes *into* the poles. Four mounted characters stuck on a tent pole in Amh Araeng's market.
    // A recorded obstacle fixes it (padding treats it as a cylinder), but only on the PC holding the
    // record. So every zone is audited once in the background (SolidAudit, ~15 s) and the result
    // cached beside the mesh's stamp; padding then steers round them on any PC.
    /// <summary>The zone's padded obstacles plus this request's own. Each request obstacle is shrunk
    /// so that, with the padding round it, it covers neither the start nor the goal: a toon standing
    /// beside a trap otherwise walked a loop out round it before setting off (2026-11-22).</summary>
    private static IReadOnlyList<ObstacleShape> RequestObstacles(Request req, IReadOnlyList<ObstacleShape> zoneObstacles,
        Vector3 from, Vector3 to)
    {
        if (req.Obstacles is not { Length: > 0 } extra)
            return zoneObstacles;
        var all = new List<ObstacleShape>(zoneObstacles.Count + extra.Length);
        all.AddRange(zoneObstacles);
        foreach (var o in extra)
        {
            if (o is not { Length: 4 } || o[3] <= 0)
                continue;
            var centre = new Vector3(o[0], o[1], o[2]);
            var room = MathF.Min(DistanceXZ(from, centre), DistanceXZ(to, centre)) - PathPadding.DefaultPad - 0.25f;
            var radius = MathF.Min(o[3], room);
            if (radius > 0)
                all.Add(new ObstacleShape { Center = [o[0], o[1], o[2]], Radius = radius, Height = 2f, Note = "request" });
        }
        return all;
    }

    private static readonly SemaphoreSlim AutoObstacleGate = new(1, 1);
    private const float AutoObstacleMinHeight = 1.5f; // as `solids`: tall enough to stop a body
    private const float AutoObstacleMaxRadius = 2f;   // bigger is a building the mesh carves anyway

    private static string AutoObstacleDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mnemosyne", "cache", "solids");

    private sealed class AutoObstacleCache
    {
        public string MeshStamp { get; set; } = "";
        public List<ObstacleShape> Obstacles { get; set; } = [];
    }

    /// <summary>The Cosmoliner, for zones that have one (Cosmic Exploration): read its lines from the
    /// layout, keep those whose ends are on this mesh, and work out the walks between them. A few
    /// hundred walk searches (10 s on Sinus Ardorum), so in the background, with its own pathfinder
    /// and GameData; routes ignore the lines until it is done.</summary>
    private void StartTransit(LoadedZone zone)
    {
        if (_sqpackDir is not { } sqpack || ZoneNames.Lookup(zone.Key)?.Bg is not { Length: > 0 } bg || !bg.Contains("/cos_"))
            return;
        _ = Task.Run(async () =>
        {
            await AutoObstacleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var lines = Mnemosyne.Builder.Ziplines.Read(new Lumina.GameData(sqpack), bg);
                if (lines.Count == 0)
                    return;
                var pathfinder = new MeshPathfinder(zone.Mesh); // its own query: zone.Pathfinder serves requests
                var onMesh = new Vector3(2, 5, 2);
                var hops = lines
                    .Where(l => pathfinder.NearestOnMesh(l.Entry, onMesh).Ref != 0 && pathfinder.NearestOnMesh(l.Exit, onMesh).Ref != 0)
                    .Select(l => new TransitHop(l.Entry, l.Exit, l.Length, l.PathId))
                    .ToList();
                var planner = TransitPlanner.Build(pathfinder, hops);
                zone.Transit = planner;
                Console.WriteLine($"'{zone.Key}': Cosmoliner {hops.Count} of {lines.Count} lines on the mesh, "
                    + $"{planner.EdgeCount} walks between them ({sw.Elapsed.TotalSeconds:f1} s) - walk routes ride it now");
            }
            catch (Exception e)
            {
                Console.WriteLine($"'{zone.Key}': Cosmoliner not read ({e.Message}) - routes walk");
            }
            finally
            {
                AutoObstacleGate.Release();
            }
        });
    }

    private void StartAutoObstacles(LoadedZone zone)
    {
        if (_sqpackDir is not { } sqpack || ZoneNames.Lookup(zone.Key)?.Bg is not { Length: > 0 } bg)
            return;
        _ = Task.Run(async () =>
        {
            await AutoObstacleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var cachePath = Path.Combine(AutoObstacleDirectory, zone.Key + ".json");
                var stamp = zone.MeshStamp.ToString("O");
                List<ObstacleShape>? found = null;
                try
                {
                    if (File.Exists(cachePath)
                        && System.Text.Json.JsonSerializer.Deserialize<AutoObstacleCache>(File.ReadAllText(cachePath)) is { } cached
                        && cached.MeshStamp == stamp)
                        found = cached.Obstacles;
                }
                catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
                {
                    // unreadable cache: audit again
                }
                if (found == null)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    // its own GameData: the shared one serves request threads
                    var clusters = Mnemosyne.Builder.SolidAudit.Find(new Lumina.GameData(sqpack), bg, zone.Mesh);
                    found = [.. clusters
                        .Where(c => c.Height >= AutoObstacleMinHeight && c.Radius <= AutoObstacleMaxRadius)
                        .Select(c => new ObstacleShape
                        {
                            Center = [c.Pos.X, c.Pos.Y, c.Pos.Z],
                            Radius = c.Radius,
                            Height = c.Height,
                            Note = $"auto: {Path.GetFileNameWithoutExtension(c.Asset)}",
                        })];
                    Directory.CreateDirectory(AutoObstacleDirectory);
                    File.WriteAllText(cachePath, System.Text.Json.JsonSerializer.Serialize(new AutoObstacleCache { MeshStamp = stamp, Obstacles = found }));
                    Console.WriteLine($"'{zone.Key}': {found.Count} uncarved solids found in {sw.Elapsed.TotalSeconds:f1} s - routes now pad round them");
                }
                zone.PadObstacles = [.. zone.Overrides.Obstacles, .. found];
            }
            catch (Exception e)
            {
                Console.WriteLine($"'{zone.Key}': solid audit failed ({e.Message}) - padding uses recorded obstacles only");
            }
            finally
            {
                AutoObstacleGate.Release();
            }
        });
    }
}

