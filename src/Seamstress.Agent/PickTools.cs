using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Geometry;

namespace Seamstress.Mcp;

/// <summary>The camera arguments render_preview takes, read the same way for the tools that must match its pixels.</summary>
public sealed record PreviewArgs(List<PreviewView> Views, Vector3? Focus, float? SpanMetres, int Width, int Height, bool ShowBody)
{
    public static PreviewArgs Read(GarmentSession session, JsonElement args, string defaultViews = "front,side,back")
    {
        var views = new List<PreviewView>();
        if (Num(args, "yaw") is { } yaw)
            views.Add(new PreviewView("custom", yaw, Num(args, "pitch") ?? 5f));
        else
        {
            foreach (string name in (Str(args, "views") ?? defaultViews).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                views.Add(PreviewRenderer.Named.TryGetValue(name, out var view) ? view
                    : throw new ArgumentException($"Unknown view '{name}'. Use: {string.Join(", ", PreviewRenderer.Named.Keys)}."));
            }
        }
        Vector3? focus = null;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("focus", out var f) && f.ValueKind == JsonValueKind.Array && f.GetArrayLength() == 3)
            focus = new Vector3(f[0].GetSingle(), f[1].GetSingle(), f[2].GetSingle());
        float? span = Num(args, "spanCm") is { } cm ? cm * 0.01f : null;
        if (Str(args, "focusPieceId") is { Length: > 0 } focusId)
        {
            var piece = session.Doc.FindPiece(focusId) ?? throw new ArgumentException($"Piece '{focusId}' not found.");
            var mesh = session.Workspace.MeshFor(session.Doc.GarmentOfPiece(focusId)!).Find(focusId)!;
            var positions = Mesher.CurrentPositions(piece, mesh);
            var lo = positions.Aggregate(new Vector3(float.MaxValue), Vector3.Min);
            var hi = positions.Aggregate(new Vector3(float.MinValue), Vector3.Max);
            focus = (lo + hi) / 2;
            span ??= MathF.Max((hi - lo).Length() * 1.5f, 0.2f);
        }
        int width = (int)(Num(args, "width") ?? 960), height = (int)(Num(args, "height") ?? 480);
        if (width < 8 || height < 8 || width > 8192 || height > 8192)
            throw new ArgumentException("width and height: 8 to 8192 pixels.");
        bool showBody = !(args.ValueKind == JsonValueKind.Object && args.TryGetProperty("showAvatar", out var s) && s.ValueKind == JsonValueKind.False);
        return new PreviewArgs(views, focus, span, width, height, showBody);
    }

    public SceneProbe Probe(GarmentSession session)
        => SceneProbe.Build(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar?.Mesh, Width, Height, Views, Focus, SpanMetres, ShowBody);

    public void Render(GarmentSession session, string path)
        => session.RenderDrapePreviewPng(path, Width, Height, Views, Focus, SpanMetres, ShowBody);

    internal static string? Str(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static float? Num(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : null;

    /// <summary>The camera properties render_preview documents, for tools that take the same ones.</summary>
    public static void AddSchema(JsonObject properties)
    {
        properties["width"] = P("integer", "Image width in pixels (default 960; shared between the views), as render_preview.");
        properties["height"] = P("integer", "Image height in pixels (default 480), as render_preview.");
        properties["views"] = P("string", "Comma-separated views side by side, as render_preview: front, back, side, left, right, quarter, quarter_right, quarter_back, top (default 'front,side,back').");
        properties["yaw"] = P("number", "Custom single view: degrees round the figure (0 = front, 90 = the avatar's left side, 180 = back).");
        properties["pitch"] = P("number", "Custom single view: degrees the camera is raised (default 5).");
        properties["focusPieceId"] = P("string", "Frame this piece, as render_preview.");
        properties["focus"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["description"] = "Frame this point [x, y, z] in metres (with spanCm), as render_preview." };
        properties["spanCm"] = P("number", "Height of the framed area in cm, as render_preview.");
        properties["showAvatar"] = P("boolean", "Draw the body (default true), as render_preview.");
    }

    internal static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };
}

/// <summary><c>pick_render</c>: what is under given pixels of a render_preview image.</summary>
public static class PickTools
{
    public static JsonObject Definition()
    {
        var props = new JsonObject
        {
            ["points"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                ["description"] = "Pixels [[x, y], ...] of the image (0,0 = top left), as in the PNG render_preview writes for the same camera arguments.",
            },
            ["pngPath"] = PreviewArgs.P("string", "Optional: also write the render_preview image for these arguments, with the points marked."),
        };
        PreviewArgs.AddSchema(props);
        return new JsonObject
        {
            ["name"] = "pick_render",
            ["description"] = "Look up what is under pixels of a render_preview image: give the same camera arguments (views or "
                + "yaw/pitch, width, height, focus, spanCm, focusPieceId, showAvatar) and pixel points, and get for each the garment "
                + "and piece there, the point of the piece's pattern in its own cm (what pull_cloth, add_patch and locate_on_piece "
                + "take), the nearest outline edge (index, name, distance in cm) and the 3D position in metres; or the body, or "
                + "nothing. Use it to turn 'that bulge' or 'this hem' in a render into a piece and a pattern place. Changes nothing.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props,
                ["required"] = new JsonArray("points"),
            },
        };
    }

    public static object Pick(GarmentSession session, JsonElement args)
    {
        var camera = PreviewArgs.Read(session, args);
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("points", out var pts) || pts.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Missing required array 'points' ([[x, y], ...]).");
        var points = new List<Vector2>();
        foreach (var p in pts.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() < 2)
                throw new ArgumentException("Each point is [x, y] in pixels.");
            points.Add(new Vector2(p[0].GetSingle(), p[1].GetSingle()));
        }
        if (points.Count > 2000)
            throw new ArgumentException("At most 2000 points at once.");
        var probe = camera.Probe(session);
        var hits = points.Select(p => Describe(probe, p)).ToList();

        string? png = PreviewArgs.Str(args, "pngPath");
        if (png != null)
        {
            camera.Render(session, png);
            var image = RgbaImage.Load(png);
            var draw = new ImageDraw(image);
            foreach (var p in points)
                draw.Cross((int)p.X, (int)p.Y, Math.Max(4, camera.Height / 80), (255, 230, 60));
            Seamstress.Core.IO.PngWriter.WriteRgba(png, draw.Width, draw.Height, draw.Rgba);
        }
        return new
        {
            ok = true,
            width = camera.Width,
            height = camera.Height,
            pngPath = png != null ? Path.GetFullPath(png) : null,
            points = hits,
            note = "patternCm is in the piece's own pattern centimetres; nearestEdge.distanceCm is measured on the pattern. "
                + "A pixel is looked up at its centre, as render_preview samples it (edge pixels blended with the background may say nothing).",
        };
    }

    private static object Describe(SceneProbe probe, Vector2 p)
    {
        int x = (int)MathF.Floor(p.X), y = (int)MathF.Floor(p.Y);
        var pixel = new[] { MathF.Round(p.X, 1), MathF.Round(p.Y, 1) };
        if (x < 0 || y < 0 || x >= probe.Width || y >= probe.Height)
            return new { pixel, hit = "outside", view = (string?)null };
        int i = y * probe.Width + x;
        string view = probe.CameraAt(x).View.Name;
        int item = probe.Item[i];
        if (item == SceneProbe.Nothing)
            return new { pixel, hit = "nothing", view };
        var pos = probe.PositionAt(i)!.Value;
        var position = new[] { MathF.Round(pos.X, 4), MathF.Round(pos.Y, 4), MathF.Round(pos.Z, 4) };
        if (item == SceneProbe.Body)
            return new { pixel, hit = "body", view, position };
        var entry = probe.Pieces[item];
        var pattern = probe.PatternAt(i);
        var (edge, name, dist) = SceneProbe.NearestEdge(entry.Piece, entry.Mesh, pattern);
        return new
        {
            pixel,
            hit = "garment",
            view,
            garmentId = entry.Garment.Id,
            garment = entry.Garment.Name,
            pieceId = entry.Piece.Id,
            piece = entry.Piece.Name,
            patternCm = new[] { MathF.Round(pattern.X, 2), MathF.Round(pattern.Y, 2) },
            nearestEdge = edge < 0 ? null : new { index = edge, name, distanceCm = MathF.Round(dist, 2) },
            position,
        };
    }
}
