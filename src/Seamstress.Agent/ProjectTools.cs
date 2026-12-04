using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Geometry;
using Seamstress.Core.IO;
using Seamstress.Core.Model;

namespace Seamstress.Mcp;

/// <summary>
/// <c>project_texture</c>: a reference picture projected onto the draped garments from the camera it was taken with, and
/// baked into one fit-to-piece texture per pattern piece.
/// </summary>
public static class ProjectTools
{
    public static JsonObject Definition() => new()
    {
        ["name"] = "project_texture",
        ["description"] = "Project a reference picture (concept art, a photo, a painted-over render) onto the draped garments from "
            + "the view it shows, and bake what each piece shows into a texture of its own: every texel of the piece is followed "
            + "to its place on the drape, seen from that camera, and takes the picture's colour there when that place is in "
            + "sight (not hidden by the body, another piece or another part of the same piece). Texels the camera cannot see "
            + "take the piece's mean seen colour (unseen: mean) or keep what the piece shows now (unseen: keep). Each piece gets "
            + "a new material with its texture fitted to the piece (repeat 0), so the result follows the pattern when the cloth "
            + "moves. With align: figure (default) the reference's figure is lined up with the render's row by row (any framing, "
            + "same view); with align: camera the picture must be framed exactly as render_preview frames this view at the "
            + "picture's aspect (a render you painted over). The picture's own light and shade are baked in and the renderer "
            + "lights the cloth on top. Writes the PNGs to outputDir. Drape first: textures follow the drape at the time.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["referencePath"] = PreviewArgs.P("string", "The picture to project."),
                ["view"] = PreviewArgs.P("string", "The view the picture shows: front, back, side, quarter, ... (default front)."),
                ["yaw"] = PreviewArgs.P("number", "Instead of view: degrees round the figure (0 = front, 90 = the avatar's left)."),
                ["pitch"] = PreviewArgs.P("number", "With yaw: degrees the camera is raised (default 4)."),
                ["garmentIds"] = PreviewArgs.P("string", "Comma-separated garment IDs to texture (default: every visible garment)."),
                ["pieceIds"] = PreviewArgs.P("string", "Comma-separated piece IDs: only these pieces."),
                ["pxPerCm"] = PreviewArgs.P("number", "Texture pixels per cm of pattern (default 4)."),
                ["maxSize"] = PreviewArgs.P("integer", "Largest texture side in pixels (default 2048)."),
                ["blend"] = PreviewArgs.P("number", "0..1: how much of the picture's colour replaces what the piece shows now where it is seen (default 1)."),
                ["unseen"] = PreviewArgs.P("string", "mean (default): texels out of sight take the piece's mean seen colour; keep: they keep what the piece shows now."),
                ["align"] = PreviewArgs.P("string", "figure (default): line the picture's figure up with the render's; camera: the picture is framed exactly as render_preview frames this view."),
                ["height"] = PreviewArgs.P("integer", "Height in pixels the picture is lined up at (default 1000; colours are read from the full picture)."),
                ["outputDir"] = PreviewArgs.P("string", "Folder for the textures (default: next to the picture, <name>_textures)."),
            },
            ["required"] = new JsonArray("referencePath"),
        },
    };

    public static object Project(GarmentSession session, JsonElement args)
    {
        string referencePath = PreviewArgs.Str(args, "referencePath") ?? throw new ArgumentException("Missing required string 'referencePath'.");
        var view = FitTools.ReadView(args);
        float pxPerCm = Math.Clamp(PreviewArgs.Num(args, "pxPerCm") ?? 4f, 0.25f, 40f);
        int maxSize = Math.Clamp((int)(PreviewArgs.Num(args, "maxSize") ?? 2048), 16, 8192);
        float blend = Math.Clamp(PreviewArgs.Num(args, "blend") ?? 1f, 0f, 1f);
        string unseen = (PreviewArgs.Str(args, "unseen") ?? "mean").ToLowerInvariant();
        if (unseen is not ("mean" or "keep"))
            throw new ArgumentException("unseen: mean or keep.");
        string align = (PreviewArgs.Str(args, "align") ?? "figure").ToLowerInvariant();
        if (align is not ("figure" or "camera"))
            throw new ArgumentException("align: figure or camera.");
        int h = Math.Clamp((int)(PreviewArgs.Num(args, "height") ?? 1000), 200, 4000);
        string outputDir = Path.GetFullPath(PreviewArgs.Str(args, "outputDir") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(referencePath))!,
            Path.GetFileNameWithoutExtension(referencePath) + "_textures"));

        HashSet<string>? garmentIds = null;
        if (PreviewArgs.Str(args, "garmentIds") is { Length: > 0 } gl)
        {
            garmentIds = new HashSet<string>();
            foreach (var id in gl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                garmentIds.Add((session.Doc.FindGarment(id) ?? throw new ArgumentException($"Garment '{id}' not found.")).Id);
        }
        HashSet<string>? pieceIds = null;
        if (PreviewArgs.Str(args, "pieceIds") is { Length: > 0 } pl)
        {
            pieceIds = new HashSet<string>();
            foreach (var id in pl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                pieceIds.Add((session.Doc.FindPiece(id) ?? throw new ArgumentException($"Piece '{id}' not found.")).Id);
        }

        var original = RgbaImage.Load(referencePath);
        int w = Math.Clamp((int)MathF.Round(h * original.Width / (float)original.Height), 32, 4 * h);
        var probe = SceneProbe.Build(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar?.Mesh, w, h, new[] { view }, null, null, true);
        var cam = probe.Cameras[0];
        var renMask = probe.Mask;
        bool[]? refMask = null;
        ReferenceComparer.Frame? rf = null, nf = null;
        if (align == "figure")
        {
            refMask = ReferenceComparer.Segment(original.Resize(w, h));
            rf = ReferenceComparer.Bounds(refMask, w, h);
            nf = ReferenceComparer.Bounds(renMask, w, h);
            if (rf == null)
                throw new InvalidOperationException("No figure found in the picture; use align: camera for a picture framed like render_preview.");
            if (nf == null)
                throw new InvalidOperationException("Nothing is rendered from this view.");
        }
        float cmPerPx = 100f / cam.PixelsPerMetre;
        float tolerance = MathF.Max(1.5f, 3f * cmPerPx);
        float sx = original.Width / (float)w, sy = original.Height / (float)h;

        // Where the colour of a render pixel comes from in the picture, or null where the picture shows no figure.
        Vector3? Sample(float x, float y)
        {
            Vector2 at = new(x, y);
            if (align == "figure")
            {
                if (WrinkleMatcher.MapToRender(at, renMask, w, nf!, refMask!, w, h, rf!) is not { } r)
                    return null;
                int rx = (int)r.X, ry = (int)r.Y;
                if (rx < 0 || ry < 0 || rx >= w || ry >= h || !refMask![ry * w + rx])
                    return null;
                at = new Vector2(r.X + 0.5f, r.Y + 0.5f);
            }
            int ax = Math.Clamp((int)(at.X * sx), 0, original.Width - 1), ay = Math.Clamp((int)(at.Y * sy), 0, original.Height - 1);
            if (original.Rgba[4 * (ay * original.Width + ax) + 3] < 128)
                return null;                                 // transparent: no figure there
            return Bilinear(original, at.X * sx, at.Y * sy);
        }

        Directory.CreateDirectory(outputDir);
        var results = new List<object>();
        var notSeen = new List<string>();
        for (int k = 0; k < probe.Pieces.Count; k++)
        {
            var entry = probe.Pieces[k];
            if (garmentIds != null && !garmentIds.Contains(entry.Garment.Id))
                continue;
            if (pieceIds != null && !pieceIds.Contains(entry.Piece.Id))
                continue;
            var baked = Bake(session.Doc, entry, k, probe, cam, pxPerCm, maxSize, tolerance, blend, unseen, Sample);
            if (baked == null)
            {
                notSeen.Add(entry.Piece.Name);
                continue;
            }
            string file = Path.Combine(outputDir, $"{Safe(entry.Garment.Name)}_{Safe(entry.Piece.Name)}_{entry.Piece.Id[..Math.Min(6, entry.Piece.Id.Length)]}.png");
            PngWriter.WriteRgba(file, baked.Width, baked.Height, baked.Rgba);

            var old = session.Doc.FindMaterial(entry.Piece.MaterialId);
            FabricMaterial mat;
            if (old != null && string.Equals(old.Texture, file, StringComparison.OrdinalIgnoreCase)
                && session.Doc.AllPieces().Count(p => p.MaterialId == old.Id) == 1)
                mat = old;                                   // projected before: update it in place
            else
            {
                mat = new FabricMaterial
                {
                    Name = $"{entry.Piece.Name} projected",
                    Roughness = old?.Roughness ?? 0.8f,
                    Metallic = old?.Metallic ?? 0f,
                    Opacity = old?.Opacity ?? 1f,
                };
                session.Doc.Materials.Add(mat);
            }
            mat.Color = "#FFFFFF";
            mat.Texture = file;
            mat.Repeat = 0;
            mat.TileSizeCm = 0;
            entry.Piece.MaterialId = mat.Id;
            results.Add(new
            {
                garmentId = entry.Garment.Id,
                garment = entry.Garment.Name,
                pieceId = entry.Piece.Id,
                piece = entry.Piece.Name,
                texturePath = file,
                size = new[] { baked.Width, baked.Height },
                seenShare = MathF.Round(baked.SeenShare, 3),
                materialId = mat.Id,
            });
        }
        return new
        {
            ok = results.Count > 0,
            outputDir,
            textured = results,
            notSeen,
            pixelCm = MathF.Round(cmPerPx, 2),
            note = results.Count == 0
                ? "No piece is in sight from this view (check view and the garment and piece filters)."
                : "Each piece now has a material of its own with the texture fitted to it. seenShare is the part of the piece the "
                  + "picture showed; the rest is filled (unseen). Render it (render_preview) from this view and from others to check; "
                  + "project a back view onto the same pieces with unseen: keep to fill in the back.",
        };
    }

    private sealed record Baked(int Width, int Height, byte[] Rgba, float SeenShare);

    private static Baked? Bake(Document doc, SceneProbe.ProbePiece entry, int index, SceneProbe probe, PreviewCamera cam, float pxPerCm,
        int maxSize, float tolerance, float blend, string unseen, Func<float, float, Vector3?> sample)
    {
        var pm = entry.Mesh;
        if (pm.Points.Length < 3 || pm.Triangles.Length < 3)
            return null;
        var lo = pm.Points.Aggregate(Vector2.Min);
        var hi = pm.Points.Aggregate(Vector2.Max);
        float fit = MathF.Min(1f, maxSize / (MathF.Max(hi.X - lo.X, hi.Y - lo.Y) * pxPerCm));
        int tw = Math.Max(4, (int)MathF.Ceiling((hi.X - lo.X) * pxPerCm * fit));
        int th = Math.Max(4, (int)MathF.Ceiling((hi.Y - lo.Y) * pxPerCm * fit));

        var layout = UvLayout.For(entry.Garment);
        var uvs = layout.MapMaterial(entry.Piece, pm, new FabricMaterial { Texture = "fit", Repeat = 0, TileSizeCm = 0 });
        // What the piece shows now: its colour, times its texture where it has one.
        var old = doc.FindMaterial(entry.Piece.MaterialId);
        var tint = Hex(old?.Color ?? "#4F8FD9");
        RgbaImage? oldTex = null;
        Vector2[]? oldUvs = null;
        if (old?.Texture is { Length: > 0 } oldPath && File.Exists(oldPath))
        {
            try
            {
                oldTex = RgbaImage.Load(oldPath);
                oldUvs = layout.MapMaterial(entry.Piece, pm, old);
            }
            catch (Exception e) when (e is InvalidDataException or IOException)
            {
                oldTex = null;
            }
        }
        float oldScale = old?.TextureScale ?? 1f;

        int n = tw * th;
        var colour = new Vector3[n];
        var inside = new bool[n];
        var seen = new bool[n];
        int seenCount = 0, insideCount = 0;
        var tris = pm.Triangles;
        for (int t = 0; t + 2 < tris.Length; t += 3)
        {
            int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
            Vector2 T(int i) => new(uvs[i].X * tw, (1f - uvs[i].Y) * th);
            var a = T(i0);
            var b = T(i1);
            var c = T(i2);
            float denom = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
            if (MathF.Abs(denom) < 1e-9f)
                continue;
            int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
            int maxX = Math.Min(tw - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
            int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
            int maxY = Math.Min(th - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    int ti = y * tw + x;
                    if (inside[ti])
                        continue;
                    float px = x + 0.5f, py = y + 0.5f;
                    float w0 = ((b.Y - c.Y) * (px - c.X) + (c.X - b.X) * (py - c.Y)) / denom;
                    float w1 = ((c.Y - a.Y) * (px - c.X) + (a.X - c.X) * (py - c.Y)) / denom;
                    float w2 = 1f - w0 - w1;
                    if (w0 < -1e-4f || w1 < -1e-4f || w2 < -1e-4f)
                        continue;
                    inside[ti] = true;
                    insideCount++;
                    var existing = tint;
                    if (oldTex != null && oldUvs != null)
                    {
                        var ouv = (oldUvs[i0] * w0 + oldUvs[i1] * w1 + oldUvs[i2] * w2) * oldScale;
                        int ox = (int)((ouv.X - MathF.Floor(ouv.X)) * oldTex.Width) % oldTex.Width;
                        int oy = (int)((1f - (ouv.Y - MathF.Floor(ouv.Y))) * oldTex.Height) % oldTex.Height;
                        int oi = 4 * (oy * oldTex.Width + ox);
                        existing = tint * new Vector3(oldTex.Rgba[oi], oldTex.Rgba[oi + 1], oldTex.Rgba[oi + 2]) / 255f;
                    }
                    colour[ti] = existing;
                    var pos = entry.Positions[i0] * w0 + entry.Positions[i1] * w1 + entry.Positions[i2] * w2;
                    var pat = pm.Points[i0] * w0 + pm.Points[i1] * w1 + pm.Points[i2] * w2;
                    var s = cam.ToImage(pos);
                    if (Visible(probe, index, (int)MathF.Floor(s.X), (int)MathF.Floor(s.Y), pat, tolerance)
                        && sample(s.X, s.Y) is { } picture)
                    {
                        colour[ti] = picture * blend + existing * (1 - blend);
                        seen[ti] = true;
                        seenCount++;
                    }
                }
            }
        }
        if (seenCount == 0)
            return null;

        // Out of sight: grow the seen colours a little past the visible edge, then the mean (or keep what was there).
        var mean = Vector3.Zero;
        for (int i = 0; i < n; i++)
            if (seen[i])
                mean += colour[i];
        mean /= seenCount;
        var known = (bool[])seen.Clone();
        if (unseen == "keep")
            for (int i = 0; i < n; i++)
                known[i] |= inside[i];
        for (int pass = 0; pass < 6; pass++)
            Grow(colour, known, tw, th);
        for (int i = 0; i < n; i++)
            if (!known[i])
                colour[i] = mean;

        var rgba = new byte[n * 4];
        for (int i = 0; i < n; i++)
        {
            rgba[4 * i] = (byte)Math.Clamp(colour[i].X * 255f + 0.5f, 0, 255);
            rgba[4 * i + 1] = (byte)Math.Clamp(colour[i].Y * 255f + 0.5f, 0, 255);
            rgba[4 * i + 2] = (byte)Math.Clamp(colour[i].Z * 255f + 0.5f, 0, 255);
            rgba[4 * i + 3] = 255;
        }
        return new Baked(tw, th, rgba, seenCount / (float)Math.Max(1, insideCount));
    }

    /// <summary>In sight: the piece itself is drawn at or right next to that pixel, at that place of its pattern.</summary>
    private static bool Visible(SceneProbe probe, int index, int x, int y, Vector2 pattern, float tolerance)
    {
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int px = x + dx, py = y + dy;
                if (px < 0 || py < 0 || px >= probe.Width || py >= probe.Height)
                    continue;
                int i = py * probe.Width + px;
                if (probe.Item[i] == index && Vector2.Distance(probe.PatternAt(i), pattern) <= tolerance)
                    return true;
            }
        return false;
    }

    private static void Grow(Vector3[] colour, bool[] known, int w, int h)
    {
        var add = new List<(int, Vector3)>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (known[i])
                    continue;
                var sum = Vector3.Zero;
                int count = 0;
                if (x > 0 && known[i - 1]) { sum += colour[i - 1]; count++; }
                if (x < w - 1 && known[i + 1]) { sum += colour[i + 1]; count++; }
                if (y > 0 && known[i - w]) { sum += colour[i - w]; count++; }
                if (y < h - 1 && known[i + w]) { sum += colour[i + w]; count++; }
                if (count > 0)
                    add.Add((i, sum / count));
            }
        foreach (var (i, c) in add)
        {
            colour[i] = c;
            known[i] = true;
        }
    }

    private static Vector3 Bilinear(RgbaImage img, float x, float y)
    {
        x -= 0.5f;
        y -= 0.5f;
        int x0 = Math.Clamp((int)MathF.Floor(x), 0, img.Width - 1), y0 = Math.Clamp((int)MathF.Floor(y), 0, img.Height - 1);
        int x1 = Math.Min(x0 + 1, img.Width - 1), y1 = Math.Min(y0 + 1, img.Height - 1);
        float fx = Math.Clamp(x - x0, 0, 1), fy = Math.Clamp(y - y0, 0, 1);
        Vector3 P(int px, int py)
        {
            int i = 4 * (py * img.Width + px);
            return new Vector3(img.Rgba[i], img.Rgba[i + 1], img.Rgba[i + 2]) / 255f;
        }
        return Vector3.Lerp(Vector3.Lerp(P(x0, y0), P(x1, y0), fx), Vector3.Lerp(P(x0, y1), P(x1, y1), fx), fy);
    }

    private static Vector3 Hex(string hex)
    {
        var (r, g, b) = ImageDraw.Hex(hex);
        return new Vector3(r, g, b) / 255f;
    }

    private static string Safe(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        string s = new string(chars).Trim('_');
        return s.Length == 0 ? "piece" : s.Length > 40 ? s[..40] : s;
    }
}
