using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Editing;
using Seamstress.Core.Model;

namespace Seamstress.Mcp;

/// <summary>
/// alter_pattern: tailoring alterations on the pattern (lengthen or shorten, widen or narrow at a line, take in or let
/// out a seam), with the pieces sewn to the altered edges following so seams stay equal. See docs/MCP.md.
/// </summary>
public static class AlterTools
{
    public static JsonObject Definition() => new()
    {
        ["name"] = "alter_pattern",
        ["description"] = "Alter pattern pieces the way a tailor does, as one undo step. lengthen/shorten: spread or close a piece at a line across it (atY, or line), so everything beyond the line moves amountCm; widen/narrow: the same at a line down it (atX, or line). Pieces sewn to an edge the line crosses follow at the matching point of their own edge (trouser back with front), and pieces cut the same (the other sleeve or leg) get the same change, so seams stay equal; alsoPieceIds alters more pieces at the same line. hinge turns the spread into a slash-and-spread fan, opening most at the far end of the line (flare a hem, add bust room). take_in/let_out: move a sewn edge and the edge it is sewn to amountCm into (or out of) their pieces, so the garment gets 2 x amountCm smaller (or bigger) round there; taperFromCm/taperToCm (distances along the edge from its start) fade it from nothing to the full amount. Draped pieces keep their drape where they did not change and the new cloth is simulated out from there (keepDrape false lays the altered pieces flat instead). Returns the seams on the altered pieces with their lengths before and after and any mismatch.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["operation"] = P("string", "lengthen, shorten, widen, narrow, take_in or let_out."),
                ["pieceId"] = P("string", "The piece to alter."),
                ["amountCm"] = P("number", "How much, in cm (positive). lengthen/widen add it, shorten/narrow take it away at the line; take_in/let_out move each sewn edge this far."),
                ["atY"] = P("number", "lengthen/shorten: the line across the piece at this pattern Y (local cm, 0 is usually the hem)."),
                ["atX"] = P("number", "widen/narrow: the line down the piece at this pattern X (local cm)."),
                ["line"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                    ["description"] = "Instead of atY/atX: any straight line [[x1, y1], [x2, y2]] in the piece's local cm.",
                },
                ["moves"] = P("string", "Which side of the line moves: below or above (a line across; default below, the hem end), left or right (a line down; default right). For a two-point line, right or left of it walking from the first point to the second (default right)."),
                ["hinge"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "number" },
                    ["description"] = "[x, y]: turn the moving side about this point on the line (a fan) instead of sliding it; amountCm is how far the line opens at its far end.",
                },
                ["propagate"] = P("boolean", "Alter pieces sewn to edges the line crosses, so the seams stay equal (default true)."),
                ["twins"] = P("boolean", "Give pieces cut the same as this one (the other sleeve, mirrored legs) the same change (default true for lines, false for seams)."),
                ["alsoPieceIds"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "More pieces to alter at the same line (in their own local cm).",
                },
                ["edge"] = new JsonObject { ["type"] = new JsonArray("integer", "string"), ["description"] = "take_in/let_out: the sewn edge, by number (0-based) or name." },
                ["taperFromCm"] = P("number", "take_in/let_out: where along the edge (cm from its start) the change is nothing."),
                ["taperToCm"] = P("number", "take_in/let_out: where along the edge the change reaches amountCm (and stays beyond)."),
                ["keepDrape"] = P("boolean", "Carry the drape over to the altered pieces (default true); false lays them flat."),
            },
            ["required"] = new JsonArray("operation", "pieceId", "amountCm"),
        },
    };

    public static object Run(GarmentSession session, JsonElement args)
    {
        var ws = session.Workspace;
        string op = (ToolArgs.Str(args, "operation") ?? throw new ArgumentException("operation is required.")).Trim().ToLowerInvariant().Replace('-', '_');
        string pieceId = ToolArgs.Str(args, "pieceId") ?? throw new ArgumentException("pieceId is required.");
        var piece = session.Doc.FindPiece(pieceId) ?? throw new ArgumentException($"Piece '{pieceId}' not found.");
        float amount = ToolArgs.Float(args, "amountCm") ?? throw new ArgumentException("amountCm is required.");
        if (!float.IsFinite(amount) || amount <= 0)
            throw new ArgumentException("amountCm must be above 0; the operation says which way.");
        bool keepDrape = ToolArgs.Bool(args, "keepDrape") ?? true;

        var before = ws.SeamLengthsOf(session.Doc.Garments.SelectMany(g => g.Pieces).Select(p => p.Id).ToHashSet())
            .ToDictionary(s => s.SeamId);
        AlterationOutcome outcome;
        switch (op)
        {
            case "lengthen" or "shorten" or "widen" or "narrow":
            {
                bool across = op is "lengthen" or "shorten";
                var line = LineArg(args, piece, across);
                float signed = op is "lengthen" or "widen" ? amount : -amount;
                var also = (ToolArgs.Strings(args, "alsoPieceIds") ?? new List<string>())
                    .Select(id => line with { PieceId = id }).ToList();
                outcome = ws.AlterAtLine(line, signed, ToolArgs.Bool(args, "propagate") ?? true, ToolArgs.Bool(args, "twins") ?? true, also, keepDrape);
                break;
            }
            case "take_in" or "let_out":
            {
                int edge = ToolArgs.Edge(piece, args, "edge");
                outcome = ws.AlterSeam(pieceId, edge, op == "take_in" ? amount : -amount, ToolArgs.Float(args, "taperFromCm"),
                    ToolArgs.Float(args, "taperToCm"), ToolArgs.Bool(args, "twins") ?? false, keepDrape);
                break;
            }
            default:
                throw new ArgumentException($"operation must be lengthen, shorten, widen, narrow, take_in or let_out, not '{op}'.");
        }

        string Name(string id) => session.Doc.FindPiece(id)?.Name ?? id;
        var seams = outcome.Seams.Select(s =>
        {
            before.TryGetValue(s.SeamId, out var was);
            return new
            {
                seamId = s.SeamId,
                pieceA = s.PieceA,
                edgeA = s.EdgeA,
                lengthACm = MathF.Round(s.LengthA, 2),
                wasACm = was != null ? MathF.Round(was.LengthA, 2) : (float?)null,
                pieceB = s.PieceB,
                edgeB = s.EdgeB,
                lengthBCm = MathF.Round(s.LengthB, 2),
                wasBCm = was != null ? MathF.Round(was.LengthB, 2) : (float?)null,
                mismatchCm = MathF.Round(s.MismatchCm, 2),
                changed = was == null || MathF.Abs(was.LengthA - s.LengthA) > 0.01f || MathF.Abs(was.LengthB - s.LengthB) > 0.01f,
            };
        }).ToList();
        var mismatched = outcome.Seams.Where(s => s.MismatchCm > 0.3f && (!before.TryGetValue(s.SeamId, out var was) || was.MismatchCm + 0.1f < s.MismatchCm)).ToList();
        return new
        {
            ok = true,
            operation = op,
            altered = outcome.Altered.Select(id => new { id, name = Name(id) }),
            drapeCarried = outcome.DrapeCarried.Select(Name),
            drapeReset = outcome.DrapeReset.Select(Name),
            seams,
            circumferenceChangeCm = op is "take_in" or "let_out" ? MathF.Round((op == "take_in" ? -2 : 2) * amount, 2) : (float?)null,
            notes = outcome.Notes,
            advice = mismatched.Count > 0
                ? $"{mismatched.Count} seam(s) now differ by more than 3 mm ({string.Join("; ", mismatched.Take(4).Select(s => $"{s.PieceA} edge {s.EdgeA} {s.LengthA:0.#} vs {s.PieceB} edge {s.EdgeB} {s.LengthB:0.#} cm"))}): the longer side will ease or gather in. Alter the other piece too, or accept it."
                : outcome.DrapeCarried.Count > 0 ? "Simulate to let the altered cloth settle." : null,
        };
    }

    /// <summary>The line to alter at, from atY/atX or line, with its moving side.</summary>
    private static Workspace.AlterLine LineArg(JsonElement args, PatternPiece piece, bool across)
    {
        string? moves = ToolArgs.Str(args, "moves")?.Trim().ToLowerInvariant();
        Vector2? hinge = ToolArgs.Vec2(args, "hinge");
        if (ToolArgs.Points(args, "line") is { } points)
        {
            if (points.Count != 2)
                throw new ArgumentException("line must be two points [[x1, y1], [x2, y2]].");
            var a = points[0];
            var b = points[1];
            var d = b - a;
            var right = new Vector2(d.Y, -d.X);
            return new Workspace.AlterLine(piece.Id, a, b, moves == "left" ? -right : right, hinge);
        }
        var (min, max) = Seamstress.Core.Geometry.Outline.Bounds(piece);
        if (across)
        {
            float y = ToolArgs.Float(args, "atY") ?? throw new ArgumentException($"Give atY (the line across, {min.Y:0.#} to {max.Y:0.#} on this piece) or line.");
            if (y <= min.Y || y >= max.Y)
                throw new ArgumentException($"atY {y:0.#} is off the piece: it runs from {min.Y:0.#} to {max.Y:0.#}.");
            var dir = moves == "above" || moves == "up" ? Vector2.UnitY : -Vector2.UnitY;
            return new Workspace.AlterLine(piece.Id, new Vector2(min.X - 1, y), new Vector2(max.X + 1, y), dir, hinge);
        }
        float x = ToolArgs.Float(args, "atX") ?? throw new ArgumentException($"Give atX (the line down, {min.X:0.#} to {max.X:0.#} on this piece) or line.");
        if (x <= min.X || x >= max.X)
            throw new ArgumentException($"atX {x:0.#} is off the piece: it runs from {min.X:0.#} to {max.X:0.#}.");
        var side = moves == "left" ? -Vector2.UnitX : Vector2.UnitX;
        return new Workspace.AlterLine(piece.Id, new Vector2(x, min.Y - 1), new Vector2(x, max.Y + 1), side, hinge);
    }

    private static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };
}

/// <summary>Reading tool arguments (shared by the alteration, gathering and drape-test tools).</summary>
internal static class ToolArgs
{
    public static string? Str(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static float? Float(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : null;

    public static int? Int(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? (int)MathF.Round(v.GetSingle()) : null;

    public static bool? Bool(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    public static List<string>? Strings(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : null;

    public static Vector2? Vec2(JsonElement a, string k)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.Array)
            return null;
        var n = v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Number).Select(e => e.GetSingle()).ToList();
        if (n.Count != 2)
            throw new ArgumentException($"{k} must be [x, y].");
        return new Vector2(n[0], n[1]);
    }

    public static List<Vector2>? Points(JsonElement a, string k)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.Array)
            return null;
        var points = new List<Vector2>();
        foreach (var p in v.EnumerateArray())
        {
            var n = p.ValueKind == JsonValueKind.Array ? p.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Number).Select(e => e.GetSingle()).ToList() : new List<float>();
            if (n.Count != 2)
                throw new ArgumentException($"Each point of {k} must be [x, y].");
            points.Add(new Vector2(n[0], n[1]));
        }
        return points;
    }

    /// <summary>An edge of a piece given by number or by name.</summary>
    public static int Edge(PatternPiece piece, JsonElement a, string k)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(k, out var v))
            throw new ArgumentException($"{k} is required.");
        int edge = -1;
        if (v.ValueKind == JsonValueKind.Number)
            edge = v.GetInt32();
        else if (v.ValueKind == JsonValueKind.String)
        {
            string name = v.GetString() ?? "";
            edge = piece.EdgeNamed(name);
            if (edge < 0 && !int.TryParse(name, out edge))
                throw new ArgumentException($"{piece.Name} has no edge named '{name}'.");
        }
        if (edge < 0 || edge >= piece.EdgeCount)
            throw new ArgumentException($"{k} {edge} is out of range for '{piece.Name}' (0..{piece.EdgeCount - 1}).");
        return edge;
    }
}
