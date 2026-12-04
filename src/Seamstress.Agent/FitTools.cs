using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.IO;

namespace Seamstress.Mcp;

/// <summary>
/// <c>compare_fit_by_region</c>: the outfit's silhouette against a reference picture's, band by band from the head to
/// the feet, in centimetres: where each side of the render reaches out further or less far than the reference, which
/// piece makes that edge, and where the hems sit against the edges across the reference's figure.
/// </summary>
public static class FitTools
{
    public static JsonObject Definition() => new()
    {
        ["name"] = "compare_fit_by_region",
        ["description"] = "Compare the outfit's silhouette with a reference picture's (concept art, a photo) height band by height band, "
            + "in centimetres: for each band from the top of the figure (0%) to the feet (100%) the left and right edges and the width "
            + "in the reference and in the render, how far apart they are, and which piece makes the render's edge there; short "
            + "hints for the bands that differ by more than toleranceCm (e.g. 'image left (avatar's right) at 35-45%: render 3.1 cm too "
            + "wide, piece Sleeve'); and each garment's hem against the nearest edge running across the reference's figure (a hem, "
            + "a belt, a cuff). Both figures are scaled to the same height (the render's, measured with its camera), so the "
            + "centimetres are the avatar's. The figure is cut out of the reference by its alpha when it has one, otherwise by growing "
            + "the background in from the border. Writes an overlay: the reference dimmed with its outline (red) and the render's "
            + "(cyan), the bands that differ marked (yellow), render hems (dashed cyan) and the reference's edges (orange ticks). "
            + "Changes nothing.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["referencePath"] = PreviewArgs.P("string", "The reference image."),
                ["view"] = PreviewArgs.P("string", "The view the reference shows: front, back, side, quarter, ... (default front)."),
                ["yaw"] = PreviewArgs.P("number", "Instead of view: degrees round the figure (0 = front, 90 = the avatar's left)."),
                ["pitch"] = PreviewArgs.P("number", "With yaw: degrees the camera is raised (default 4)."),
                ["showAvatar"] = PreviewArgs.P("boolean", "Count the body as part of the figure (default true: a reference shows the whole character)."),
                ["bands"] = PreviewArgs.P("integer", "Number of height bands from head to feet (default 20, i.e. every 5%)."),
                ["toleranceCm"] = PreviewArgs.P("number", "Differences smaller than this are not hinted at (default 2)."),
                ["height"] = PreviewArgs.P("integer", "Height in pixels the reference is read at (default 800)."),
                ["outputPath"] = PreviewArgs.P("string", "Overlay PNG to write (default: next to the reference, *_fit.png)."),
            },
            ["required"] = new JsonArray("referencePath"),
        },
    };

    public sealed record Edges(float Left, float Right);

    public static object Compare(GarmentSession session, JsonElement args)
    {
        string referencePath = PreviewArgs.Str(args, "referencePath") ?? throw new ArgumentException("Missing required string 'referencePath'.");
        var view = ReadView(args);
        bool showBody = !(args.ValueKind == JsonValueKind.Object && args.TryGetProperty("showAvatar", out var sa) && sa.ValueKind == JsonValueKind.False);
        int bandCount = Math.Clamp((int)(PreviewArgs.Num(args, "bands") ?? 20), 4, 100);
        float tolerance = MathF.Max(0.1f, PreviewArgs.Num(args, "toleranceCm") ?? 2f);
        int h = Math.Clamp((int)(PreviewArgs.Num(args, "height") ?? 800), 200, 3000);
        string outputPath = PreviewArgs.Str(args, "outputPath") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(referencePath))!,
            Path.GetFileNameWithoutExtension(referencePath) + "_fit.png");

        var original = RgbaImage.Load(referencePath);
        int w = Math.Clamp((int)MathF.Round(h * original.Width / (float)original.Height), 32, 4 * h);
        var reference = original.Resize(w, h);
        var refMask = ReferenceComparer.Segment(reference);
        string segmentation = ReferenceComparer.LastSegmentation;
        var probe = SceneProbe.Build(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar?.Mesh, w, h, new[] { view }, null, null, showBody);
        var renMask = probe.Mask;
        var rf = ReferenceComparer.Bounds(refMask, w, h);
        var nf = ReferenceComparer.Bounds(renMask, w, h);
        if (rf == null || nf == null)
            return new { ok = false, note = rf == null ? "No figure found in the reference." : "Nothing is rendered from this view.", segmentation };

        float renCmPerPx = 100f / probe.Cameras[0].PixelsPerMetre;
        float figureCm = nf.Height * renCmPerPx;
        float refCmPerPx = figureCm / rf.Height;
        float refCx = Centre(refMask, w, rf), renCx = Centre(renMask, w, nf);
        var (leftSide, rightSide) = Sides(view);

        var bands = new List<object>();
        var flags = new List<(int Band, string Side, float Delta, string? Piece)>();
        var bandRows = new List<(float T, Edges? Ref, Edges? Ren, int RefRow, int RenRow)>();
        for (int k = 0; k < bandCount; k++)
        {
            float t = (k + 0.5f) / bandCount;
            int refRow = rf.MinY + (int)(t * rf.Height), renRow = nf.MinY + (int)(t * nf.Height);
            var re = RowEdges(refMask, w, h, refRow, Math.Max(1, rf.Height / bandCount / 3));
            var ne = RowEdges(renMask, w, h, renRow, Math.Max(1, nf.Height / bandCount / 3));
            bandRows.Add((t, re, ne, refRow, renRow));
            string region = ReferenceComparer.Regions.FirstOrDefault(r => t >= r.Top && t < r.Bottom).Name ?? "feet";
            object? Side(Edges? e, float cx, float cmPerPx) => e == null ? null : new
            {
                leftCm = MathF.Round((cx - e.Left) * cmPerPx, 1),
                rightCm = MathF.Round((e.Right + 1 - cx) * cmPerPx, 1),
                widthCm = MathF.Round((e.Right + 1 - e.Left) * cmPerPx, 1),
            };
            string? PieceAt(float x)
            {
                int xi = Math.Clamp((int)x, 0, w - 1);
                int it = probe.Item[Math.Clamp(renRow, 0, h - 1) * w + xi];
                return it >= 0 ? probe.Pieces[it].Piece.Name : it == SceneProbe.Body ? "body" : null;
            }
            float? dl = null, dr = null, dw = null;
            if (re != null && ne != null)
            {
                dl = MathF.Round((renCx - ne.Left) * renCmPerPx - (refCx - re.Left) * refCmPerPx, 1);
                dr = MathF.Round((ne.Right + 1 - renCx) * renCmPerPx - (re.Right + 1 - refCx) * refCmPerPx, 1);
                dw = MathF.Round(dl.Value + dr.Value, 1);
                if (MathF.Abs(dl.Value) > tolerance)
                    flags.Add((k, "left", dl.Value, PieceAt(ne.Left)));
                if (MathF.Abs(dr.Value) > tolerance)
                    flags.Add((k, "right", dr.Value, PieceAt(ne.Right)));
            }
            else if (re != null || ne != null)
                flags.Add((k, re == null ? "missing_in_reference" : "missing_in_render", 0, null));
            bands.Add(new
            {
                atPercent = MathF.Round(t * 100, 1),
                region,
                reference = Side(re, refCx, refCmPerPx),
                render = Side(ne, renCx, renCmPerPx),
                renderMinusReferenceCm = dl == null ? null : new { left = dl, right = dr, width = dw },
                renderEdgePieces = ne == null ? null : new { left = PieceAt(ne.Left), right = PieceAt(ne.Right) },
            });
        }

        var hints = Hints(flags, bandCount, leftSide, rightSide);
        var refEdges = AcrossEdges(reference, refMask, w, h, rf);
        var hems = Hems(probe, nf, renCmPerPx, refEdges, figureCm);
        WriteOverlay(outputPath, reference, refMask, rf, refCx, renMask, nf, renCx, w, h, bandRows, flags, bandCount, hems.Rows, refEdges);

        return new
        {
            ok = true,
            overlayPath = Path.GetFullPath(outputPath),
            overlay = "reference dimmed; red: its outline; cyan: the render's outline scaled to the same height and centre; yellow: "
                + "bands that differ by more than the tolerance; dashed cyan: the render's hems; orange ticks: edges across the reference's figure",
            figureHeightCm = MathF.Round(figureCm, 1),
            avatarHeightCm = session.ActiveAvatar?.Mesh is { } body ? MathF.Round((body.Positions.Max(p => p.Y) - body.Positions.Min(p => p.Y)) * 100, 1) : (float?)null,
            sides = new { left = leftSide ?? "image left", right = rightSide ?? "image right" },
            hints = hints.Select(x => x.Text).ToList(),
            bands,
            hems = hems.Report,
            referenceEdgesAcrossPercent = refEdges.Select(e => MathF.Round(e.Percent, 1)).ToList(),
            segmentation,
            note = "leftCm and rightCm are how far the figure reaches from its centre line on each side of the image, widthCm the "
                + "whole row; renderMinusReferenceCm above 0 means the render reaches further out (too wide) there. Both figures are "
                + "scaled to the same height, so a reference with a different pose or a cropped figure throws the numbers off: check the "
                + "overlay. Hem matches pair each garment's lowest edge with the nearest strong edge across the reference's figure, "
                + "which may be a belt or a fold instead: check them on the overlay.",
        };
    }

    internal static PreviewView ReadView(JsonElement args)
        => PreviewArgs.Num(args, "yaw") is { } yaw
            ? new PreviewView("custom", yaw, PreviewArgs.Num(args, "pitch") ?? 4f)
            : PreviewRenderer.Named.TryGetValue(PreviewArgs.Str(args, "view") ?? "front", out var named) ? named
            : throw new ArgumentException($"Unknown view '{PreviewArgs.Str(args, "view")}'. Use: {string.Join(", ", PreviewRenderer.Named.Keys)}.");

    /// <summary>Which of the avatar's sides is on the image's left and right, when the view shows that plainly.</summary>
    private static (string? Left, string? Right) Sides(PreviewView view)
    {
        float yaw = ((view.YawDegrees % 360) + 540) % 360 - 180;
        if (MathF.Abs(yaw) <= 60)
            return ("image left (avatar's right)", "image right (avatar's left)");
        if (MathF.Abs(yaw) >= 120)
            return ("image left (avatar's left)", "image right (avatar's right)");
        return (null, null);
    }

    /// <summary>The figure's centre line: the median middle of its rows from the shoulders to the hips.</summary>
    private static float Centre(bool[] mask, int w, ReferenceComparer.Frame f)
    {
        var mids = new List<float>();
        for (int y = f.MinY + (int)(0.12f * f.Height); y <= f.MinY + (int)(0.5f * f.Height); y++)
            if (RowEdges(mask, w, int.MaxValue, y, 0) is { } e)
                mids.Add((e.Left + e.Right + 1) * 0.5f);
        if (mids.Count == 0)
            return f.CentreX;
        mids.Sort();
        return mids[mids.Count / 2];
    }

    /// <summary>The outermost figure pixels of a row (the median over rows <paramref name="spread"/> above and below), ignoring specks.</summary>
    public static Edges? RowEdges(bool[] mask, int w, int h, int row, int spread)
    {
        h = Math.Min(h, mask.Length / w);
        var lefts = new List<int>();
        var rights = new List<int>();
        for (int y = row - spread; y <= row + spread; y++)
        {
            if (y < 0 || y >= h)
                continue;
            int first = -1, last = -1, run = 0;
            for (int x = 0; x < w; x++)
            {
                run = mask[y * w + x] ? run + 1 : 0;
                if (run == 2)
                {
                    if (first < 0)
                        first = x - 1;
                }
                if (run >= 2)
                    last = x;
            }
            if (first >= 0)
            {
                lefts.Add(first);
                rights.Add(last);
            }
        }
        if (lefts.Count == 0 || lefts.Count * 2 < 2 * spread + 1)
            return null;
        lefts.Sort();
        rights.Sort();
        return new Edges(lefts[lefts.Count / 2], rights[rights.Count / 2]);
    }

    private sealed record Hint(float Size, string Text);

    private static List<Hint> Hints(List<(int Band, string Side, float Delta, string? Piece)> flags, int bandCount, string? leftSide, string? rightSide)
    {
        var hints = new List<Hint>();
        string Pct(int band, bool end) => $"{MathF.Round((end ? band + 1 : band) * 100f / bandCount):0}";
        foreach (var group in flags.GroupBy(f => f.Side))
        {
            var list = group.OrderBy(f => f.Band).ToList();
            int i = 0;
            while (i < list.Count)
            {
                int j = i;
                while (j + 1 < list.Count && list[j + 1].Band == list[j].Band + 1 && MathF.Sign(list[j + 1].Delta) == MathF.Sign(list[i].Delta)
                       && list[j + 1].Piece == list[i].Piece)
                    j++;
                var run = list.GetRange(i, j - i + 1);
                string range = $"{Pct(run[0].Band, false)}-{Pct(run[^1].Band, true)}% height";
                string Regions() => string.Join("/", run.Select(r => ReferenceComparer.Regions
                    .FirstOrDefault(g => (r.Band + 0.5f) / bandCount >= g.Top && (r.Band + 0.5f) / bandCount < g.Bottom).Name ?? "feet").Distinct());
                if (group.Key is "missing_in_reference" or "missing_in_render")
                {
                    hints.Add(new Hint(100, group.Key == "missing_in_render"
                        ? $"At {range} ({Regions()}) the reference has figure where the render has none."
                        : $"At {range} ({Regions()}) the render has figure where the reference has none."));
                }
                else
                {
                    var worst = run.MaxBy(r => MathF.Abs(r.Delta));
                    string side = group.Key == "left" ? leftSide ?? "image left" : rightSide ?? "image right";
                    string how = worst.Delta > 0 ? "too wide (reaches further out than the reference)" : "too narrow (stops short of the reference)";
                    string piece = worst.Piece is { } p ? $", piece {p}" : "";
                    hints.Add(new Hint(MathF.Abs(worst.Delta),
                        $"{char.ToUpperInvariant(side[0])}{side[1..]} at {range} ({Regions()}): render {MathF.Abs(worst.Delta):0.0} cm {how}{piece}."));
                }
                i = j + 1;
            }
        }
        return hints.OrderByDescending(x => x.Size).Take(16).ToList();
    }

    public sealed record AcrossEdge(int Row, float Percent, float Share);

    /// <summary>
    /// Rows where the reference's figure changes colour sharply across most of its width: hems, belts, cuffs, the edge of a
    /// boot. Found as peaks of the share of the row's figure pixels with a strong colour change from above to below.
    /// </summary>
    public static List<AcrossEdge> AcrossEdges(RgbaImage image, bool[] mask, int w, int h, ReferenceComparer.Frame f)
    {
        const int k = 2;
        var lab = new Vector3[w * h];
        for (int i = 0; i < lab.Length; i++)
            lab[i] = ReferenceComparer.Lab(image.Rgba[4 * i], image.Rgba[4 * i + 1], image.Rgba[4 * i + 2]);
        var share = new float[h];
        for (int y = Math.Max(k, f.MinY + k); y <= Math.Min(h - 1 - k, f.MaxY - k); y++)
        {
            int valid = 0, strong = 0;
            for (int x = f.MinX; x <= f.MaxX; x++)
            {
                if (!mask[(y - k) * w + x] || !mask[(y + k) * w + x] || !mask[y * w + x])
                    continue;
                valid++;
                if (Vector3.Distance(lab[(y - k) * w + x], lab[(y + k) * w + x]) > 14f)
                    strong++;
            }
            share[y] = valid >= Math.Max(6, f.Width / 12) ? strong / (float)valid : 0;
        }
        var smooth = new float[h];
        for (int y = 1; y < h - 1; y++)
            smooth[y] = (share[y - 1] + 2 * share[y] + share[y + 1]) / 4;
        var edges = new List<AcrossEdge>();
        int reach = Math.Max(3, f.Height / 100);
        for (int y = f.MinY + reach; y <= f.MaxY - reach; y++)
        {
            if (smooth[y] < 0.3f)
                continue;
            bool peak = true;
            for (int d = -reach; d <= reach && peak; d++)
                if (d != 0 && (smooth[y + d] > smooth[y] || (smooth[y + d] == smooth[y] && d < 0)))
                    peak = false;
            if (peak)
                edges.Add(new AcrossEdge(y, (y - f.MinY) * 100f / f.Height, MathF.Round(smooth[y], 2)));
        }
        return edges;
    }

    private static (List<object> Report, List<(int Row, int X0, int X1)> Rows) Hems(SceneProbe probe, ReferenceComparer.Frame nf, float cmPerPx,
        List<AcrossEdge> refEdges, float figureCm)
    {
        var report = new List<object>();
        var rows = new List<(int, int, int)>();
        int w = probe.Width, h = probe.Height;
        var garments = probe.Pieces.Select((p, i) => (p.Garment, i)).GroupBy(p => p.Garment.Id);
        foreach (var g in garments)
        {
            var pieces = g.Select(p => p.i).ToHashSet();
            var bottoms = new List<int>();
            int x0 = int.MaxValue, x1 = -1;
            for (int x = 0; x < w; x++)
            {
                for (int y = h - 1; y >= 0; y--)
                {
                    if (!pieces.Contains(probe.Item[y * w + x]))
                        continue;
                    bottoms.Add(y);
                    x0 = Math.Min(x0, x);
                    x1 = Math.Max(x1, x);
                    break;
                }
            }
            if (bottoms.Count < 3)
                continue;
            bottoms.Sort();
            int row = bottoms[bottoms.Count / 2];
            float pct = (row - nf.MinY) * 100f / nf.Height;
            rows.Add((row, x0, x1));
            var nearest = refEdges.Where(e => MathF.Abs(e.Percent - pct) <= 12f).MinBy(e => MathF.Abs(e.Percent - pct));
            float? move = nearest == null ? null : MathF.Round((nearest.Percent - pct) / 100f * figureCm, 1);
            report.Add(new
            {
                garmentId = g.Key,
                garment = g.First().Garment.Name,
                hemAtPercent = MathF.Round(pct, 1),
                hemAboveFeetCm = MathF.Round((nf.MaxY - row) * cmPerPx, 1),
                nearestReferenceEdgePercent = nearest == null ? (float?)null : MathF.Round(nearest.Percent, 1),
                lengthenCm = move,
                hint = move is not { } m ? "No edge across the reference's figure near this hem."
                    : MathF.Abs(m) < 1.5f ? "Matches an edge in the reference."
                    : m > 0 ? $"The nearest edge in the reference is {m:0.0} cm lower: lengthen the hem by about that if it is this garment's."
                    : $"The nearest edge in the reference is {-m:0.0} cm higher: shorten the hem by about that if it is this garment's.",
            });
        }
        return (report, rows);
    }

    private static void WriteOverlay(string path, RgbaImage reference, bool[] refMask, ReferenceComparer.Frame rf, float refCx,
        bool[] renMask, ReferenceComparer.Frame nf, float renCx, int w, int h,
        List<(float T, Edges? Ref, Edges? Ren, int RefRow, int RenRow)> bandRows,
        List<(int Band, string Side, float Delta, string? Piece)> flags, int bandCount, List<(int Row, int X0, int X1)> hems, List<AcrossEdge> refEdges)
    {
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            float a = reference.Rgba[4 * i + 3] / 255f;
            for (int c = 0; c < 3; c++)
                rgba[4 * i + c] = (byte)((reference.Rgba[4 * i + c] * a + 40 * (1 - a)) * 0.45f);
            rgba[4 * i + 3] = 255;
        }
        var draw = new ImageDraw(w, h, rgba);
        float s = nf.Height / (float)rf.Height;
        // Reference pixel -> render pixel, and back for single points.
        bool Mapped(int x, int y)
        {
            float t = (y - rf.MinY) / (float)rf.Height;
            int ry = (int)MathF.Round(nf.MinY + t * nf.Height), rx = (int)MathF.Round(renCx + (x + 0.5f - refCx) * s - 0.5f);
            return rx >= 0 && ry >= 0 && rx < w && ry < h && renMask[ry * w + rx];
        }
        float ToRefX(float renX) => refCx + (renX - renCx) / s;
        int ToRefRow(int renRow) => (int)MathF.Round(rf.MinY + (renRow - nf.MinY) / (float)nf.Height * rf.Height);
        var mapped = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                mapped[y * w + x] = Mapped(x, y);
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                if (refMask[i] && (!refMask[i - 1] || !refMask[i + 1] || !refMask[i - w] || !refMask[i + w]))
                    draw.Set(x, y, (235, 70, 70));
                if (mapped[i] && (!mapped[i - 1] || !mapped[i + 1] || !mapped[i - w] || !mapped[i + w]))
                    draw.Set(x, y, (70, 215, 235));
            }
        int scale = Math.Max(1, h / 450);
        foreach (var e in refEdges)
        {
            var re = RowEdges(refMask, w, h, e.Row, 0);
            if (re != null)
                draw.Line(re.Right + 3, e.Row, re.Right + 3 + 8 * scale, e.Row, (255, 150, 40), 2);
        }
        foreach (var (row, x0, x1) in hems)
            draw.Line(ToRefX(x0), ToRefRow(row), ToRefX(x1 + 1), ToRefRow(row), (70, 215, 235), Math.Max(1, scale), dash: 4 * scale);
        foreach (var f in flags.Where(f => f.Side is "left" or "right"))
        {
            var b = bandRows[f.Band];
            if (b.Ref == null || b.Ren == null)
                continue;
            int y = b.RefRow;
            float refX = f.Side == "left" ? b.Ref.Left : b.Ref.Right + 1;
            float renX = ToRefX(f.Side == "left" ? b.Ren.Left : b.Ren.Right + 1);
            draw.Line(MathF.Min(refX, renX), y, MathF.Max(refX, renX), y, (255, 225, 60), 2);
            draw.Line(refX, y - 3 * scale, refX, y + 3 * scale, (235, 70, 70), 2);
            draw.Line(renX, y - 3 * scale, renX, y + 3 * scale, (70, 215, 235), 2);
            string label = $"{(f.Delta > 0 ? "+" : "")}{f.Delta:0.0}";
            int tx = f.Side == "left" ? (int)MathF.Min(refX, renX) - ImageDraw.TextWidth(label, scale) - 4 : (int)MathF.Max(refX, renX) + 4;
            draw.Text(label, Math.Clamp(tx, 1, Math.Max(1, w - ImageDraw.TextWidth(label, scale) - 1)), y - ImageDraw.TextHeight(scale) / 2, scale, (255, 225, 60));
        }
        draw.Text("RED REFERENCE  CYAN RENDER  YELLOW CM OFF", 4, 4, scale, (235, 235, 235));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        PngWriter.WriteRgba(path, w, h, rgba);
    }
}
