using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;

namespace Seamstress.Mcp;

/// <summary>
/// gather_cloth: fullness on purpose. Gathers (a longer edge sewn evenly into a shorter one), elastic (a band along an
/// edge that is shorter at rest) and bunching (a band across a piece that is shorter at rest), each simulated and
/// measured on the draped cloth. See docs/MCP.md.
/// </summary>
public static class GatherTools
{
    /// <summary>Gathers fuller than this are refused: the short edge cannot hold that many folds.</summary>
    private const float MaxGatherRatio = 4f;

    public static JsonObject Definition() => new()
    {
        ["name"] = "gather_cloth",
        ["description"] = "Put fullness into cloth on purpose, simulate it and measure the result on the draped cloth. mode gather: sew a longer edge (pieceAId/edgeA) evenly into a shorter one (pieceBId/edgeB): the mesher puts the same number of points on both, so the extra length becomes even gathers (a gathered skirt into a waistband, a puffed sleeve cap); ratios of 1.2 to 2.5 read as gathers, under 1.05 is only ease, above 4 is refused. mode elastic: cut a band widthCm wide along an edge (as inset_band does) and make it shrink x its length at rest (0.8 = 20% shorter), turning the band in the pattern if its edge runs at a slant (shrinking follows the grain), so it pulls the edge in (waistbands, cuffs, a drawn-in hem). mode bunch: cut the part of a piece between two pattern lines across it (fromCm/toCm along axis y or x) into a band of its own, still sewn to everything, and make it percent shorter at rest along that axis so it ruches (a pushed-up sleeve, a ruched side seam); creases true then sets creases so the folds stay. Each mode simulates the garment (frames, useGpu; works on CPU and CUDA) unless simulate is false, and reports the length on the pattern and on the draped cloth.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["mode"] = P("string", "gather, elastic or bunch."),
                ["pieceAId"] = P("string", "gather: the piece with the longer edge (the fuller one)."),
                ["edgeA"] = EdgeProp("gather: its edge, by number or name."),
                ["pieceBId"] = P("string", "gather: the piece with the shorter edge it is gathered into."),
                ["edgeB"] = EdgeProp("gather: that edge, by number or name."),
                ["reversed"] = P("boolean", "gather: force the sewing direction (as sew_edges); left out, the untwisted way is chosen."),
                ["pieceId"] = P("string", "elastic/bunch: the piece."),
                ["edge"] = EdgeProp("elastic: the edge to put elastic along, by number or name."),
                ["widthCm"] = P("number", "elastic: band width in cm (default 3)."),
                ["shrink"] = P("number", "elastic: the band's length at rest as a share of its cut length, 0.5 to 0.95 (default 0.8)."),
                ["fromCm"] = P("number", "bunch: the first line across the piece, a pattern coordinate along axis (local cm)."),
                ["toCm"] = P("number", "bunch: the second line."),
                ["axis"] = P("string", "bunch: y (default: lines across at fromCm/toCm of pattern Y, bunching along a sleeve or leg) or x."),
                ["percent"] = P("number", "bunch: how much shorter the band is at rest, 1 to 50 (default 25)."),
                ["creases"] = P("boolean", "bunch: set creases on the band after simulating, so its folds stay (default false)."),
                ["channelCm"] = P("number", "bunch: ruche instead of shorten. The band keeps its length and a strip this wide along each of its two sides (the sides across the bunching direction: on a sleeve, the underarm seam) is made percent shorter, like elastic in a channel, so the band buckles into folds. 0 (default) makes the whole band shorter, which only shortens it (pulls a sleeve up) without folds."),
                ["simulate"] = P("boolean", "Simulate the garment afterwards and measure (default true)."),
                ["frames"] = P("integer", "Frames to simulate (default 90)."),
                ["useGpu"] = P("boolean", "Simulate on the GPU when there is one (default true)."),
            },
            ["required"] = new JsonArray("mode"),
        },
    };

    public static object Run(McpToolRegistry tools, GarmentSession session, JsonElement args)
    {
        string mode = (ToolArgs.Str(args, "mode") ?? throw new ArgumentException("mode is required.")).Trim().ToLowerInvariant();
        return mode switch
        {
            "gather" => Gather(tools, session, args),
            "elastic" => Elastic(session, args),
            "bunch" => Bunch(tools, session, args),
            _ => throw new ArgumentException($"mode must be gather, elastic or bunch, not '{mode}'."),
        };
    }

    private static object Gather(McpToolRegistry tools, GarmentSession session, JsonElement args)
    {
        var doc = session.Doc;
        string aId = ToolArgs.Str(args, "pieceAId") ?? throw new ArgumentException("pieceAId is required.");
        string bId = ToolArgs.Str(args, "pieceBId") ?? throw new ArgumentException("pieceBId is required.");
        var pieceA = doc.FindPiece(aId) ?? throw new ArgumentException($"Piece '{aId}' not found.");
        var pieceB = doc.FindPiece(bId) ?? throw new ArgumentException($"Piece '{bId}' not found.");
        int edgeA = ToolArgs.Edge(pieceA, args, "edgeA");
        int edgeB = ToolArgs.Edge(pieceB, args, "edgeB");
        float lengthA = Outline.EdgeLength(pieceA, edgeA), lengthB = Outline.EdgeLength(pieceB, edgeB);
        string? swapped = null;
        if (lengthA < lengthB)
        {
            (pieceA, pieceB, edgeA, edgeB, lengthA, lengthB) = (pieceB, pieceA, edgeB, edgeA, lengthB, lengthA);
            swapped = $"Edge B was the longer one, so {pieceA.Name} is gathered into {pieceB.Name}.";
        }
        float ratio = lengthA / MathF.Max(lengthB, 1e-3f);
        if (ratio > MaxGatherRatio)
            throw new ArgumentException($"{pieceA.Name} edge {edgeA} is {ratio:0.##} times as long as {pieceB.Name} edge {edgeB} ({lengthA:0.#} vs {lengthB:0.#} cm): more than {MaxGatherRatio:0} times cannot gather on one seam. Shorten it (alter_pattern) or add a ruffle tier.");
        string advice = ratio < 1.05f
            ? $"Only {(ratio - 1) * 100:0.#}% fuller: that is ease, not gathers; it will sew smooth."
            : ratio < 1.2f ? "A light ease or a soft gather." : ratio <= 2.5f ? "Reads as gathers." : "Very full: dense gathers; check the short edge's mesh holds them (a finer particle distance helps).";

        var garment = doc.GarmentOfPiece(pieceA.Id)!;
        var existing = garment.Seams.FirstOrDefault(s => (s.A.Matches(pieceA.Id, edgeA) && s.B.Matches(pieceB.Id, edgeB))
                                                       || (s.A.Matches(pieceB.Id, edgeB) && s.B.Matches(pieceA.Id, edgeA)));
        object? sewn = null;
        if (existing == null)
        {
            var sew = new JsonObject { ["pieceAId"] = pieceA.Id, ["edgeA"] = edgeA, ["pieceBId"] = pieceB.Id, ["edgeB"] = edgeB };
            if (ToolArgs.Bool(args, "reversed") is { } reversed)
                sew["reversed"] = reversed;
            sewn = tools.Dispatch("sew_edges", JsonSerializer.SerializeToElement(sew));
        }

        var sim = Simulate(session, garment.Id, args);
        float? drapedA = DrapedEdgeCm(session.Workspace, pieceA, edgeA);
        float? drapedB = DrapedEdgeCm(session.Workspace, pieceB, edgeB);
        return new
        {
            ok = true,
            mode = "gather",
            gathered = new { pieceId = pieceA.Id, piece = pieceA.Name, edge = edgeA, patternCm = MathF.Round(lengthA, 2), drapedCm = Round(drapedA) },
            into = new { pieceId = pieceB.Id, piece = pieceB.Name, edge = edgeB, patternCm = MathF.Round(lengthB, 2), drapedCm = Round(drapedB) },
            gatherRatio = MathF.Round(ratio, 3),
            drapedShare = drapedA is { } da ? MathF.Round(da / lengthA, 3) : (float?)null,
            lengthChangeCm = drapedA is { } d ? MathF.Round(d - lengthA, 2) : (float?)null,
            alreadySewn = existing != null,
            sewn,
            simulation = sim,
            note = swapped,
            advice,
        };
    }

    private static object Elastic(GarmentSession session, JsonElement args)
    {
        var ws = session.Workspace;
        string pieceId = ToolArgs.Str(args, "pieceId") ?? throw new ArgumentException("pieceId is required.");
        var piece = session.Doc.FindPiece(pieceId) ?? throw new ArgumentException($"Piece '{pieceId}' not found.");
        int edge = ToolArgs.Edge(piece, args, "edge");
        float width = ToolArgs.Float(args, "widthCm") ?? 3f;
        float shrink = ToolArgs.Float(args, "shrink") ?? 0.8f;
        float edgeCm = Outline.EdgeLength(piece, edge);

        var made = ws.ElasticBand(pieceId, edge, width, shrink);
        var band = made.Band;
        var garment = session.Doc.GarmentOfPiece(band.Id)!;
        // The band's outer edge: its longest edge not sewn to the piece it was cut from.
        int outer = Enumerable.Range(0, band.EdgeCount)
            .Where(e => !garment.Seams.Any(s => (s.A.Matches(band.Id, e) && s.B.PieceId == pieceId) || (s.B.Matches(band.Id, e) && s.A.PieceId == pieceId)))
            .OrderByDescending(e => Outline.EdgeLength(band, e))
            .DefaultIfEmpty(-1).First();
        float outerCm = outer >= 0 ? Outline.EdgeLength(band, outer) : 0;

        var sim = Simulate(session, garment.Id, args);
        float? draped = outer >= 0 ? DrapedEdgeCm(ws, band, outer) : null;
        return new
        {
            ok = true,
            mode = "elastic",
            band = new { id = band.Id, name = band.Name, outerEdge = outer, widthCm = width },
            shrink = MathF.Round(made.Shrink, 3),
            grain = made.AlongWarp ? "warp (pattern Y)" : "weft (pattern X)",
            turnedDegrees = MathF.Round(made.TurnedDegrees, 1),
            patternCm = MathF.Round(outerCm, 2),
            restCm = MathF.Round(outerCm * made.Shrink, 2),
            drapedCm = Round(draped),
            lengthChangeCm = draped is { } d ? MathF.Round(d - outerCm, 2) : (float?)null,
            lengthChangePercent = draped is { } dp && outerCm > 1e-3f ? MathF.Round((dp / outerCm - 1) * 100, 1) : (float?)null,
            originalEdgeCm = MathF.Round(edgeCm, 2),
            simulation = sim,
            note = MathF.Abs(made.TurnedDegrees) > 0.1f
                ? $"The band ran at a slant, so it was turned {made.TurnedDegrees:0.#} degrees in the pattern (its place in 3D kept) to shrink along its length."
                : null,
            advice = draped is { } dd && outerCm > 0 && dd > outerCm * (made.Shrink + 0.5f * (1 - made.Shrink))
                ? "The band has not drawn in much: the cloth it is sewn to may be holding it out (a stiff fabric or a body in the way), or it needs more frames."
                : null,
        };
    }

    private static object Bunch(McpToolRegistry tools, GarmentSession session, JsonElement args)
    {
        var ws = session.Workspace;
        string pieceId = ToolArgs.Str(args, "pieceId") ?? throw new ArgumentException("pieceId is required.");
        _ = session.Doc.FindPiece(pieceId) ?? throw new ArgumentException($"Piece '{pieceId}' not found.");
        float from = ToolArgs.Float(args, "fromCm") ?? throw new ArgumentException("fromCm is required.");
        float to = ToolArgs.Float(args, "toCm") ?? throw new ArgumentException("toCm is required.");
        bool alongY = (ToolArgs.Str(args, "axis") ?? "y").Trim().ToLowerInvariant() != "x";
        float percent = ToolArgs.Float(args, "percent") ?? 25f;

        float channel = ToolArgs.Float(args, "channelCm") ?? 0f;
        var made = ws.BunchBetween(pieceId, alongY, from, to, percent, channel);
        var band = made.Band;
        var garment = session.Doc.GarmentOfPiece(band.Id)!;
        var (min, max) = Outline.Bounds(band);
        float lo = alongY ? min.Y : min.X, hi = alongY ? max.Y : max.X;

        var sim = Simulate(session, garment.Id, args);
        float? draped = DrapedSpanCm(ws, band, alongY, lo, hi);
        object? creased = null;
        if ((ToolArgs.Bool(args, "creases") ?? false) && draped != null)
            creased = tools.Dispatch("set_creases", JsonSerializer.SerializeToElement(new JsonObject { ["pieceId"] = band.Id }));
        float pattern = hi - lo;
        return new
        {
            ok = true,
            mode = "bunch",
            band = new { id = band.Id, name = band.Name },
            pieces = made.Pieces.Select(p => new { id = p.Id, name = p.Name }),
            axis = alongY ? "y" : "x",
            shrink = MathF.Round(made.Shrink, 3),
            channelCm = channel > 0 ? channel : (float?)null,
            patternCm = MathF.Round(pattern, 2),
            restCm = MathF.Round(pattern * made.Shrink, 2),
            drapedCm = Round(draped),
            lengthChangeCm = draped is { } d ? MathF.Round(d - pattern, 2) : (float?)null,
            lengthChangePercent = draped is { } dp && pattern > 1e-3f ? MathF.Round((dp / pattern - 1) * 100, 1) : (float?)null,
            creases = creased,
            simulation = sim,
            note = made.Pieces.Count > 1 ? $"{made.Pieces.Count} pieces now: the band is sewn to the parts either side of it and to everything the piece was sewn to." : "The lines cover the whole piece, so the whole piece shrinks.",
        };
    }

    private static object? Simulate(GarmentSession session, string garmentId, JsonElement args)
    {
        if (!(ToolArgs.Bool(args, "simulate") ?? true))
            return null;
        int frames = Math.Clamp(ToolArgs.Int(args, "frames") ?? 90, 1, 2000);
        var result = JsonSerializer.SerializeToElement(session.RunSimulation(garmentId, frames, false, ToolArgs.Bool(args, "useGpu") ?? true, true, 12));
        return new
        {
            backend = result.GetProperty("backend").GetString(),
            frames,
            settled = result.GetProperty("settled").GetBoolean(),
            seamGapMetres = result.GetProperty("seamGapMetres").GetSingle(),
            openSeams = result.GetProperty("openSeams").GetArrayLength(),
        };
    }

    /// <summary>The length of a piece's edge on its drape, in cm; null when it is not draped.</summary>
    internal static float? DrapedEdgeCm(Workspace ws, PatternPiece piece, int edge)
    {
        var garment = ws.Document.GarmentOfPiece(piece.Id);
        var mesh = garment == null ? null : ws.MeshFor(garment).Find(piece.Id);
        if (mesh == null || piece.Drape == null || piece.DrapeKey != mesh.Key || edge < 0 || edge >= mesh.EdgeChains.Length)
            return null;
        var positions = Mesher.CurrentPositions(piece, mesh);
        var chain = mesh.EdgeChains[edge];
        float length = 0;
        for (int i = 1; i < chain.Length; i++)
            length += Vector3.Distance(positions[chain[i - 1]], positions[chain[i]]);
        return length * 100;
    }

    /// <summary>
    /// How far apart a band's two ends are on its drape, in cm: the distance between the middles of its vertices at the
    /// low and the high end along the axis. Null when it is not draped.
    /// </summary>
    private static float? DrapedSpanCm(Workspace ws, PatternPiece piece, bool alongY, float lo, float hi)
    {
        var garment = ws.Document.GarmentOfPiece(piece.Id);
        var mesh = garment == null ? null : ws.MeshFor(garment).Find(piece.Id);
        if (mesh == null || piece.Drape == null || piece.DrapeKey != mesh.Key)
            return null;
        var positions = Mesher.CurrentPositions(piece, mesh);
        Vector3 Middle(float at)
        {
            var near = Enumerable.Range(0, mesh.VertexCount).Where(i => MathF.Abs((alongY ? mesh.Points[i].Y : mesh.Points[i].X) - at) < 0.3f).ToList();
            return near.Count == 0 ? Vector3.Zero : near.Aggregate(Vector3.Zero, (s, i) => s + positions[i]) / near.Count;
        }
        return Vector3.Distance(Middle(lo), Middle(hi)) * 100;
    }

    private static float? Round(float? value) => value is { } v ? MathF.Round(v, 2) : null;

    private static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };

    private static JsonObject EdgeProp(string description) => new() { ["type"] = new JsonArray("integer", "string"), ["description"] = description };
}
