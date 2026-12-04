using System.Numerics;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.IO;

namespace Seamstress.Mcp;

/// <summary>
/// render_preview's <c>labels</c>: each visible piece's name written on it, and the seams drawn along their edges in the
/// colours the 2D view gives them (<see cref="PatternEditor.SeamColor"/>), with open seams' threads across the gap.
/// </summary>
public static class RenderLabels
{
    public static object Annotate(GarmentSession session, string pngPath, PreviewArgs camera)
    {
        var probe = camera.Probe(session);
        var draw = new ImageDraw(RgbaImage.Load(pngPath));
        if (draw.Width != probe.Width || draw.Height != probe.Height)
            throw new InvalidOperationException("The render and its labels disagree on the image size.");
        int scale = Math.Max(1, probe.Height / 360);
        var seams = DrawSeams(session, probe, draw, scale);
        var labels = DrawNames(probe, draw, scale);
        PngWriter.WriteRgba(pngPath, draw.Width, draw.Height, draw.Rgba);
        return new
        {
            pieces = labels,
            seams,
            legend = "Piece names are written on each piece where most of it shows. Seams are drawn along their edges in the 2D "
                + "view's seam colours: solid for closed seams; an open seam also has dashed threads across the gap.",
        };
    }

    private static List<object> DrawSeams(GarmentSession session, SceneProbe probe, ImageDraw draw, int scale)
    {
        var index = new Dictionary<string, int>();
        for (int k = 0; k < probe.Pieces.Count; k++)
            index[probe.Pieces[k].Piece.Id] = k;
        var result = new List<object>();
        int ordinal = 0;
        foreach (var garment in session.Doc.Garments)
        {
            foreach (var seam in garment.Seams)
            {
                string colourHex = PatternEditor.SeamColor(ordinal++);
                if (!index.TryGetValue(seam.A.PieceId, out int ia) || !index.TryGetValue(seam.B.PieceId, out int ib))
                    continue;
                var a = probe.Pieces[ia];
                var b = probe.Pieces[ib];
                if (seam.A.Edge < 0 || seam.A.Edge >= a.Mesh.EdgeChains.Length || seam.B.Edge < 0 || seam.B.Edge >= b.Mesh.EdgeChains.Length)
                    continue;
                var chainA = a.Mesh.EdgeChains[seam.A.Edge];
                var chainB = b.Mesh.EdgeChains[seam.B.Edge];
                int n = Math.Min(chainA.Length, chainB.Length);
                if (n == 0)
                    continue;
                // The pairing the mesher sews with, as SewingThreads draws it in the 3D view.
                int Partner(int k) => seam.Reversed ? chainB[k] : chainB[chainB.Length - 1 - k];
                float gap = 0;
                for (int k = 0; k < n; k++)
                    gap = MathF.Max(gap, Vector3.Distance(a.Positions[chainA[k]], b.Positions[Partner(k)]));
                bool open = gap > SewingThreads.ClosedDistance;
                var colour = ImageDraw.Hex(colourHex);
                int shown = 0;
                foreach (var cam in probe.Cameras)
                {
                    shown += Polyline(probe, cam, draw, a.Positions, chainA, colour, Math.Max(2, scale));
                    shown += Polyline(probe, cam, draw, b.Positions, chainB, colour, Math.Max(2, scale));
                    if (!open)
                        continue;
                    foreach (int k in SewingThreads.Spaced(a.Mesh.Points, n == chainA.Length ? chainA : chainA[..n]))
                    {
                        var p = a.Positions[chainA[k]];
                        var q = b.Positions[Partner(k)];
                        if (Vector3.Distance(p, q) > SewingThreads.ClosedDistance)
                            shown += Segment(probe, cam, draw, p, q, colour, Math.Max(1, scale), dash: 3 * scale);
                    }
                }
                if (shown > 0)
                {
                    result.Add(new
                    {
                        seamId = seam.Id,
                        colour = colourHex,
                        garment = garment.Name,
                        a = new { piece = a.Piece.Name, edge = seam.A.Edge, name = Edge(a, seam.A.Edge) },
                        b = new { piece = b.Piece.Name, edge = seam.B.Edge, name = Edge(b, seam.B.Edge) },
                        open,
                        gapCm = MathF.Round(gap * 100, 1),
                    });
                }
            }
        }
        return result;
    }

    private static string? Edge(SceneProbe.ProbePiece p, int edge)
    {
        try { return p.Piece.PointAt(edge).EdgeName; }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static int Polyline(SceneProbe probe, PreviewCamera cam, ImageDraw draw, Vector3[] positions, int[] chain,
        (byte, byte, byte) colour, int thickness)
    {
        int shown = 0;
        for (int k = 0; k + 1 < chain.Length; k++)
            shown += Segment(probe, cam, draw, positions[chain[k]], positions[chain[k + 1]], colour, thickness, 0);
        return shown;
    }

    /// <summary>A 3D segment drawn where it is not hidden by what is in front of it, inside its panel only.</summary>
    private static int Segment(SceneProbe probe, PreviewCamera cam, ImageDraw draw, Vector3 from, Vector3 to,
        (byte, byte, byte) colour, int thickness, int dash)
    {
        var p = cam.ToImage(from);
        var q = cam.ToImage(to);
        int xMin = (cam.PanelX0 + 1) / 2, xMax = (cam.PanelX0 + cam.PanelWidth - 1) / 2;
        int shown = 0;
        bool Visible(float t, int x, int y)
        {
            if (x < xMin || x > xMax || y < 0 || y >= probe.Height)
                return false;
            int i = y * probe.Width + x;
            float z = p.Z + (q.Z - p.Z) * t + 0.0015f;
            bool ok = probe.Item[i] == SceneProbe.Nothing || z >= probe.Depth[i] - 0.012f;
            if (ok)
                shown++;
            return ok;
        }
        draw.Line(p.X, p.Y, q.X, q.Y, colour, thickness, Visible, dash);
        return shown;
    }

    private static List<object> DrawNames(SceneProbe probe, ImageDraw draw, int scale)
    {
        var result = new List<object>();
        var placed = new List<(int X0, int Y0, int X1, int Y1)>();
        int minPixels = Math.Max(30, probe.Width * probe.Height / 4000);
        foreach (var cam in probe.Cameras)
        {
            int xMin = (cam.PanelX0 + 1) / 2, xMax = Math.Min(probe.Width - 1, (cam.PanelX0 + cam.PanelWidth - 1) / 2);
            var sums = new Dictionary<int, (double X, double Y, int N)>();
            for (int y = 0; y < probe.Height; y++)
                for (int x = xMin; x <= xMax; x++)
                {
                    int it = probe.Item[y * probe.Width + x];
                    if (it < 0)
                        continue;
                    sums.TryGetValue(it, out var s);
                    sums[it] = (s.X + x, s.Y + y, s.N + 1);
                }
            foreach (var (k, s) in sums.OrderByDescending(e => e.Value.N))
            {
                if (s.N < minPixels)
                    continue;
                // The piece's own pixel nearest the middle of what shows of it (the middle of a C shape is off it).
                float mx = (float)(s.X / s.N), my = (float)(s.Y / s.N);
                int bx = -1, by = -1;
                float best = float.MaxValue;
                for (int y = 0; y < probe.Height; y++)
                    for (int x = xMin; x <= xMax; x++)
                    {
                        if (probe.Item[y * probe.Width + x] != k)
                            continue;
                        float d = (x - mx) * (x - mx) + (y - my) * (y - my);
                        if (d < best)
                        {
                            best = d;
                            bx = x;
                            by = y;
                        }
                    }
                var entry = probe.Pieces[k];
                string text = entry.Piece.Name;
                int tw = ImageDraw.TextWidth(text, scale), th = ImageDraw.TextHeight(scale);
                int tx = Math.Clamp(bx - tw / 2, xMin + 1, Math.Max(xMin + 1, xMax - tw - 1));
                int ty = Math.Clamp(by - th / 2, 1, Math.Max(1, probe.Height - th - 1));
                foreach (int shift in new[] { 0, th + 3, -(th + 3), 2 * (th + 3), -2 * (th + 3) })
                {
                    int y0 = Math.Clamp(ty + shift, 1, Math.Max(1, probe.Height - th - 1));
                    if (!placed.Any(r => tx < r.X1 && tx + tw > r.X0 && y0 < r.Y1 && y0 + th > r.Y0))
                    {
                        ty = y0;
                        break;
                    }
                }
                placed.Add((tx - 2, ty - 2, tx + tw + 2, ty + th + 2));
                draw.Text(text, tx, ty, scale, (255, 255, 255));
                result.Add(new
                {
                    view = cam.View.Name,
                    garmentId = entry.Garment.Id,
                    garment = entry.Garment.Name,
                    pieceId = entry.Piece.Id,
                    piece = text,
                    at = new[] { bx, by },
                    shownPixels = s.N,
                });
            }
        }
        return result;
    }
}
