using System.Numerics;
using Seamstress.Core.Geometry;
using Seamstress.Core.IO;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;

namespace Seamstress.Mcp;

/// <summary>
/// Reads the wrinkles in a reference picture (concept art, a photo) and finds where they fall on the garments, so they
/// can be laid into the pattern as fold lines that the cloth then buckles along.
/// <list type="number">
/// <item>Wrinkles: in the figure, the image's grey level is smoothed at the width of a fold and its Hessian taken. A
/// crease (the shadowed valley of a fold) is a dark line across which the brightness curves up: its larger eigenvalue
/// is large and positive and much larger than the other. A ridge (the lit top of a fold) is the opposite. The strongest
/// are thinned to their centre lines and traced into polylines.</item>
/// <item>The outfit is drawn from the reference's angle into a buffer that holds, for every pixel, which piece is
/// there and where on the piece's pattern.</item>
/// <item>The two figures are lined up row by row: each row's runs of figure (two legs, or arm, body, arm) are matched
/// to the same runs in the render, so a wider stance or differently hung arms still land on the right garment.</item>
/// <item>Each traced wrinkle is followed through that mapping onto the garments and cut where it leaves a piece; what
/// is left becomes a line in that piece's pattern centimetres.</item>
/// </list>
/// </summary>
public static class WrinkleMatcher
{
    public sealed record Options(
        float Sensitivity = 0.5f,          // 0..1: how many wrinkles are kept (0 = only the strongest)
        float FoldWidthShare = 0.0045f,    // width of a fold as a share of the figure's height (the smoothing scale)
        float MinLengthShare = 0.025f,     // shortest wrinkle kept, as a share of the figure's height
        bool Valleys = true,
        bool Ridges = false);

    /// <summary>A wrinkle in the picture: its centre line in pixels, how strong it is (1 = just kept) and which kind.</summary>
    public sealed record Wrinkle(List<Vector2> Pixels, float Strength, bool Valley);

    /// <summary>A wrinkle laid onto a piece: its line in the piece's pattern cm.</summary>
    public sealed record PlacedWrinkle(string GarmentId, string PieceId, string PieceName, List<Vector2> Pattern, float Strength, bool Valley,
        float LengthCm, List<Vector2> ReferencePixels, List<Vector2> RenderPixels);

    // ------------------------------------------------------------------------------------------------- wrinkles in the image

    public static List<Wrinkle> Detect(RgbaImage image, bool[] mask, Options options)
    {
        int w = image.Width, h = image.Height, n = w * h;
        var frame = ReferenceComparer.Bounds(mask, w, h);
        if (frame == null)
            return new();
        float baseSigma = MathF.Max(1.2f, options.FoldWidthShare * frame.Height);
        float sigma = baseSigma;
        var grey = new float[n];
        for (int i = 0; i < n; i++)
            grey[i] = (0.299f * image.Rgba[4 * i] + 0.587f * image.Rgba[4 * i + 1] + 0.114f * image.Rgba[4 * i + 2]) / 255f;
        // Inside the figure only, away from its outline (the outline itself is the strongest "line" of all).
        var inside = (bool[])mask.Clone();
        int erode = Math.Max(2, (int)MathF.Ceiling(2.5f * baseSigma));
        for (int k = 0; k < erode; k++)
            inside = Erode(inside, w, h);

        var score = new float[n];
        var across = new Vector2[n];
        var valley = new bool[n];
        // Folds come in different widths: the strongest scale-normalised response over three scales.
        foreach (float factor in new[] { 0.7f, 1.0f, 1.5f })
        {
            float sg = baseSigma * factor;
            var smooth = Blur(grey, w, h, sg);
            float s2 = sg * sg;
            for (int y = 1; y < h - 1; y++)
            {
                for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x;
                    if (!inside[i])
                        continue;
                    float c = smooth[i];
                    float dxx = (smooth[i + 1] - 2 * c + smooth[i - 1]) * s2;
                    float dyy = (smooth[i + w] - 2 * c + smooth[i - w]) * s2;
                    float dxy = (smooth[i + w + 1] - smooth[i + w - 1] - smooth[i - w + 1] + smooth[i - w - 1]) * 0.25f * s2;
                    float tr = dxx + dyy, det = dxx * dyy - dxy * dxy;
                    float disc = MathF.Sqrt(MathF.Max(0, tr * tr / 4 - det));
                    float l1 = tr / 2 + disc, l2 = tr / 2 - disc;       // l1 >= l2
                    // Eigenvector of an eigenvalue l: (dxy, l - dxx), or the axis when the Hessian is diagonal.
                    Vector2 Vec(float l)
                    {
                        var v = MathF.Abs(dxy) > 1e-9f ? new Vector2(dxy, l - dxx) : (MathF.Abs(dxx - l) < MathF.Abs(dyy - l) ? Vector2.UnitX : Vector2.UnitY);
                        return v.LengthSquared() > 1e-12f ? Vector2.Normalize(v) : Vector2.UnitX;
                    }
                    float v1 = options.Valleys ? MathF.Max(0, l1 - MathF.Abs(l2)) : 0;   // dark crease: curves up across it
                    float v2 = options.Ridges ? MathF.Max(0, -l2 - MathF.Abs(l1)) : 0;   // lit ridge: curves down across it
                    float best = MathF.Max(v1, v2);
                    if (best <= score[i])
                        continue;
                    score[i] = best;
                    valley[i] = v1 >= v2;
                    across[i] = Vec(valley[i] ? l1 : l2);
                }
            }
        }

        // Keep the strongest: a share of the figure's pixels set by the sensitivity.
        var values = new List<float>();
        for (int i = 0; i < n; i++)
            if (score[i] > 0)
                values.Add(score[i]);
        if (values.Count < 20)
            return new();
        values.Sort();
        float keep = 0.04f + 0.14f * Math.Clamp(options.Sensitivity, 0, 1);   // seeds: 4% .. 18% of the candidate pixels
        float threshold = values[Math.Clamp((int)(values.Count * (1 - keep)), 0, values.Count - 1)];
        float low = threshold * 0.45f;                                      // a line goes on through weaker pixels

        // Thin to centre lines: a pixel stays when it is at least as strong as its neighbours across the line.
        var centre = new bool[n];
        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                if (score[i] < low)
                    continue;
                var a = across[i];
                float ahead = Sample(score, w, h, x + a.X, y + a.Y), behind = Sample(score, w, h, x - a.X, y - a.Y);
                centre[i] = score[i] >= ahead && score[i] >= behind;
            }
        }

        // Trace: from the strongest unused centre pixel, walk along the line (square to "across") both ways.
        var used = new bool[n];
        var order = Enumerable.Range(0, n).Where(i => centre[i] && score[i] >= threshold).OrderByDescending(i => score[i]).ToList();
        float minLength = options.MinLengthShare * frame.Height;
        var result = new List<Wrinkle>();
        foreach (int seed in order)
        {
            if (used[seed])
                continue;
            var forward = Walk(seed, +1);
            var backward = Walk(seed, -1);
            backward.Reverse();
            var chain = backward.Concat(new[] { seed }).Concat(forward).ToList();
            foreach (int i in chain)
                used[i] = true;
            var pts = chain.Select(i => new Vector2(i % w, i / w)).ToList();
            float length = 0;
            for (int k = 1; k < pts.Count; k++)
                length += Vector2.Distance(pts[k - 1], pts[k]);
            if (length < minLength)
                continue;
            bool isValley = chain.Count(i => valley[i]) * 2 >= chain.Count;
            result.Add(new Wrinkle(Simplify(pts, MathF.Max(1f, sigma * 0.5f)), chain.Max(i => score[i]) / threshold, isValley));
        }
        return result;

        List<int> Walk(int start, int sign)
        {
            var path = new List<int>();
            int current = start;
            var a0 = across[start];
            var dir = new Vector2(-a0.Y, a0.X) * sign;
            for (int step = 0; step < 4 * (w + h); step++)
            {
                int cx = current % w, cy = current / w;
                int best = -1;
                float bestScore = 0;
                for (int dy = -2; dy <= 2; dy++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        if (dx == 0 && dy == 0)
                            continue;
                        int nx = cx + dx, ny = cy + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h)
                            continue;
                        int j = ny * w + nx;
                        if (!centre[j] || used[j] || path.Contains(j) || j == start)
                            continue;
                        var step2 = Vector2.Normalize(new Vector2(dx, dy));
                        float along = Vector2.Dot(step2, dir);
                        if (along < 0.35f)
                            continue;
                        // The line's own direction there must agree (it is the same fold, not one crossing it).
                        if (MathF.Abs(Vector2.Dot(across[j], across[current])) < 0.75f)
                            continue;
                        float s = along * score[j] / MathF.Sqrt(dx * dx + dy * dy);
                        if (s > bestScore)
                        {
                            bestScore = s;
                            best = j;
                        }
                    }
                }
                if (best < 0)
                    break;
                var moved = new Vector2(best % w - cx, best / w - cy);
                var aj = across[best];
                var along2 = new Vector2(-aj.Y, aj.X);
                dir = Vector2.Dot(along2, moved) >= 0 ? along2 : -along2;
                path.Add(best);
                current = best;
            }
            return path;
        }
    }

    // -------------------------------------------------------------------------------------- the outfit as seen from there

    /// <summary>For each pixel of a W x H view of the outfit: the piece there (index into <see cref="Pieces"/>, -1 the body,
    /// -2 nothing) and the point of its pattern.</summary>
    public sealed class SceneBuffer
    {
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int[] Piece { get; init; }
        public required Vector2[] Pattern { get; init; }
        public required List<(Garment Garment, PatternPiece Piece)> Pieces { get; init; }
        public bool[] Mask => Piece.Select(p => p != -2).ToArray();
    }

    public static SceneBuffer Rasterize(Document doc, Func<Garment, GarmentMesh> meshFor, TriMesh? body, int width, int height, PreviewView view)
    {
        var pieces = new List<(Garment, PatternPiece)>();
        var draws = new List<(Vector3[] Pos, int[] Tri, Vector2[]? Uv, int Index)>();
        if (body != null)
            draws.Add((body.Positions, body.Triangles, null, -1));
        foreach (var g in doc.Garments.Where(g => g.Visible))
        {
            var gm = meshFor(g);
            foreach (var pm in gm.Pieces)
            {
                var piece = g.FindPiece(pm.PieceId);
                if (piece == null || !piece.Visible)
                    continue;
                pieces.Add((g, piece));
                draws.Add((Mesher.CurrentPositions(piece, pm), pm.Triangles, pm.Points, pieces.Count - 1));
            }
        }
        float yaw = view.YawDegrees * MathF.PI / 180f, pitch = view.PitchDegrees * MathF.PI / 180f;
        float cy = MathF.Cos(yaw), sy = MathF.Sin(yaw), cp = MathF.Cos(pitch), sp = MathF.Sin(pitch);
        Vector3 Rotate(Vector3 q)
        {
            float x = q.X * cy - q.Z * sy, z = q.X * sy + q.Z * cy;
            return new Vector3(x, q.Y * cp - z * sp, q.Y * sp + z * cp);
        }
        var lo = new Vector3(float.MaxValue);
        var hi = new Vector3(float.MinValue);
        foreach (var d in draws)
            foreach (var p in d.Pos)
            {
                var r = Rotate(p);
                lo = Vector3.Min(lo, r);
                hi = Vector3.Max(hi, r);
            }
        float span = MathF.Max(hi.Y - lo.Y, (hi.X - lo.X) * height / (float)width) * 1.04f;
        float scale = height / MathF.Max(span, 1e-3f);
        var mid = (lo + hi) / 2;
        int n = width * height;
        var depth = new float[n];
        Array.Fill(depth, float.NegativeInfinity);
        var pieceAt = new int[n];
        Array.Fill(pieceAt, -2);
        var patternAt = new Vector2[n];
        foreach (var d in draws)
        {
            var screen = d.Pos.Select(p =>
            {
                var r = Rotate(p) - mid;
                return new Vector3(width / 2f + r.X * scale, height / 2f - r.Y * scale, r.Z);
            }).ToArray();
            for (int t = 0; t + 2 < d.Tri.Length; t += 3)
            {
                int i0 = d.Tri[t], i1 = d.Tri[t + 1], i2 = d.Tri[t + 2];
                var a = screen[i0]; var b = screen[i1]; var c = screen[i2];
                float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
                if (MathF.Abs(area) < 1e-9f)
                    continue;
                int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
                int maxX = Math.Min(width - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
                int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
                int maxY = Math.Min(height - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        float px = x + 0.5f, py = y + 0.5f;
                        float w0 = ((b.X - px) * (c.Y - py) - (c.X - px) * (b.Y - py)) / area;
                        float w1 = ((c.X - px) * (a.Y - py) - (a.X - px) * (c.Y - py)) / area;
                        float w2 = 1 - w0 - w1;
                        if (w0 < -1e-4f || w1 < -1e-4f || w2 < -1e-4f)
                            continue;
                        float z = w0 * a.Z + w1 * b.Z + w2 * c.Z;
                        int i = y * width + x;
                        if (z <= depth[i])
                            continue;
                        depth[i] = z;
                        pieceAt[i] = d.Index;
                        if (d.Uv != null)
                            patternAt[i] = w0 * d.Uv[i0] + w1 * d.Uv[i1] + w2 * d.Uv[i2];
                    }
                }
            }
        }
        return new SceneBuffer { Width = width, Height = height, Piece = pieceAt, Pattern = patternAt, Pieces = pieces };
    }

    // ------------------------------------------------------------------------------------------- from the picture onto cloth

    /// <summary>
    /// Follows each wrinkle from the reference onto the garments (only those in <paramref name="garmentIds"/>, when
    /// given). A wrinkle is cut where it leaves a piece or jumps on it (crossing onto a part of the pattern far away).
    /// </summary>
    public static List<PlacedWrinkle> Place(List<Wrinkle> wrinkles, bool[] refMask, int refW, int refH, SceneBuffer scene,
        IReadOnlySet<string>? garmentIds, float minLengthCm)
    {
        var refFrame = ReferenceComparer.Bounds(refMask, refW, refH);
        var renFrame = ReferenceComparer.Bounds(scene.Mask, scene.Width, scene.Height);
        var placed = new List<PlacedWrinkle>();
        if (refFrame == null || renFrame == null)
            return placed;
        var renMask = scene.Mask;
        foreach (var wr in wrinkles)
        {
            // Resample the wrinkle every 2 px so it can be cut where it changes piece.
            var dense = Densify(wr.Pixels, 2f);
            int current = -3;
            var pattern = new List<Vector2>();
            var refPx = new List<Vector2>();
            var renPx = new List<Vector2>();
            void Flush()
            {
                if (current >= 0 && pattern.Count >= 2)
                {
                    float length = 0;
                    for (int k = 1; k < pattern.Count; k++)
                        length += Vector2.Distance(pattern[k - 1], pattern[k]);
                    var (g, piece) = scene.Pieces[current];
                    if (length >= minLengthCm && (garmentIds == null || garmentIds.Contains(g.Id)))
                        placed.Add(new PlacedWrinkle(g.Id, piece.Id, piece.Name, Simplify(pattern, 0.6f), wr.Strength, wr.Valley, length,
                            refPx.ToList(), renPx.ToList()));
                }
                pattern.Clear();
                refPx.Clear();
                renPx.Clear();
            }
            foreach (var p in dense)
            {
                var r = MapToRender(p, refMask, refW, refFrame, renMask, scene.Width, scene.Height, renFrame);
                int pieceIndex = -2;
                Vector2 uv = default;
                if (r is { } q)
                {
                    int x = (int)q.X, y = (int)q.Y;
                    if (x >= 0 && y >= 0 && x < scene.Width && y < scene.Height)
                    {
                        pieceIndex = scene.Piece[y * scene.Width + x];
                        uv = scene.Pattern[y * scene.Width + x];
                    }
                }
                bool jump = pieceIndex == current && pattern.Count > 0 && Vector2.Distance(pattern[^1], uv) > 6f;
                if (pieceIndex != current || jump)
                {
                    Flush();
                    current = pieceIndex;
                }
                if (pieceIndex >= 0)
                {
                    pattern.Add(uv);
                    refPx.Add(p);
                    renPx.Add(r!.Value);
                }
            }
            Flush();
        }
        return placed;
    }

    /// <summary>
    /// Where a reference pixel lands in the render: the rows are matched by height in the figure, and within a row the
    /// figure's runs (legs, body, arms) are matched in order when both rows have the same number; otherwise the whole
    /// figure is scaled to the same height about its middle.
    /// </summary>
    public static Vector2? MapToRender(Vector2 p, bool[] refMask, int refW, ReferenceComparer.Frame refFrame, bool[] renMask, int renW, int renH,
        ReferenceComparer.Frame renFrame)
    {
        float v = (p.Y - refFrame.MinY) / MathF.Max(1, refFrame.Height);
        int ry = (int)MathF.Round(renFrame.MinY + v * renFrame.Height);
        if (ry < 0 || ry >= renH)
            return null;
        int y = (int)p.Y;
        var refRuns = Runs(refMask, refW, y, Math.Max(3, refFrame.Height / 120));
        var renRuns = Runs(renMask, renW, ry, Math.Max(3, renFrame.Height / 120));
        if (refRuns.Count > 0 && refRuns.Count == renRuns.Count)
        {
            int k = refRuns.FindIndex(r => p.X >= r.A && p.X <= r.B);
            if (k < 0)
                k = refRuns.Select((r, i) => (d: MathF.Min(MathF.Abs(p.X - r.A), MathF.Abs(p.X - r.B)), i)).MinBy(t => t.d).i;
            var (a, b) = refRuns[k];
            var (c, d) = renRuns[k];
            float t = b > a ? (p.X - a) / (b - a) : 0.5f;
            return new Vector2(c + t * (d - c), ry);
        }
        float s = renFrame.Height / (float)MathF.Max(1, refFrame.Height);
        return new Vector2(renFrame.CentreX + (p.X - refFrame.CentreX) * s, ry);
    }

    private static List<(int A, int B)> Runs(bool[] mask, int w, int y, int minRun)
    {
        var runs = new List<(int, int)>();
        int start = -1;
        for (int x = 0; x <= w; x++)
        {
            bool on = x < w && mask[y * w + x];
            if (on && start < 0)
                start = x;
            else if (!on && start >= 0)
            {
                if (x - start >= minRun)
                    runs.Add((start, x - 1));
                start = -1;
            }
        }
        return runs;
    }

    // ---------------------------------------------------------------------------------------------------------- the feel

    /// <summary>
    /// How wrinkled a band of the figure is: how much crease line there is for its size (crease length over the band's
    /// area, times the figure's height, so pictures of any size compare), how many, and which way they run.
    /// </summary>
    public sealed record Feel(string Region, int Count, float Density, float Across, float Diagonal, float Down);

    public static List<Feel> FeelByRegion(List<Wrinkle> wrinkles, bool[] mask, int w, int h)
    {
        var frame = ReferenceComparer.Bounds(mask, w, h);
        var result = new List<Feel>();
        if (frame == null)
            return result;
        foreach (var (name, top, bottom) in ReferenceComparer.Regions)
        {
            if (name is "head" or "feet")
                continue;
            int y0 = frame.MinY + (int)(top * frame.Height), y1 = frame.MinY + (int)(bottom * frame.Height);
            int area = 0;
            for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
                for (int x = 0; x < w; x++)
                    if (mask[y * w + x])
                        area++;
            float length = 0, across = 0, diagonal = 0, down = 0;
            int count = 0;
            foreach (var wr in wrinkles)
            {
                bool counted = false;
                for (int k = 1; k < wr.Pixels.Count; k++)
                {
                    var a = wr.Pixels[k - 1];
                    var b = wr.Pixels[k];
                    float my = (a.Y + b.Y) / 2;
                    if (my < y0 || my >= y1)
                        continue;
                    var d = b - a;
                    float len = d.Length();
                    if (len < 1e-3f)
                        continue;
                    float angle = MathF.Atan2(MathF.Abs(d.Y), MathF.Abs(d.X)) * 180 / MathF.PI;   // 0 across, 90 down
                    if (angle < 30) across += len;
                    else if (angle < 60) diagonal += len;
                    else down += len;
                    length += len;
                    counted = true;
                }
                if (counted)
                    count++;
            }
            float density = area > 0 ? length / area * frame.Height : 0;
            float Share(float v) => length > 0 ? MathF.Round(v / length, 2) : 0;
            result.Add(new Feel(name, count, MathF.Round(density, 2), Share(across), Share(diagonal), Share(down)));
        }
        return result;
    }

    // ---------------------------------------------------------------------------------------------------------- overlay

    /// <summary>The reference with the wrinkles found (red creases, cyan ridges, faded where they miss the garments asked
    /// for) beside the outfit's buffer with them laid on (one grey per piece).</summary>
    public static void WriteOverlay(string path, RgbaImage reference, List<Wrinkle> found, List<PlacedWrinkle> placed, SceneBuffer scene)
    {
        int w = reference.Width, h = reference.Height, W = w + scene.Width;
        int H = Math.Max(h, scene.Height);
        var rgba = new byte[W * H * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 4; c++)
                    rgba[(y * W + x) * 4 + c] = c == 3 ? (byte)255 : (byte)(reference.Rgba[(y * w + x) * 4 + c] * 0.7f);
        for (int y = 0; y < scene.Height; y++)
            for (int x = 0; x < scene.Width; x++)
            {
                int pi = scene.Piece[y * scene.Width + x];
                byte g = pi == -2 ? (byte)40 : pi == -1 ? (byte)150 : (byte)(70 + (pi * 37) % 90);
                int o = (y * W + w + x) * 4;
                rgba[o] = rgba[o + 1] = rgba[o + 2] = g;
                rgba[o + 3] = 255;
            }
        void Line(Vector2 a, Vector2 b, int dx, byte r, byte g, byte bl)
        {
            float len = MathF.Max(1, Vector2.Distance(a, b));
            for (float t = 0; t <= len; t += 0.5f)
            {
                var p = Vector2.Lerp(a, b, t / len);
                int x = (int)p.X + dx, y = (int)p.Y;
                for (int oy = 0; oy <= 1; oy++)
                    for (int ox = 0; ox <= 1; ox++)
                    {
                        int xx = x + ox, yy = y + oy;
                        if (xx < 0 || yy < 0 || xx >= W || yy >= H)
                            continue;
                        int o = (yy * W + xx) * 4;
                        rgba[o] = r; rgba[o + 1] = g; rgba[o + 2] = bl;
                    }
            }
        }
        foreach (var wr in found)
            for (int k = 1; k < wr.Pixels.Count; k++)
                Line(wr.Pixels[k - 1], wr.Pixels[k], 0, wr.Valley ? (byte)120 : (byte)60, wr.Valley ? (byte)60 : (byte)120, (byte)120);
        foreach (var pw in placed)
        {
            for (int k = 1; k < pw.ReferencePixels.Count; k++)
                Line(pw.ReferencePixels[k - 1], pw.ReferencePixels[k], 0, pw.Valley ? (byte)255 : (byte)40, pw.Valley ? (byte)50 : (byte)220, pw.Valley ? (byte)40 : (byte)255);
            for (int k = 1; k < pw.RenderPixels.Count; k++)
                Line(pw.RenderPixels[k - 1], pw.RenderPixels[k], w, pw.Valley ? (byte)255 : (byte)40, pw.Valley ? (byte)50 : (byte)220, pw.Valley ? (byte)40 : (byte)255);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        PngWriter.WriteRgba(path, W, H, rgba);
    }

    // --------------------------------------------------------------------------------------------------------- helpers

    private static float[] Blur(float[] src, int w, int h, float sigma)
    {
        int r = Math.Max(1, (int)MathF.Ceiling(3 * sigma));
        var kernel = new float[2 * r + 1];
        float sum = 0;
        for (int i = -r; i <= r; i++)
            sum += kernel[i + r] = MathF.Exp(-i * i / (2 * sigma * sigma));
        for (int i = 0; i < kernel.Length; i++)
            kernel[i] /= sum;
        var tmp = new float[src.Length];
        var dst = new float[src.Length];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float a = 0;
                for (int k = -r; k <= r; k++)
                    a += src[y * w + Math.Clamp(x + k, 0, w - 1)] * kernel[k + r];
                tmp[y * w + x] = a;
            }
        });
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float a = 0;
                for (int k = -r; k <= r; k++)
                    a += tmp[Math.Clamp(y + k, 0, h - 1) * w + x] * kernel[k + r];
                dst[y * w + x] = a;
            }
        });
        return dst;
    }

    private static bool[] Erode(bool[] src, int w, int h)
    {
        var dst = new bool[src.Length];
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                dst[i] = src[i] && src[i - 1] && src[i + 1] && src[i - w] && src[i + w];
            }
        return dst;
    }

    private static float Sample(float[] a, int w, int h, float x, float y)
    {
        int xi = Math.Clamp((int)MathF.Round(x), 0, w - 1), yi = Math.Clamp((int)MathF.Round(y), 0, h - 1);
        return a[yi * w + xi];
    }

    private static List<Vector2> Densify(List<Vector2> pts, float step)
    {
        var result = new List<Vector2>();
        for (int k = 0; k < pts.Count; k++)
        {
            if (k == 0)
            {
                result.Add(pts[0]);
                continue;
            }
            float len = Vector2.Distance(pts[k - 1], pts[k]);
            int n = Math.Max(1, (int)MathF.Ceiling(len / step));
            for (int i = 1; i <= n; i++)
                result.Add(Vector2.Lerp(pts[k - 1], pts[k], i / (float)n));
        }
        return result;
    }

    /// <summary>Douglas-Peucker: the fewest points that stay within <paramref name="tolerance"/> of the line.</summary>
    public static List<Vector2> Simplify(List<Vector2> pts, float tolerance)
    {
        if (pts.Count <= 2)
            return pts.ToList();
        var keep = new bool[pts.Count];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int, int)>();
        stack.Push((0, pts.Count - 1));
        while (stack.Count > 0)
        {
            var (a, b) = stack.Pop();
            float best = 0;
            int index = -1;
            var ab = pts[b] - pts[a];
            float len = ab.Length();
            for (int i = a + 1; i < b; i++)
            {
                var ap = pts[i] - pts[a];
                float d = len > 1e-6f ? MathF.Abs(ab.X * ap.Y - ab.Y * ap.X) / len : ap.Length();
                if (d > best)
                {
                    best = d;
                    index = i;
                }
            }
            if (index >= 0 && best > tolerance)
            {
                keep[index] = true;
                stack.Push((a, index));
                stack.Push((index, b));
            }
        }
        return pts.Where((_, i) => keep[i]).ToList();
    }
}
