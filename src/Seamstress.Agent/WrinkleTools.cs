using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Editing;
using Seamstress.Core.Model;

namespace Seamstress.Mcp;

/// <summary><c>match_wrinkles</c>: the wrinkles of a reference picture laid into the garments' patterns as fold lines.</summary>
public static class WrinkleTools
{
    /// <summary>Fold lines this tool makes are named with this prefix, so running it again replaces them.</summary>
    public const string LinePrefix = "wrinkle";

    public static JsonObject Definition() => new()
    {
        ["name"] = "match_wrinkles",
        ["description"] = "Read the wrinkles in a reference picture (concept art, a photo) and lay them into the garments as fold lines, "
            + "so the cloth buckles where the reference's does. The creases (the shadowed valleys of the folds; with include, the lit "
            + "ridges too) are found in the figure, followed from the reference onto the outfit seen from the same angle (the two "
            + "figures lined up row by row, legs to legs and body to body), and cut where they leave a piece. Without apply it only "
            + "reports what it found and writes an overlay (the reference with the wrinkles found | the outfit with them laid on); "
            + "with apply each becomes a fold line (valley for a crease) on its piece, the piece keeps its drape, and wrinkle lines "
            + "from an earlier run on those pieces are replaced. Simulate the garments afterwards (stiff cloth: set_creases after) so "
            + "they fold along them. Works best on the parts of the reference the garment covers face-on (front view for a front "
            + "picture).",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["referencePath"] = P("string", "The reference image."),
                ["garmentIds"] = P("string", "Comma-separated garment IDs to lay wrinkles on (default: every visible garment)."),
                ["pieceIds"] = P("string", "Comma-separated piece IDs: only these pieces (sleeves but not fronts with pockets on them)."),
                ["bandPercent"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["description"] = "[from, to]: only read the reference between these heights, as percentages of the figure from the top (0) to the feet (100): [55, 97] for trousers, so a jacket hem, a belt or a holster over the hips are not taken for trouser creases." },
                ["view"] = P("string", "The view the reference shows: front, back, side, quarter, ... (default front)."),
                ["yaw"] = P("number", "Instead of view: degrees round the figure (0 = front)."),
                ["pitch"] = P("number", "With yaw: degrees the camera is raised (default 4)."),
                ["include"] = P("string", "valleys (default: the creases), ridges, or both."),
                ["sensitivity"] = P("number", "0..1: how many wrinkles are kept, from only the strongest (0) to many (1) (default 0.5)."),
                ["foldWidthPercent"] = P("number", "Width of a fold as a percentage of the figure's height: the scale wrinkles are looked for at (default 0.45; larger finds broader folds)."),
                ["minLengthCm"] = P("number", "Shortest wrinkle kept, in pattern cm (default 6)."),
                ["maxPerPiece"] = P("integer", "Most wrinkles laid on one piece, longest and strongest first (default 6)."),
                ["maxAngle"] = P("number", "Fold angle in degrees of the strongest wrinkle; weaker ones fold less, down to half (default 40)."),
                ["strengthPercent"] = P("number", "How firmly the fold lines hold their angle, 0-100 (default 50)."),
                ["apply"] = P("boolean", "Lay them in as fold lines (default false: only report and write the overlay)."),
                ["outputPath"] = P("string", "Overlay PNG to write (default: next to the reference, *_wrinkles.png)."),
                ["height"] = P("integer", "Height in pixels the reference is read at (default 900)."),
                ["compare"] = P("boolean", "Also read the wrinkles of the outfit as it is now, rendered from the same view, and compare the feel region by region (default true)."),
            },
            ["required"] = new JsonArray("referencePath"),
        },
    };

    private static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };

    public static object Match(GarmentSession session, JsonElement args)
    {
        string referencePath = Str(args, "referencePath") ?? throw new ArgumentException("Missing required string 'referencePath'.");
        if (!File.Exists(referencePath))
            throw new ArgumentException($"No reference image at '{referencePath}'.");
        var view = Float(args, "yaw") is { } yaw
            ? new PreviewView("custom", yaw, Float(args, "pitch") ?? 4f)
            : PreviewRenderer.Named.TryGetValue(Str(args, "view") ?? "front", out var named) ? named
            : throw new ArgumentException($"Unknown view '{Str(args, "view")}'. Use: {string.Join(", ", PreviewRenderer.Named.Keys)}.");
        string include = (Str(args, "include") ?? "valleys").ToLowerInvariant();
        if (include is not ("valleys" or "ridges" or "both"))
            throw new ArgumentException("include: valleys, ridges or both.");
        HashSet<string>? garmentIds = null;
        if (Str(args, "garmentIds") is { Length: > 0 } list)
        {
            garmentIds = new HashSet<string>();
            foreach (var id in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                garmentIds.Add((session.Doc.FindGarment(id) ?? throw new ArgumentException($"Garment '{id}' not found.")).Id);
        }
        var options = new WrinkleMatcher.Options(
            Sensitivity: Math.Clamp(Float(args, "sensitivity") ?? 0.5f, 0, 1),
            FoldWidthShare: Math.Clamp(Float(args, "foldWidthPercent") ?? 0.45f, 0.1f, 3f) / 100f,
            Valleys: include != "ridges",
            Ridges: include != "valleys");
        float minLengthCm = Math.Max(1, Float(args, "minLengthCm") ?? 6f);
        int maxPerPiece = Math.Clamp((int)(Float(args, "maxPerPiece") ?? 6f), 1, 40);
        float maxAngle = Math.Clamp(Float(args, "maxAngle") ?? 40f, 1, InternalLine.MaxFoldAngle);
        float strength = Math.Clamp(Float(args, "strengthPercent") ?? 50f, 0, 100) / 100f;
        int height = Math.Clamp((int)(Float(args, "height") ?? 900f), 200, 3000);

        var original = RgbaImage.Load(referencePath);
        int width = Math.Clamp((int)MathF.Round(height * original.Width / (float)original.Height), 32, 4 * height);
        var reference = original.Resize(width, height);
        var refMask = ReferenceComparer.Segment(reference);
        var found = WrinkleMatcher.Detect(reference, refMask, options);
        var scene = WrinkleMatcher.Rasterize(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar?.Mesh, width, height, view);
        var allFound = found;            // the feel is compared over the whole figure
        // Only the band of the reference asked for.
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("bandPercent", out var band) && band.ValueKind == JsonValueKind.Array
            && band.GetArrayLength() == 2 && ReferenceComparer.Bounds(refMask, width, height) is { } figure)
        {
            float top = figure.MinY + band[0].GetSingle() / 100f * figure.Height, bottom = figure.MinY + band[1].GetSingle() / 100f * figure.Height;
            found = found.Select(w => w with { Pixels = w.Pixels.Where(p => p.Y >= top && p.Y <= bottom).ToList() })
                .Where(w => w.Pixels.Count >= 2).ToList();
        }
        var placed = WrinkleMatcher.Place(found, refMask, width, height, scene, garmentIds, minLengthCm);
        if (Str(args, "pieceIds") is { Length: > 0 } pieceList)
        {
            var only = pieceList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
            placed = placed.Where(p => only.Contains(p.PieceId)).ToList();
        }
        var chosen = placed.GroupBy(p => p.PieceId)
            .SelectMany(g => g.OrderByDescending(p => p.Strength * p.LengthCm).Take(maxPerPiece))
            .ToList();

        string outputPath = Str(args, "outputPath") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(referencePath))!,
            Path.GetFileNameWithoutExtension(referencePath) + "_wrinkles.png");
        WrinkleMatcher.WriteOverlay(outputPath, reference, found, chosen, scene);

        // The feel: the reference's wrinkles beside the outfit's own, region by region.
        object? feel = null;
        if (Bool(args, "compare") ?? true)
        {
            string renderPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPath))!,
                Path.GetFileNameWithoutExtension(outputPath) + "_outfit.png");
            session.RenderDrapePreviewPng(renderPath, width, height, new[] { view }, null, null, true, outlines: false);   // seams drawn as lines would read as creases
            var rendered = RgbaImage.Load(renderPath);
            if (rendered.Width != width || rendered.Height != height)
                rendered = rendered.Resize(width, height);
            var renMask = ReferenceComparer.SegmentRender(rendered);
            var own = WrinkleMatcher.Detect(rendered, renMask, options);
            var refFeel = WrinkleMatcher.FeelByRegion(allFound, refMask, width, height);
            var ownFeel = WrinkleMatcher.FeelByRegion(own, renMask, width, height);
            feel = refFeel.Zip(ownFeel, (r, o) => new
            {
                region = r.Region,
                reference = new { r.Count, r.Density, r.Across, r.Diagonal, r.Down },
                outfit = new { o.Count, o.Density, o.Across, o.Diagonal, o.Down },
                hint = Hint(r, o),
            }).ToList();
        }

        float Angle(WrinkleMatcher.PlacedWrinkle p) => MathF.Round(maxAngle * Math.Clamp(0.5f + 0.25f * (p.Strength - 1), 0.5f, 1f), 1);
        int applied = 0;
        bool apply = Bool(args, "apply") ?? false;
        if (apply)
        {
            var specs = chosen.Select((p, i) => new Workspace.FoldLineSpec(p.PieceId,
                p.Pattern.Select(q => new PatternPoint(q.X, q.Y)).ToList(), Angle(p), p.Valley, strength, $"{LinePrefix} {i + 1}")).ToList();
            applied = session.Workspace.AddFoldLinesKeepingShape(specs, LinePrefix, "Match wrinkles").Count;
        }

        return new
        {
            ok = true,
            overlayPath = Path.GetFullPath(outputPath),
            overlay = "reference with the wrinkles found (dim) and those laid on the garments (bright: red creases, cyan ridges) | the outfit "
                + "from the same view, one grey per piece, with them laid on",
            wrinklesFound = found.Count,
            feel,
            feelNote = feel == null ? null : "density is crease length for the band's size (comparable between the two); across/diagonal/down "
                + "are the shares of it running each way. The outfit's render is lit differently from the reference: compare the "
                + "balance and direction more than the exact numbers.",
            onGarments = placed.Count,
            chosen = chosen.Count,
            applied,
            pieces = chosen.GroupBy(p => (p.GarmentId, p.PieceId, p.PieceName)).Select(g => new
            {
                garmentId = g.Key.GarmentId,
                pieceId = g.Key.PieceId,
                piece = g.Key.PieceName,
                wrinkles = g.Select(p => new
                {
                    kind = p.Valley ? "crease" : "ridge",
                    lengthCm = MathF.Round(p.LengthCm, 1),
                    strength = MathF.Round(p.Strength, 2),
                    foldAngle = Angle(p),
                    from = new[] { MathF.Round(p.Pattern[0].X, 1), MathF.Round(p.Pattern[0].Y, 1) },
                    to = new[] { MathF.Round(p.Pattern[^1].X, 1), MathF.Round(p.Pattern[^1].Y, 1) },
                }),
            }),
            note = apply
                ? "Laid in as fold lines named 'wrinkle N' (replacing earlier ones on those pieces); the drapes were kept. Simulate the garments so they fold along them."
                : "Nothing changed. Look at the overlay, then run again with apply: true (adjust sensitivity, foldWidthPercent or garmentIds first if needed).",
        };
    }

    private static string Hint(WrinkleMatcher.Feel reference, WrinkleMatcher.Feel outfit)
    {
        string Way(WrinkleMatcher.Feel f) => f.Across >= f.Diagonal && f.Across >= f.Down ? "across (stacked folds)"
            : f.Diagonal >= f.Down ? "diagonally (pulls and drag lines)" : "down (hanging folds)";
        if (reference.Density < 0.05f && outfit.Density < 0.05f)
            return "Smooth in both.";
        float ratio = reference.Density > 1e-3f ? outfit.Density / reference.Density : 9;
        string amount = ratio < 0.6f ? $"far fewer creases than the reference ({ratio:0.##}x): add folds here"
            : ratio < 0.85f ? $"somewhat fewer creases than the reference ({ratio:0.##}x)"
            : ratio > 1.6f ? $"far more creases than the reference ({ratio:0.##}x): smooth it, or the folds are too small and many"
            : ratio > 1.2f ? $"somewhat more creases than the reference ({ratio:0.##}x)"
            : "about as creased as the reference";
        string way = Way(reference) == Way(outfit) ? $"both run mostly {Way(reference)}"
            : $"the reference's run mostly {Way(reference)}, the outfit's {Way(outfit)}";
        return $"{char.ToUpperInvariant(amount[0])}{amount[1..]}; {way}.";
    }

    private static string? Str(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static float? Float(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : null;

    private static bool? Bool(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
}
