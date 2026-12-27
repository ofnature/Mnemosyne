using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Extras.Jumplink;
using DotRecast.Recast;
using Navmesh.NavVolume;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Navmesh;

// utility for building a navmesh from scene data
// individual tiles can be built concurrently
public class NavmeshBuilder
{
    public record struct Intermediates(RcHeightfield SolidHeightfield, RcCompactHeightfield CompactHeightfield, RcContourSet ContourSet, RcPolyMesh PolyMesh, RcPolyMeshDetail? DetailMesh);

    public RcContext Telemetry = new();
    public NavmeshSettings Settings;
    public SceneExtractor Scene;
    public Vector3 BoundsMin;
    public Vector3 BoundsMax;
    public int NumTilesX;
    public int NumTilesZ;
    public Navmesh Navmesh; // should not be accessed while building tiles

    private NavmeshCustomization customization;

    private int _walkableClimbVoxels;
    private int _defaultClimbVoxels; // the step height outside customization.ClimbRegions
    private int _walkableHeightVoxels;
    private int _walkableRadiusVoxels;
    private float _walkableNormalThreshold;
    private int _borderSizeVoxels;
    private float _borderSizeWorld;
    private int _tileSizeXVoxels;
    private int _tileSizeZVoxels;
    private int _voxelizerNumX = 1;
    private int _voxelizerNumY = 1;
    private int _voxelizerNumZ = 1;

    public NavmeshBuilder(SceneDefinition scene, NavmeshCustomization customization,
        Action<NavmeshSettings>? tweakSettings = null)
    {
        Settings = customization.Settings;
        var flyable = customization.IsFlyingSupported(scene);
        this.customization = customization;

        // load all meshes
        Scene = new(scene);
        customization.CustomizeScene(Scene);

        if (tweakSettings != null)
        {
            // The customization has had its say by now (that is where a territory turns a filter
            // off because it fragments the zone), so the tweak takes effect after it — and before
            // anything derived from the settings is computed below, so a tweaked cell size reaches
            // the tiling math too. Applied to a copy: the registry shares one settings instance per
            // territory, and a swept build must not be able to alter the next one.
            Settings = Settings.Clone();
            tweakSettings(Settings);
        }

        BoundsMin = new(-1024);
        BoundsMax = new(1024);
        NumTilesX = NumTilesZ = Settings.NumTiles[0];
        Console.WriteLine($"starting building {NumTilesX}x{NumTilesZ} navmesh, customization = {customization.GetType()} v{customization.Version}, filters = {Settings.Filtering}, cell = {Settings.CellSize}");

        // create empty navmesh
        var navmeshParams = new DtNavMeshParams();
        navmeshParams.orig = BoundsMin.SystemToRecast();
        navmeshParams.tileWidth = (BoundsMax.X - BoundsMin.X) / NumTilesX;
        navmeshParams.tileHeight = (BoundsMax.Z - BoundsMin.Z) / NumTilesZ;
        navmeshParams.maxTiles = NumTilesX * NumTilesZ;
        navmeshParams.maxPolys = 1 << DtNavMesh.DT_POLY_BITS;

        var navmesh = new DtNavMesh(navmeshParams, Settings.PolyMaxVerts);
        var volume = flyable ? new VoxelMap(BoundsMin, BoundsMax, Settings.NumTiles) : null;
        Navmesh = new(customization.Version, navmesh, volume);

        // calculate derived parameters
        _walkableClimbVoxels = (int)MathF.Floor(Settings.AgentMaxClimb / Settings.CellHeight);
        _defaultClimbVoxels = Math.Min(_walkableClimbVoxels, (int)MathF.Floor(new NavmeshSettings().AgentMaxClimb / Settings.CellHeight));
        _walkableHeightVoxels = (int)MathF.Ceiling(Settings.AgentHeight / Settings.CellHeight);
        _walkableRadiusVoxels = (int)MathF.Ceiling(Settings.AgentRadius / Settings.CellSize);
        _walkableNormalThreshold = Settings.AgentMaxSlopeDeg.Degrees().Cos();
        _borderSizeVoxels = 3 + _walkableRadiusVoxels;
        _borderSizeWorld = _borderSizeVoxels * Settings.CellSize;
        _tileSizeXVoxels = (int)MathF.Ceiling(navmeshParams.tileWidth / Settings.CellSize) + 2 * _borderSizeVoxels;
        _tileSizeZVoxels = (int)MathF.Ceiling(navmeshParams.tileHeight / Settings.CellSize) + 2 * _borderSizeVoxels;
        if (volume != null)
        {
            _voxelizerNumY = Settings.NumTiles[0];
            for (int i = 1; i < Settings.NumTiles.Length; ++i)
            {
                var n = Settings.NumTiles[i];
                _voxelizerNumX *= n;
                _voxelizerNumY *= n;
                _voxelizerNumZ *= n;
            }
        }
    }

    // TODO this is kinda more complicated than it needs to be because we're trying to maintain tile order in the output mesh
    public List<RcBuilderResult> BuildTiles(Action? onTileFinished = null)
    {
        var tasks = new List<Task<(DtMeshData?, VoxelMap?, RcBuilderResult)>>();

        int threadCount;

        var maxThreads = Environment.ProcessorCount;
        var wantedThreads = Math.Max(1, Environment.ProcessorCount - 2); // patched for Mnemosyne
        if (wantedThreads <= 0)
            threadCount = maxThreads + wantedThreads;
        else
            threadCount = wantedThreads;
        threadCount = Math.Clamp(threadCount, 1, maxThreads);

        var sem = new SemaphoreSlim(threadCount, threadCount);

        for (var z = 0; z < NumTilesZ; z++)
        {
            for (var x = 0; x < NumTilesX; x++)
            {
                var z0 = z;
                var x0 = x;
                tasks.Add(Task.Run(async () =>
                {
                    await sem.WaitAsync();
                    try
                    {
                        var (tile, vox, rc) = BuildTile(x0, z0);

                        VoxelMap? thisVolume = null;
                        if (vox != null)
                        {
                            thisVolume = new VoxelMap(BoundsMin, BoundsMax, Settings.NumTiles);
                            thisVolume.Build(vox, x0, z0);
                        }

                        onTileFinished?.Invoke();
                        return (tile, thisVolume, rc);
                    }
                    finally
                    {
                        sem.Release();
                    }
                }));
            }
        }

        var results = new List<RcBuilderResult>();

        foreach (var t in tasks)
        {
            t.Wait();
            var (tile, vox, result) = t.Result;
            if (tile != null)
                Navmesh.Mesh.AddTile(tile, 0, 0);
            if (Navmesh.Volume != null && vox != null)
                MergeTile(Navmesh.Volume, result.tileX, result.tileZ, vox);

            results.Add(result);
        }

        return results;
    }

    private static void MergeTile(VoxelMap parent, int x, int z, VoxelMap child)
    {
        var shift = parent.RootTile.Subdivision.Count;

        for (ushort i = 0; i < child.RootTile.Contents.Length; i++)
        {
            var contents = child.RootTile.Contents[i];
            if ((contents & VoxelMap.VoxelOccupiedBit) == 0)
                continue; // empty

            if ((contents & VoxelMap.VoxelIdMask) != VoxelMap.VoxelIdMask)
                contents += (ushort)shift;

            parent.RootTile.Contents[i] = contents;
        }
        parent.RootTile.Subdivision.AddRange(child.RootTile.Subdivision);
    }

    // this can be called concurrently; returns intermediate data that can be discarded if not used
    public (DtMeshData?, Voxelizer?, RcBuilderResult) BuildTile(int x, int z)
    {
        var timer = Timer.Create();

        // 0. calculate tile bounds
        // we expand the heighfield bounding box by border size to find the extents of geometry we need to build this tile
        // this is done in order to make sure that the navmesh tiles connect correctly at the borders, and the obstacles close to the border work correctly with the dilation process
        // no polygons (or contours) will be created on the border area
        float widthWorld = Navmesh.Mesh.GetParams().tileWidth;
        float heightWorld = Navmesh.Mesh.GetParams().tileHeight;
        var tileBoundsMin = new Vector3(BoundsMin.X + x * widthWorld, BoundsMin.Y, BoundsMin.Z + z * heightWorld);
        var tileBoundsMax = new Vector3(tileBoundsMin.X + widthWorld, BoundsMax.Y, tileBoundsMin.Z + heightWorld);
        tileBoundsMin.X -= _borderSizeWorld;
        tileBoundsMin.Z -= _borderSizeWorld;
        tileBoundsMax.X += _borderSizeWorld;
        tileBoundsMax.Z += _borderSizeWorld;

        // 1. voxelize raw geometry
        // this creates a 'solid heightfield', which is a grid of sorted linked lists of spans
        // each span contains an 'area id', which is either walkable (if normal is good) or not (otherwise); areas outside spans contains no geometry at all
        var shf = new RcHeightfield(_tileSizeXVoxels, _tileSizeZVoxels, tileBoundsMin.SystemToRecast(), tileBoundsMax.SystemToRecast(), Settings.CellSize, Settings.CellHeight, _borderSizeVoxels);
        var vox = Navmesh.Volume != null ? new Voxelizer(_voxelizerNumX, _voxelizerNumY, _voxelizerNumZ) : null;
        // A raised step height (customization.ClimbRegions) applies only in tiles that touch a region;
        // every other tile builds at the default, as if the zone had no raise
        var raisedTile = TouchesClimbRegion(tileBoundsMin, tileBoundsMax);
        var climbVoxels = raisedTile || customization.ClimbRegions.Length == 0 ? _walkableClimbVoxels : _defaultClimbVoxels;
        var rasterizer = new NavmeshRasterizer(shf, _walkableNormalThreshold, climbVoxels, _walkableHeightVoxels, Settings.Filtering.HasFlag(NavmeshSettings.Filter.Interiors), vox, Telemetry);
        rasterizer.Rasterize(Scene, SceneExtractor.MeshType.FileMesh | SceneExtractor.MeshType.CylinderMesh | SceneExtractor.MeshType.AnalyticShape, true, true); // rasterize normal geometry
        rasterizer.Rasterize(Scene, SceneExtractor.MeshType.Terrain | SceneExtractor.MeshType.AnalyticPlane, false, true); // rasterize terrain and bounding planes
        rasterizer.Rasterize(Scene, SceneExtractor.MeshType.All, false, true, true); // water surfaces, where the bed is out of a step's reach

        // 2. perform a bunch of postprocessing on a heightfield
        if (raisedTile)
        {
            // the raised filters only inside the regions: run both, keep the raised result there
            var original = SpanAreas(shf);
            FilterClimb(shf, _walkableClimbVoxels);
            var raised = SpanAreas(shf);
            SetSpanAreas(shf, original, null);
            FilterClimb(shf, _defaultClimbVoxels);
            SetSpanAreas(shf, raised, (x, z, smax) => InClimbRegion(ColumnPoint(shf, x, z, smax)));
        }
        else
        {
            FilterClimb(shf, climbVoxels);
        }

        if (Settings.Filtering.HasFlag(NavmeshSettings.Filter.WalkableLowHeightSpans))
        {
            // mark walkable spans of very low height (smaller than agent height) as non-walkable (TODO: do we still need it?)
            RcFilters.FilterWalkableLowHeightSpans(Telemetry, _walkableHeightVoxels, shf);
        }

        // 3. create a 'compact heightfield' structure
        // this is very similar to a normal heightfield, except that spans are now stored in a single array, and grid cells just contain consecutive ranges
        // this also contains connectivity data (links to neighbouring cells)
        // note that spans from null areas are not added to the compact heightfield
        // also note that for each span, y is equal to the solid span's smax (makes sense - in solid, walkable voxel is one containing walkable geometry, so free area is 'above')
        // h is not really used beyond connectivity calculations (it's a distance to the next span - potentially of null area - or to maxheight)
        var chf = RcCompacts.BuildCompactHeightfield(Telemetry, _walkableHeightVoxels, climbVoxels, shf);
        if (raisedTile)
            LimitClimbToRegions(chf);
        CutRoundedSteps(chf, rasterizer, climbVoxels);

        // 4. mark spans that are too close to unwalkable as unwalkable, to account for actor's non-zero radius
        // this changes area of some spans from walkable to non-walkable
        // note that before this step, compact heightfield has no non-walkable spans
        RcAreas.ErodeWalkableArea(Telemetry, _walkableRadiusVoxels, chf);
        // note: this is the good time to mark convex poly areas with custom area ids

        // 5. build connected regions; this assigns region ids to spans in the compact heightfield
        // there are different algorithms with different tradeoffs
        var regionMinArea = (int)(Settings.RegionMinSize * Settings.RegionMinSize);
        var regionMergeArea = (int)(Settings.RegionMergeSize * Settings.RegionMergeSize);
        if (Settings.Partitioning == RcPartition.WATERSHED)
        {
            RcRegions.BuildDistanceField(Telemetry, chf);
            RcRegions.BuildRegions(Telemetry, chf, regionMinArea, regionMergeArea);
        }
        else if (Settings.Partitioning == RcPartition.MONOTONE)
        {
            RcRegions.BuildRegionsMonotone(Telemetry, chf, regionMinArea, regionMergeArea);
        }
        else
        {
            RcRegions.BuildLayerRegions(Telemetry, chf, regionMinArea);
        }

        // 6. build contours around regions, then simplify them to reduce vertex count
        // contour set is just a list of contours, each of which is (when projected to XZ plane) a simple non-convex polygon that belong to a single region with a single area id
        var polyMaxEdgeLenVoxels = (int)(Settings.PolyMaxEdgeLen / Settings.CellSize);
        var cset = RcContours.BuildContours(Telemetry, chf, Settings.PolyMaxSimplificationError, polyMaxEdgeLenVoxels, RcBuildContoursFlags.RC_CONTOUR_TESS_WALL_EDGES);

        // 7. triangulate contours to build a mesh of convex polygons with adjacency information
        var pmesh = RcMeshs.BuildPolyMesh(Telemetry, cset, Settings.PolyMaxVerts);
        for (int i = 0; i < pmesh.npolys; ++i)
            pmesh.flags[i] = 1;

        // 8. split polygonal mesh into triangular mesh with correct height
        // this step is optional
        var detailSampleDist = Settings.DetailSampleDist < 0.9f ? 0 : Settings.CellSize * Settings.DetailSampleDist;
        var detailSampleMaxError = Settings.CellHeight * Settings.DetailMaxSampleError;
        RcPolyMeshDetail? dmesh = RcMeshDetails.BuildPolyMeshDetail(Telemetry, pmesh, chf, detailSampleDist, detailSampleMaxError);

        // 9. create detour navmesh data
        var navmeshConfig = new DtNavMeshCreateParams()
        {
            verts = pmesh.verts,
            vertCount = pmesh.nverts,
            polys = pmesh.polys,
            polyFlags = pmesh.flags,
            polyAreas = pmesh.areas,
            polyCount = pmesh.npolys,
            nvp = pmesh.nvp,

            detailMeshes = dmesh?.meshes,
            detailVerts = dmesh?.verts,
            detailVertsCount = dmesh?.nverts ?? 0,
            detailTris = dmesh?.tris,
            detailTriCount = dmesh?.ntris ?? 0,

            tileX = x,
            tileZ = z,
            tileLayer = 0, // TODO: do we care to use layers?..
            bmin = pmesh.bmin,
            bmax = pmesh.bmax,

            walkableHeight = Settings.AgentHeight,
            walkableRadius = Settings.AgentRadius,
            walkableClimb = Settings.AgentMaxClimb,
            cs = Settings.CellSize,
            ch = Settings.CellHeight,

            buildBvTree = true, // TODO: false if using layers?
        };
        customization.CustomizeSettings(navmeshConfig);

        var builderResult = new RcBuilderResult(x, z, shf, chf, cset, pmesh, dmesh, Telemetry);
        var bl = new JumpLinkBuilder([builderResult]);

        void addConnections(List<JumpLink> links)
        {
            foreach (var link in links)
            {
                RcVec3f prev = default;
                for (var i = 0; i < link.startSamples.Length; i++)
                {
                    var p = link.startSamples[i].p;
                    var q = link.endSamples[i].p;
                    if (i == 0 || RcVecUtils.Dist2D(prev, p) > Settings.AgentRadius)
                    {
                        navmeshConfig.AddOffMeshConnection(p.RecastToSystem(), q.RecastToSystem(), Settings.AgentRadius, false);
                        prev = p;
                    }
                }
            }
        }

        if (Settings.GenerateEdgeClimbLinks)
        {
            var cfg = new JumpLinkBuilderConfig(
                Settings.CellSize,
                Settings.CellHeight,
                Settings.AgentRadius,
                Settings.AgentHeight,
                Settings.AgentMaxClimb,
                Settings.GroundTolerance,
                -Settings.AgentRadius * 0.2f,
                Settings.CellSize + 2 * Settings.AgentRadius + Settings.ClimbDownDistance,
                -Settings.ClimbDownMaxHeight,
                -Settings.ClimbDownMinHeight,
                0
            );
            addConnections(bl.Build(cfg, JumpLinkType.EDGE_CLIMB_DOWN));
        }

        if (Settings.GenerateEdgeJumpLinks)
        {
            var cfg = new JumpLinkBuilderConfig(
                Settings.CellSize,
                Settings.CellHeight,
                Settings.AgentRadius,
                Settings.AgentHeight,
                Settings.AgentMaxClimb,
                Settings.GroundTolerance,
                -Settings.AgentRadius * 0.2f,
                Settings.EdgeJumpEndDistance,
                -Settings.EdgeJumpMaxDrop,
                -Settings.EdgeJumpMinDrop,
                Settings.EdgeJumpHeight
            );
            addConnections(bl.Build(cfg, JumpLinkType.EDGE_JUMP));
        }

        var navmeshData = DtNavMeshBuilder.CreateNavMeshData(navmeshConfig);

        Console.WriteLine($"built navmesh tile {x}x{z} in {timer.Value().TotalMilliseconds}ms");
        return (navmeshData, vox, builderResult);
    }

    private void FilterClimb(RcHeightfield shf, int climbVoxels)
    {
        if (Settings.Filtering.HasFlag(NavmeshSettings.Filter.LowHangingObstacles))
        {
            // mark non-walkable spans as walkable if their maximum is within climb distance of the span below
            // this allows climbing stairs, walking over curbs, etc
            RcFilters.FilterLowHangingWalkableObstacles(Telemetry, climbVoxels, shf);
        }

        if (Settings.Filtering.HasFlag(NavmeshSettings.Filter.LedgeSpans))
        {
            // mark 'ledge' spans as non-walkable - spans that have too large height distance to the neighbour
            // this reduces the impact of voxelization error
            RcFilters.FilterLedgeSpans(Telemetry, _walkableHeightVoxels, climbVoxels, shf);
        }
    }

    // patched for Mnemosyne (2026-10-04): a step height raised for a few spots (the customization's
    // ClimbRegions) must not reach anywhere else - Eulmore's 1.0 y for one staircase put routes on top
    // of the Canopy's tables and bar counters. Tiles away from the regions build at the default
    // (BuildTile); in a tile that touches one, the span filters keep their raised result only inside
    // the regions, and LimitClimbToRegions cuts the cell-to-cell steps taller than the default outside
    // them. Done on cells rather than the finished polys: a poly joining floor to a table top can be
    // wide and gentle, not a riser (ClimbRisers misses it).
    private bool InClimbRegion(Vector3 at) => customization.ClimbRegions.Any(r =>
        MathF.Abs(at.X - r.Center.X) <= r.HalfExtent.X
        && MathF.Abs(at.Y - r.Center.Y) <= r.HalfExtent.Y
        && MathF.Abs(at.Z - r.Center.Z) <= r.HalfExtent.Z);

    private bool TouchesClimbRegion(Vector3 min, Vector3 max) =>
        _walkableClimbVoxels > _defaultClimbVoxels && customization.ClimbRegions.Any(r =>
            r.Center.X + r.HalfExtent.X >= min.X && r.Center.X - r.HalfExtent.X <= max.X
            && r.Center.Z + r.HalfExtent.Z >= min.Z && r.Center.Z - r.HalfExtent.Z <= max.Z);

    private static Vector3 ColumnPoint(RcHeightfield shf, int x, int z, int y)
        => new(shf.bmin.X + (x + 0.5f) * shf.cs, shf.bmin.Y + y * shf.ch, shf.bmin.Z + (z + 0.5f) * shf.cs);

    private static List<int> SpanAreas(RcHeightfield shf)
    {
        var areas = new List<int>();
        for (int i = 0; i < shf.width * shf.height; ++i)
            for (var span = shf.spans[i]; span != 0; span = shf.Span(span).next)
                areas.Add(shf.Span(span).area);
        return areas;
    }

    private static void SetSpanAreas(RcHeightfield shf, List<int> areas, Func<int, int, int, bool>? where)
    {
        int k = 0;
        for (int z = 0; z < shf.height; ++z)
            for (int x = 0; x < shf.width; ++x)
                for (var span = shf.spans[x + z * shf.width]; span != 0; span = shf.Span(span).next, ++k)
                    if (where == null || where(x, z, shf.Span(span).smax))
                        shf.Span(span).area = areas[k];
    }

    // patched for Mnemosyne (2026-12-26): heights round up to whole voxels, so a step of up to a voxel more
    // than the climb limit can pass as exactly the limit. A character stalls against it (the Lochs, a 0.57 y
    // platform edge at (-601.8, 37.1, 397)). Checked against the unrounded heights, with 0.05 y to spare.
    private void CutRoundedSteps(RcCompactHeightfield chf, NavmeshRasterizer rasterizer, int climbVoxels)
    {
        var limit = climbVoxels * chf.ch + 0.05f;
        for (int z = 0; z < chf.height; ++z)
        {
            for (int x = 0; x < chf.width; ++x)
            {
                var cell = chf.cells[x + z * chf.width];
                for (int i = cell.index; i < cell.index + cell.count; ++i)
                {
                    for (int dir = 0; dir < 4; ++dir)
                    {
                        var con = RcCommons.GetCon(ref chf.spans[i], dir);
                        if (con == RcConstants.RC_NOT_CONNECTED)
                            continue;
                        var nx = x + RcCommons.GetDirOffsetX(dir);
                        var nz = z + RcCommons.GetDirOffsetY(dir);
                        var y = chf.spans[i].y;
                        var ny = chf.spans[chf.cells[nx + nz * chf.width].index + con].y;
                        if (Math.Abs(ny - y) != climbVoxels || !(MathF.Abs((rasterizer.ExactTop(nx, nz, ny) - rasterizer.ExactTop(x, z, y)) ?? 0) > limit))
                            continue;

                        var cut = RcCompactSpanBuilder.NewBuilder(ref chf.spans[i]);
                        RcCommons.SetCon(cut, dir, RcConstants.RC_NOT_CONNECTED);
                        chf.spans[i] = cut.Build();
                    }
                }
            }
        }
    }

    // the steps taller than the default, cut everywhere but the regions
    private void LimitClimbToRegions(RcCompactHeightfield chf)
    {
        for (int z = 0; z < chf.height; ++z)
        {
            for (int x = 0; x < chf.width; ++x)
            {
                var cell = chf.cells[x + z * chf.width];
                for (int i = cell.index; i < cell.index + cell.count; ++i)
                {
                    for (int dir = 0; dir < 4; ++dir)
                    {
                        var con = RcCommons.GetCon(ref chf.spans[i], dir);
                        if (con == RcConstants.RC_NOT_CONNECTED)
                            continue;
                        var nx = x + RcCommons.GetDirOffsetX(dir);
                        var nz = z + RcCommons.GetDirOffsetY(dir);
                        var neighbour = chf.spans[chf.cells[nx + nz * chf.width].index + con];
                        var lowY = Math.Min(chf.spans[i].y, neighbour.y);
                        if (Math.Abs(neighbour.y - chf.spans[i].y) <= _defaultClimbVoxels)
                            continue;
                        if (InClimbRegion(new Vector3(chf.bmin.X + (x + 0.5f) * chf.cs, chf.bmin.Y + lowY * chf.ch, chf.bmin.Z + (z + 0.5f) * chf.cs)))
                            continue;

                        var cut = RcCompactSpanBuilder.NewBuilder(ref chf.spans[i]);
                        RcCommons.SetCon(cut, dir, RcConstants.RC_NOT_CONNECTED);
                        chf.spans[i] = cut.Build();
                    }
                }
            }
        }
    }
}

