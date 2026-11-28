using Lumina;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using System.Numerics;

namespace Mnemosyne.Builder;

// The Cosmoliner: Cosmic Exploration's zipline network (Sinus Ardorum, Phaenna, Oizys, Auxesia).
// Each line is a ClientPath in a layer named ZIPLINE_PATH (ZIPLINE_SPATH on Sinus Ardorum) with a
// small trigger box at its start: run into the box and the game carries you along the path and sets
// you down at a spawn marker near its end. One way only - the return trip is its own line. Found
// 2026-11-14 with `Mnemosyne.Cli transitions` (40-68 lines a planet), the same reading of
// ClientPath, EventRange and PopRange it does for dungeon rides.
//
// Which lines run on a given world is community progress, not layout, so a line here is a line that
// can exist. The service drops one a consumer reports as not carrying it (ZoneService).
public static class Ziplines
{
    private const float TriggerReachXZ = 4f;
    private const float TriggerReachY = 4f;
    private const float LandingReach = 6f;

    /// <summary>One line: run into <paramref name="Entry"/> (the trigger box), be set down at
    /// <paramref name="Exit"/> (the spawn marker at the far end) having travelled <paramref name="Length"/>.</summary>
    public sealed record Line(Vector3 Entry, Vector3 Exit, float Length, uint PathId);

    public static List<Line> Read(GameData game, string bg)
    {
        var paths = new List<(Vector3[] Points, uint Id)>();
        var triggers = new List<Vector3>();
        var pops = new List<Vector3>();
        var basePath = "bg/" + bg[..(bg.IndexOf("/level/", StringComparison.Ordinal) + 1)];
        foreach (var lgbName in new[] { "planlive.lgb", "planevent.lgb", "bg.lgb" })
        {
            LgbFile? lgb;
            try { lgb = game.GetFile<LgbFile>(basePath + "level/" + lgbName); }
            catch { continue; }
            if (lgb == null)
                continue;
            foreach (var layer in lgb.Layers)
            {
                var zipline = layer.Name.Contains("ZIPLINE", StringComparison.OrdinalIgnoreCase);
                foreach (var obj in layer.InstanceObjects)
                {
                    var tr = obj.Transform;
                    var pos = new Vector3(tr.Translation.X, tr.Translation.Y, tr.Translation.Z);
                    if (obj.AssetType.ToString() == "PopRange")
                        pops.Add(pos); // landings are not necessarily in the zipline layer
                    if (!zipline)
                        continue;
                    switch (obj.Object)
                    {
                        case LayerCommon.ClientPathInstanceObject cp:
                            var world = World(tr);
                            var points = (cp.ParentData.ControlPointsArray ?? [])
                                .Select(c => Vector3.Transform(new Vector3(c.Translation.X, c.Translation.Y, c.Translation.Z), world))
                                .ToArray();
                            if (points.Length >= 2)
                                paths.Add((points, obj.InstanceId));
                            break;
                        case LayerCommon.EventRangeInstanceObject:
                            triggers.Add(pos);
                            break;
                    }
                }
            }
        }

        var lines = new List<Line>();
        foreach (var (points, id) in paths)
        {
            var start = points[0];
            var end = points[^1];
            // no trigger, no ride: a path nobody can board is scenery
            var trigger = triggers
                .Where(t => Horizontal(t, start) <= TriggerReachXZ && MathF.Abs(t.Y - start.Y) <= TriggerReachY)
                .OrderBy(t => Vector3.Distance(t, start))
                .Select(t => (Vector3?)t).FirstOrDefault();
            if (trigger is not { } entry)
                continue;
            var landing = pops.Where(p => Vector3.Distance(p, end) <= LandingReach)
                .OrderBy(p => Vector3.Distance(p, end)).Select(p => (Vector3?)p).FirstOrDefault() ?? end;
            var length = 0f;
            for (int i = 1; i < points.Length; ++i)
                length += Vector3.Distance(points[i - 1], points[i]);
            lines.Add(new Line(entry, landing, length, id));
        }
        return lines;
    }

    // S * Rx * Ry * Rz * T, as LgbSceneReader and Mnemosyne.Cli's Transitions
    private static Matrix4x4 World(Lumina.Data.Parsing.Common.Transformation tr) =>
        Matrix4x4.CreateScale(tr.Scale.X, tr.Scale.Y, tr.Scale.Z)
        * Matrix4x4.CreateRotationX(tr.Rotation.X) * Matrix4x4.CreateRotationY(tr.Rotation.Y) * Matrix4x4.CreateRotationZ(tr.Rotation.Z)
        * Matrix4x4.CreateTranslation(tr.Translation.X, tr.Translation.Y, tr.Translation.Z);

    private static float Horizontal(Vector3 a, Vector3 b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
}
