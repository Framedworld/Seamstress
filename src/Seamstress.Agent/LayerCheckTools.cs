using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;

namespace Seamstress.Mcp;

/// <summary>
/// <c>check_layers</c>: where an inner garment pokes out through one worn over it, every spot with its place on both
/// patterns, how deep and how large, and whole pieces lying on the wrong side of another garment. A focused, faster and
/// more detailed look at the layering than <c>critique_outfit</c> gives (no stretch, trim or motion checks, every spot
/// rather than the worst two per pair). Changes nothing.
/// </summary>
public static class LayerCheckTools
{
    public const string ShowThrough = "show_through";
    public const string HemOrder = "hem_order";
    public const string PieceOutside = "piece_outside";
    public const string PieceUnder = "piece_under";

    public static JsonObject Definition() => new()
    {
        ["name"] = "check_layers",
        ["description"] = "Check the layering of the draped outfit, quickly and in detail: for each pair of visible garments where one is "
            + "worn over the other (by layer, then bodyOffsetMm), every spot where the inner one pokes out through the outer one by more "
            + "than the tolerance, as a cluster: the two garments and pieces, the spot in pattern cm on both pieces, how deep (mm), "
            + "how many vertices and how large (cm²), and render_preview arguments looking straight at it. Spots at a free edge of "
            + "the inner piece are hem_order (the hems stacked the wrong way round), the rest show_through. Whole pieces on the wrong "
            + "side are flagged too (piece_outside: most of an inner piece lies over the outer garment, such as a hood that ended up "
            + "over the cloak meant to cover it; piece_under: most of an outer piece lies under the inner garment), from the average "
            + "distance of the piece from the other garment and from the body. Each comes with fixes (tuck_layers, pull_cloth, "
            + "set_garment, reset_drape). Only looks at the drape: no simulation, changes nothing. critique_outfit gives the "
            + "whole-outfit overview; this is the layering in full.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["garmentId"] = P("string", "Only pairs this garment is part of, as the inner or the outer one (default: every pair)."),
                ["toleranceMm"] = P("number", "How far the inner cloth may lie outside the outer surface before it counts, on top of half the outer garment's thickness (default 1)."),
                ["minVertices"] = P("integer", "Smallest cluster reported, in vertices (default 3)."),
                ["maxSpots"] = P("integer", "Most spots listed, deepest and largest first (default 30); counts cover all of them."),
            },
        },
    };

    private static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };

    public sealed class Options
    {
        public string? GarmentId { get; set; }
        public float ToleranceMm { get; set; } = 1f;
        public int MinVertices { get; set; } = 3;
    }

    public sealed record Side(string Garment, string GarmentId, string Piece, string PieceId, Vector2 PatternCm, Vector3 At);

    public sealed record Spot(string Type, string Severity, float Score, Side Inner, Side Outer, float DepthMm, float MeanDepthMm,
        int Vertices, float AreaCm2, float LookYaw, List<CritiqueFix> Fixes, string Description);

    public sealed record WrongSide(string Type, string Severity, float Score, Side Piece, Side Other, int Covered, float Share,
        float MeanOutMm, float? PieceBodyMm, float? OtherBodyMm, float LookYaw, List<CritiqueFix> Fixes, string Description);

    public sealed record PairSummary(string Inner, string Outer, int Checked, int Covered, int Poking, float MaxDepthMm);

    public sealed record Report(List<Spot> Spots, List<WrongSide> WrongSides, List<PairSummary> Pairs);

    public static object Check(GarmentSession session, JsonElement args)
    {
        var options = new Options
        {
            GarmentId = Str(args, "garmentId"),
            ToleranceMm = Math.Clamp(Float(args, "toleranceMm") ?? 1f, 0f, 50f),
            MinVertices = Math.Clamp(Int(args, "minVertices") ?? 3, 1, 1000),
        };
        int max = Math.Clamp(Int(args, "maxSpots") ?? 30, 1, 500);
        var report = Analyse(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar, options);
        var all = report.Spots;
        string summary = all.Count == 0 && report.WrongSides.Count == 0
            ? report.Pairs.Count == 0
                ? "No pair of draped garments where one is worn over the other."
                : $"No layer pokes through: {report.Pairs.Count} pair(s) checked."
            : string.Join(", ", new[]
            {
                report.WrongSides.Count > 0 ? $"{report.WrongSides.Count} piece(s) on the wrong side" : null,
                all.Count(s => s.Type == ShowThrough) is int st and > 0 ? $"{st} show-through spot(s)" : null,
                all.Count(s => s.Type == HemOrder) is int ho and > 0 ? $"{ho} hem(s) stacked the wrong way" : null,
            }.Where(s => s != null));
        return new
        {
            ok = report.WrongSides.Count == 0 && all.All(s => s.Severity is "minor" or "hint"),
            summary,
            counts = new
            {
                showThrough = all.Count(s => s.Type == ShowThrough),
                hemOrder = all.Count(s => s.Type == HemOrder),
                piecesOnWrongSide = report.WrongSides.Count,
            },
            pairs = report.Pairs.Select(p => new
            {
                inner = p.Inner, outer = p.Outer, checkedVertices = p.Checked, coveredVertices = p.Covered,
                pokingVertices = p.Poking, maxDepthMm = p.MaxDepthMm,
            }),
            wrongSide = report.WrongSides.Select(w => new
            {
                type = w.Type,
                severity = w.Severity,
                garment = w.Piece.Garment,
                garmentId = w.Piece.GarmentId,
                piece = w.Piece.Piece,
                pieceId = w.Piece.PieceId,
                otherGarment = w.Other.Garment,
                otherGarmentId = w.Other.GarmentId,
                otherPiece = w.Other.Piece,
                otherPieceId = w.Other.PieceId,
                coveredVertices = w.Covered,
                wrongShare = MathF.Round(w.Share, 2),
                meanOutMm = w.MeanOutMm,
                meanBodyDistanceMm = w.PieceBodyMm is { } a && w.OtherBodyMm is { } b ? new { piece = a, other = b } : null,
                description = w.Description,
                fixes = w.Fixes.Select(Fix),
                look = Look(w.LookYaw, w.Piece.At, 60),
            }),
            listed = Math.Min(max, all.Count),
            total = all.Count,
            spots = all.Take(max).Select((s, i) => new
            {
                rank = i + 1,
                type = s.Type,
                severity = s.Severity,
                score = s.Score,
                inner = SideJson(s.Inner),
                outer = SideJson(s.Outer),
                depthMm = s.DepthMm,
                meanDepthMm = s.MeanDepthMm,
                vertices = s.Vertices,
                areaCm2 = s.AreaCm2,
                description = s.Description,
                fixes = s.Fixes.Select(Fix),
                look = Look(s.LookYaw, s.Inner.At, 30),
            }),
            note = "patternCm is in each piece's own pattern centimetres (what pull_cloth, add_patch and locate_on_piece take): inner "
                + "is the spot on the cloth poking out, outer the place on the garment over it. depthMm is how far the inner cloth "
                + "lies outside the outer surface. look holds render_preview arguments for a close look. Fix the pieces on the wrong "
                + "side first, then tuck_layers for the spots, then check again.",
        };
    }

    private static object SideJson(Side s) => new
    {
        garment = s.Garment,
        garmentId = s.GarmentId,
        piece = s.Piece,
        pieceId = s.PieceId,
        patternCm = new[] { MathF.Round(s.PatternCm.X, 1), MathF.Round(s.PatternCm.Y, 1) },
        at = V(s.At),
    };

    private static object Fix(CritiqueFix f) => new { tool = f.Tool, args = f.Args, note = f.Note };

    private static object Look(float yaw, Vector3 at, int spanCm) => new { yaw, pitch = 10, focus = V(at), spanCm };

    /// <summary>The layering of the draped outfit: every spot poking through and every piece on the wrong side.</summary>
    public static Report Analyse(Document doc, Func<Garment, GarmentMesh> meshFor, Avatar? avatar, Options? options = null)
    {
        options ??= new Options();
        var focus = options.GarmentId == null ? null
            : doc.FindGarment(options.GarmentId) ?? throw new ArgumentException($"Garment '{options.GarmentId}' not found.");
        var scene = OutfitCritic.BuildScene(doc, meshFor, avatar);
        var spots = new List<Spot>();
        var wrong = new List<WrongSide>();
        var pairs = new List<PairSummary>();
        var garments = doc.Garments.Where(g => g.Visible && scene.Of(g).Any(p => p.Draped && !p.Hard)).ToList();
        var areas = new Dictionary<OutfitCritic.PieceData, float[]>();
        var hashes = new Dictionary<Garment, (OutfitCritic.SpatialHash Hash, Vector3 Min, Vector3 Max)>();
        (OutfitCritic.SpatialHash Hash, Vector3 Min, Vector3 Max) HashOf(Garment g)
        {
            if (!hashes.TryGetValue(g, out var h))
            {
                var pieces = scene.Of(g).Where(p => p.Draped && !p.Hard).ToList();
                var (min, max) = Bounds(pieces);
                hashes[g] = h = (OutfitCritic.SpatialHash.Build(pieces, 0.03f), min, max);
            }
            return h;
        }

        foreach (var outer in garments.Where(g => OutfitCritic.IsShell(scene, g)))
        {
            var outerHash = HashOf(outer);
            float threshold = (options.ToleranceMm + outer.ShownThicknessMm * 0.5f) * 0.001f;
            foreach (var inner in garments.Where(g => g != outer && OutfitCritic.CompareLayer(g, outer) < 0
                         && (focus == null || g == focus || outer == focus)))
            {
                int checkedCount = 0, coveredCount = 0, poking = 0;
                float pairMax = 0;
                var wrongPieces = new HashSet<OutfitCritic.PieceData>();

                // Pieces of the inner garment lying over the outer one.
                foreach (var pd in scene.Of(inner).Where(p => p.Draped && !p.Hard))
                {
                    var depth = new float[pd.X.Length];
                    var over = new OutfitCritic.SpatialHash.Hit[pd.X.Length];
                    var values = new List<(int Vertex, float Out, OutfitCritic.SpatialHash.Hit Hit)>();
                    for (int i = 0; i < pd.X.Length; i++)
                    {
                        checkedCount++;
                        if (Covered(scene, pd.X[i], outerHash) is not { } c)
                            continue;
                        values.Add((i, c.Out, c.Hit));
                        if (c.Out > threshold)
                        {
                            depth[i] = c.Out * 1000f;
                            over[i] = c.Hit;
                        }
                    }
                    coveredCount += values.Count;
                    if (WrongSideOf(scene, pd, values, threshold, inner, outer, true) is { } ws)
                    {
                        wrong.Add(ws);
                        wrongPieces.Add(pd);
                    }

                    var hemFlags = new List<int>();
                    var showFlags = new List<int>();
                    foreach (var (v, _, _) in values)
                        if (depth[v] > 0)
                            (pd.NearFreeEdge(v) ? hemFlags : showFlags).Add(v);
                    poking += hemFlags.Count + showFlags.Count;
                    if (hemFlags.Count + showFlags.Count > 0)
                        pairMax = MathF.Max(pairMax, depth.Max());
                    if (wrongPieces.Contains(pd))
                        continue;          // the whole piece is reported; its spots would only repeat it
                    var vertexArea = areas.TryGetValue(pd, out var va) ? va : areas[pd] = VertexAreas(pd);
                    foreach (var (flags, type) in new[] { (hemFlags, HemOrder), (showFlags, ShowThrough) })
                    {
                        foreach (var cluster in OutfitCritic.Clusters(pd, flags).Where(c => c.Count >= options.MinVertices))
                            spots.Add(MakeSpot(scene, type, pd, cluster, depth, over, vertexArea, inner, outer));
                    }
                }

                // Pieces of the outer garment lying under the inner one.
                var innerHash = HashOf(inner);
                foreach (var po in scene.Of(outer).Where(p => p.Draped && !p.Hard && !p.Trim))
                {
                    var values = new List<(int Vertex, float Out, OutfitCritic.SpatialHash.Hit Hit)>();
                    for (int i = 0; i < po.X.Length; i++)
                        if (Covered(scene, po.X[i], innerHash) is { } c && !wrongPieces.Contains(c.Hit.Piece))
                            values.Add((i, -c.Out, c.Hit));   // how far it is *under* the inner surface (an inner piece
                                                              // already reported as lying over it is not counted twice)
                    if (WrongSideOf(scene, po, values, threshold, inner, outer, false) is { } ws)
                        wrong.Add(ws);
                }
                pairs.Add(new PairSummary(inner.Name, outer.Name, checkedCount, coveredCount, poking, MathF.Round(pairMax, 1)));
            }
        }

        spots.Sort((a, b) => b.Score.CompareTo(a.Score));
        wrong.Sort((a, b) => b.Score.CompareTo(a.Score));
        return new Report(spots, wrong, pairs);
    }

    /// <summary>How far the point lies outside the garment surface next to it, where that surface covers it.</summary>
    private static (float Out, OutfitCritic.SpatialHash.Hit Hit)? Covered(OutfitCritic.Scene scene, Vector3 v,
        (OutfitCritic.SpatialHash Hash, Vector3 Min, Vector3 Max) other)
    {
        const float reach = 0.03f;
        if (v.X < other.Min.X - reach || v.Y < other.Min.Y - reach || v.Z < other.Min.Z - reach
            || v.X > other.Max.X + reach || v.Y > other.Max.Y + reach || v.Z > other.Max.Z + reach)
            return null;
        if (other.Hash.Closest(v, reach) is not { } hit)
            return null;
        // Outside() only answers for points lying off the surface along its normal; one lying inside it (negative)
        // is measured the same way, with the sign turned.
        if (OutfitCritic.Outside(scene, v, hit) is { } s)
            return (s, hit);
        var off = v - hit.Point;
        var n = scene.Outward(hit.Point, hit.Normal);
        float d = Vector3.Dot(off, n);
        if (d < 0 && -d >= 0.6f * off.Length())
        {
            if (scene.Avatar != null)
            {
                float dv = scene.Avatar.Sdf.Sample(v, out var bodyNormal);
                float dc = scene.Avatar.Sdf.Sample(hit.Point, out _);
                if (dv != float.MaxValue && dc != float.MaxValue)
                    return MathF.Abs(Vector3.Dot(hit.Normal, bodyNormal)) < 0.5f ? null : (dv - dc, hit);
            }
            return (d, hit);
        }
        return null;
    }

    /// <summary>
    /// The piece lies on the wrong side of the other garment as a whole: most of the part of it the other garment
    /// covers is on the wrong side, on average by more than the tolerance.
    /// </summary>
    private static WrongSide? WrongSideOf(OutfitCritic.Scene scene, OutfitCritic.PieceData pd,
        List<(int Vertex, float Out, OutfitCritic.SpatialHash.Hit Hit)> values, float threshold, Garment inner, Garment outer, bool isInner)
    {
        int need = Math.Max(12, pd.X.Length / 4);
        if (values.Count < need)
            return null;
        int bad = values.Count(v => v.Out > threshold);
        float share = bad / (float)values.Count;
        float mean = values.Average(v => v.Out);
        if (share < 0.6f || mean <= threshold)
            return null;
        var other = values.GroupBy(v => v.Hit.Piece).MaxBy(g => g.Count())!;
        var otherPd = other.Key;
        int centre = Nearest(pd, values.Aggregate(Vector3.Zero, (s, v) => s + pd.X[v.Vertex]) / values.Count);
        float? pieceBody = null, otherBody = null;
        if (scene.Avatar != null)
        {
            var dp = values.Select(v => scene.Avatar.Sdf.Sample(pd.X[v.Vertex], out _)).Where(d => d != float.MaxValue).ToList();
            var dq = values.Select(v => scene.Avatar.Sdf.Sample(v.Hit.Point, out _)).Where(d => d != float.MaxValue).ToList();
            if (dp.Count > 0 && dq.Count > 0)
            {
                pieceBody = MathF.Round(dp.Average() * 1000f, 1);
                otherBody = MathF.Round(dq.Average() * 1000f, 1);
            }
        }
        float meanMm = MathF.Round(mean * 1000f, 1);
        float score = Math.Clamp(70f + meanMm * 0.5f + share * 10f, 70f, 95f);
        var piece = SideOf(pd, centre);
        var otherSide = SideOf(otherPd, other.First().Hit.Vertex);
        var fixes = new List<CritiqueFix>();
        string description;
        if (isInner)
        {
            description = $"{pd.Piece.Name} of {inner.Name} lies over {outer.Name} ({otherPd.Piece.Name}), which is worn over it: "
                + $"{share:P0} of the {values.Count} vertices {outer.Name} covers are outside it, on average {meanMm:0.#} mm"
                + (pieceBody is { } a && otherBody is { } b ? $" ({a:0} mm from the body against {b:0} mm for {outer.Name})." : ".");
            fixes.Add(new CritiqueFix("reset_drape", new() { ["garmentId"] = outer.Id },
                $"Drape {outer.Name} again from its arrangement so it goes on over {inner.Name}: reset_drape it, then simulate it "
                + "(selfCollision true). tuck_layers cannot move a whole piece back under."));
            fixes.Add(new CritiqueFix("set_garment", new() { ["garmentId"] = inner.Id, ["layer"] = outer.Layer + 1 },
                $"If {pd.Piece.Name} is meant to be worn over {outer.Name} (a hood up over a cloak), make {inner.Name} the outer layer instead."));
        }
        else
        {
            description = $"{pd.Piece.Name} of {outer.Name} lies under {inner.Name} ({otherPd.Piece.Name}), which it is worn over: "
                + $"{share:P0} of its {values.Count} vertices next to {inner.Name} are inside it, on average {meanMm:0.#} mm"
                + (pieceBody is { } a && otherBody is { } b ? $" ({a:0} mm from the body against {b:0} mm for {inner.Name})." : ".");
            fixes.Add(new CritiqueFix("reset_drape", new() { ["garmentId"] = outer.Id },
                $"Drape {outer.Name} again so {pd.Piece.Name} goes on over {inner.Name}: reset_drape it, check its arrangement lies "
                + $"outside {inner.Name} (arrange_piece_3d), then simulate it (selfCollision true)."));
            fixes.Add(new CritiqueFix("set_garment", new() { ["garmentId"] = outer.Id, ["bodyOffsetMm"] = MathF.Round(outer.BodyOffset + meanMm + 3f, 1) },
                $"Give {outer.Name} more room over {inner.Name} before simulating it again."));
        }
        return new WrongSide(isInner ? PieceOutside : PieceUnder, "critical", MathF.Round(score, 1), piece, otherSide, values.Count, share,
            meanMm, pieceBody, otherBody, Yaw(scene, piece.At), fixes, description);
    }

    private static Spot MakeSpot(OutfitCritic.Scene scene, string type, OutfitCritic.PieceData pd, List<int> cluster, float[] depth,
        OutfitCritic.SpatialHash.Hit[] over, float[] vertexArea, Garment inner, Garment outer)
    {
        int worst = cluster.MaxBy(v => depth[v]);
        float max = depth[worst];
        float mean = cluster.Average(v => depth[v]);
        float area = cluster.Sum(v => vertexArea[v]);
        var hit = over[worst];
        var innerSide = SideOf(pd, worst);
        var outerSide = SideOf(hit.Piece, hit.Vertex);
        float score = type == HemOrder
            ? Math.Clamp(35f + max * 2f + MathF.Log2(cluster.Count + 1) * 4f, 35f, 85f)
            : Math.Clamp(30f + max * 2f + MathF.Log2(cluster.Count + 1) * 5f, 30f, 88f);
        if (max < 2f && cluster.Count < 6)
            score = MathF.Min(score, 38f);    // a graze: worth a tuck, not a re-drape
        string severity = score >= 70 ? "critical" : score >= 40 ? "major" : score >= 15 ? "minor" : "hint";
        var p = pd.Mesh.Points[worst];
        var fixes = new List<CritiqueFix>
        {
            new("tuck_layers", new() { ["garmentId"] = inner.Id },
                $"Moves the poking cloth of {inner.Name} back under {outer.Name} without simulating (lifts {outer.Name} a little where there is no room)."),
        };
        string description;
        if (type == HemOrder)
        {
            description = $"The edge of {inner.Name} ({pd.Piece.Name}) lies on the outside of {outer.Name} ({hit.Piece.Piece.Name}) over "
                + $"{cluster.Count} vertices ({area:0.#} cm²), up to {max:0.#} mm out: the hems are stacked the wrong way round.";
            fixes.Add(new CritiqueFix("pull_cloth", new()
            {
                ["pieceId"] = pd.Piece.Id,
                ["x"] = MathF.Round(p.X, 1),
                ["y"] = MathF.Round(p.Y, 1),
                ["radiusCm"] = Math.Clamp(MathF.Round(MathF.Sqrt(area) * 0.8f + 2f), 3f, 15f),
                ["outCm"] = -MathF.Max(1f, MathF.Round(max / 10f + 1f, 1)),
            }, $"Push the edge in under {outer.Name}, or shorten {inner.Name} so it ends above it; then simulate {outer.Name} with selfCollision true."));
        }
        else
        {
            description = $"{inner.Name} ({pd.Piece.Name}) pokes out through {outer.Name} ({hit.Piece.Piece.Name}): {cluster.Count} "
                + $"vertices ({area:0.#} cm²), up to {max:0.#} mm and {mean:0.#} mm on average.";
            fixes.Add(new CritiqueFix("set_garment", new() { ["garmentId"] = outer.Id, ["bodyOffsetMm"] = MathF.Round(outer.BodyOffset + max + 2f, 1) },
                $"Give {outer.Name} more room over what is under it, then simulate it with selfCollision true. "
                + $"If {inner.Name} is simply larger than {outer.Name} here, take it in instead."));
        }
        return new Spot(type, severity, MathF.Round(score, 1), innerSide, outerSide, MathF.Round(max, 1), MathF.Round(mean, 1),
            cluster.Count, MathF.Round(area, 1), Yaw(scene, innerSide.At), fixes, description);
    }

    private static Side SideOf(OutfitCritic.PieceData pd, int vertex)
    {
        int v = Math.Clamp(vertex, 0, Math.Max(0, pd.X.Length - 1));
        return new Side(pd.Garment.Name, pd.Garment.Id, pd.Piece.Name, pd.Piece.Id,
            pd.Mesh.Points.Length > 0 ? pd.Mesh.Points[v] : Vector2.Zero,
            pd.X.Length > 0 ? pd.X[v] : pd.Piece.Placement.Position);
    }

    /// <summary>The share of the piece's pattern area (cm²) each vertex stands for: a third of each triangle round it.</summary>
    private static float[] VertexAreas(OutfitCritic.PieceData pd)
    {
        var area = new float[pd.Mesh.Points.Length];
        var t = pd.Mesh.Triangles;
        var pts = pd.Mesh.Points;
        for (int k = 0; k + 2 < t.Length; k += 3)
        {
            var a = pts[t[k]];
            var b = pts[t[k + 1]];
            var c = pts[t[k + 2]];
            float third = MathF.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X)) / 6f;
            area[t[k]] += third;
            area[t[k + 1]] += third;
            area[t[k + 2]] += third;
        }
        return area;
    }

    /// <summary>
    /// The render_preview yaw that looks straight at a point: along the body's outward direction there when there is an
    /// avatar, otherwise from the outfit's centre line.
    /// </summary>
    internal static float Yaw(OutfitCritic.Scene scene, Vector3 at)
    {
        if (scene.Avatar != null && scene.Avatar.Sdf.Sample(at, out var n) != float.MaxValue && float.IsFinite(n.X)
            && n.X * n.X + n.Z * n.Z > 0.09f)
            return MathF.Round(MathF.Atan2(n.X, n.Z) * 180f / MathF.PI / 5f) * 5f;
        var d = at - scene.Axis;
        float yaw = d.X * d.X + d.Z * d.Z > 1e-6f ? MathF.Atan2(d.X, d.Z) * 180f / MathF.PI : 0f;
        return MathF.Round(yaw / 5f) * 5f;
    }

    private static int Nearest(OutfitCritic.PieceData pd, Vector3 p)
        => pd.X.Length == 0 ? 0 : Enumerable.Range(0, pd.X.Length).MinBy(i => Vector3.DistanceSquared(pd.X[i], p));

    private static (Vector3 Min, Vector3 Max) Bounds(IEnumerable<OutfitCritic.PieceData> pieces)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var pd in pieces)
            foreach (var p in pd.X)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        return (min, max);
    }

    private static float[] V(Vector3 v) => new[] { MathF.Round(v.X, 3), MathF.Round(v.Y, 3), MathF.Round(v.Z, 3) };

    private static string? Str(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int? Int(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
    private static float? Float(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : null;
}
