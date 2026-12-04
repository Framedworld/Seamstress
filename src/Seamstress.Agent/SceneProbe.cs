using System.Numerics;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;

namespace Seamstress.Mcp;

/// <summary>
/// The camera of one panel of <see cref="PreviewRenderer"/>: the same framing, so a point projected here lands on the
/// pixel render_preview draws it on. Screen coordinates come in two sizes: the renderer's supersampled buffer
/// (<see cref="ToSuper"/>) and the PNG it writes (<see cref="ToImage"/>, half of that).
/// </summary>
public sealed class PreviewCamera
{
    /// <summary>The renderer draws at this many times the PNG's size in each direction and averages down.</summary>
    public const int Supersample = 2;

    private readonly float _cy, _sy, _cp, _sp;

    public PreviewView View { get; }
    public Vector3 Target { get; }

    /// <summary>Supersampled pixels per metre.</summary>
    public float Scale { get; }

    /// <summary>The panel's first column and width in supersampled pixels, and the buffer's height.</summary>
    public int PanelX0 { get; }
    public int PanelWidth { get; }
    public int SuperHeight { get; }

    /// <summary>PNG pixels per metre.</summary>
    public float PixelsPerMetre => Scale / Supersample;

    private PreviewCamera(PreviewView view, Vector3 target, float scale, int panelX0, int panelWidth, int superHeight)
    {
        View = view;
        Target = target;
        Scale = scale;
        PanelX0 = panelX0;
        PanelWidth = panelWidth;
        SuperHeight = superHeight;
        float yaw = view.YawDegrees * MathF.PI / 180f, pitch = view.PitchDegrees * MathF.PI / 180f;
        _cy = MathF.Cos(yaw); _sy = MathF.Sin(yaw); _cp = MathF.Cos(pitch); _sp = MathF.Sin(pitch);
    }

    /// <summary>World direction to camera space: x right, y up, z towards the camera.</summary>
    public Vector3 Rotate(Vector3 q)
    {
        float x = q.X * _cy - q.Z * _sy, z = q.X * _sy + q.Z * _cy;
        return new Vector3(x, q.Y * _cp - z * _sp, q.Y * _sp + z * _cp);
    }

    /// <summary>Where a world point lands in the supersampled buffer (z: nearer is larger).</summary>
    public Vector3 ToSuper(Vector3 world)
    {
        var r = Rotate(world - Target);
        return new Vector3(PanelX0 + PanelWidth * 0.5f + r.X * Scale, SuperHeight * 0.5f - r.Y * Scale, r.Z);
    }

    /// <summary>Where a world point lands in the PNG, in pixels (pixel x covers x..x+1).</summary>
    public Vector3 ToImage(Vector3 world)
    {
        var s = ToSuper(world);
        return new Vector3(s.X / Supersample, s.Y / Supersample, s.Z);
    }

    /// <summary>What the renderer frames: the clothes with the whole height of the figure, or the figure alone.</summary>
    public static (Vector3 Min, Vector3 Max) FrameBounds(Vector3 garmentMin, Vector3 garmentMax, Vector3 bodyMin, Vector3 bodyMax)
    {
        if (garmentMin.X > garmentMax.X)
            return (bodyMin, bodyMax);                      // no garments yet: frame the body
        if (bodyMin.X <= bodyMax.X)
        {
            // Frame the clothes with the whole height of the figure, not the outstretched hands.
            return (new Vector3(garmentMin.X, MathF.Min(garmentMin.Y, bodyMin.Y), garmentMin.Z),
                    new Vector3(garmentMax.X, MathF.Max(garmentMax.Y, bodyMax.Y), garmentMax.Z));
        }
        return (garmentMin, garmentMax);
    }

    /// <summary>
    /// The camera of panel <paramref name="panel"/> of a <paramref name="superWidth"/> x <paramref name="superHeight"/>
    /// supersampled buffer split into <paramref name="panels"/> side by side.
    /// </summary>
    public static PreviewCamera Fit(Vector3 min, Vector3 max, Vector3? focus, float? spanMetres, PreviewView view,
        int superWidth, int superHeight, int panel, int panels)
    {
        var target = focus ?? (min + max) / 2;
        int panelW = superWidth / panels;
        var probe = new PreviewCamera(view, target, 1, 0, panelW, superHeight);
        // Fit what is framed into the panel: the given span, or the extent of everything as seen from here.
        float span = spanMetres ?? 0;
        if (span <= 0)
        {
            float halfW = 0, halfH = 0;
            foreach (var corner in new[] { min, max, new(min.X, min.Y, max.Z), new(min.X, max.Y, min.Z), new(max.X, min.Y, min.Z),
                         new(min.X, max.Y, max.Z), new(max.X, min.Y, max.Z), new Vector3(max.X, max.Y, min.Z) })
            {
                var r = probe.Rotate(corner - target);
                halfW = MathF.Max(halfW, MathF.Abs(r.X));
                halfH = MathF.Max(halfH, MathF.Abs(r.Y));
            }
            span = MathF.Max(2 * halfH, 2 * halfW * superHeight / panelW) * 1.06f;
        }
        return new PreviewCamera(view, target, superHeight / span, panel * panelW, panelW, superHeight);
    }

    /// <summary>The cameras render_preview uses for these arguments, one per view.</summary>
    public static PreviewCamera[] ForScene(Document doc, Func<Garment, GarmentMesh> meshFor, TriMesh? body, int width, int height,
        IReadOnlyList<PreviewView> views, Vector3? focus, float? spanMetres, bool showBody)
    {
        var (min, max) = SceneBounds(doc, meshFor, body, showBody);
        return views.Select((v, i) => Fit(min, max, focus, spanMetres, v, width * Supersample, height * Supersample, i, views.Count)).ToArray();
    }

    public static (Vector3 Min, Vector3 Max) SceneBounds(Document doc, Func<Garment, GarmentMesh> meshFor, TriMesh? body, bool showBody)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var bodyMin = min;
        var bodyMax = max;
        if (body != null && showBody)
            foreach (var p in body.Positions)
            {
                bodyMin = Vector3.Min(bodyMin, p);
                bodyMax = Vector3.Max(bodyMax, p);
            }
        foreach (var (_, _, _, pos) in VisiblePieces(doc, meshFor))
            foreach (var p in pos)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        return FrameBounds(min, max, bodyMin, bodyMax);
    }

    /// <summary>The pieces the renderer draws, in its order, with where their vertices are now.</summary>
    public static IEnumerable<(Garment Garment, PatternPiece Piece, PieceMesh Mesh, Vector3[] Positions)> VisiblePieces(
        Document doc, Func<Garment, GarmentMesh> meshFor)
    {
        foreach (var g in doc.Garments.Where(g => g.Visible))
        {
            var gm = meshFor(g);
            foreach (var pm in gm.Pieces)
            {
                var piece = g.FindPiece(pm.PieceId);
                if (piece == null || !piece.Visible)
                    continue;
                yield return (g, piece, pm, Mesher.CurrentPositions(piece, pm));
            }
        }
    }
}

/// <summary>
/// What is on each pixel of a render_preview image: which piece (or the body), which of its triangles and where on it,
/// and how near. Built with the renderer's own cameras, so pixel (x, y) here is pixel (x, y) of the PNG for the same
/// arguments (sampled at the pixel's centre).
/// </summary>
public sealed class SceneProbe
{
    public const int Nothing = -2;
    public const int Body = -1;

    public sealed record ProbePiece(Garment Garment, PatternPiece Piece, PieceMesh Mesh, Vector3[] Positions);

    public required int Width { get; init; }
    public required int Height { get; init; }
    public required PreviewCamera[] Cameras { get; init; }
    public required List<ProbePiece> Pieces { get; init; }

    /// <summary>Per pixel: index into <see cref="Pieces"/>, <see cref="Body"/> or <see cref="Nothing"/>.</summary>
    public required int[] Item { get; init; }

    /// <summary>Per pixel: the first index into the triangle list of what is there.</summary>
    public required int[] Triangle { get; init; }

    /// <summary>Per pixel: barycentric weights of the triangle's first two corners.</summary>
    public required Vector2[] Weights { get; init; }

    /// <summary>Per pixel: camera-space depth (larger is nearer; cloth carries the renderer's small lift over the body).</summary>
    public required float[] Depth { get; init; }

    public required TriMesh? BodyMesh { get; init; }

    public static SceneProbe Build(Document doc, Func<Garment, GarmentMesh> meshFor, TriMesh? body, int width, int height,
        IReadOnlyList<PreviewView> views, Vector3? focus, float? spanMetres, bool showBody = true)
    {
        var pieces = PreviewCamera.VisiblePieces(doc, meshFor).Select(p => new ProbePiece(p.Garment, p.Piece, p.Mesh, p.Positions)).ToList();
        if (pieces.Count == 0 && (body == null || !showBody))
            throw new InvalidOperationException("There is nothing to render.");
        var cameras = PreviewCamera.ForScene(doc, meshFor, body, width, height, views, focus, spanMetres, showBody);
        int n = width * height;
        var item = new int[n];
        Array.Fill(item, Nothing);
        var triangle = new int[n];
        var weights = new Vector2[n];
        var depth = new float[n];
        Array.Fill(depth, float.NegativeInfinity);

        foreach (var cam in cameras)
        {
            // The PNG pixels whose centres fall in this panel of the supersampled buffer (centre x + 0.5 is 2x + 1 there).
            int xFrom = (int)MathF.Ceiling((cam.PanelX0 - 1) / 2f);
            int xTo = Math.Min(width - 1, (int)MathF.Floor((cam.PanelX0 + cam.PanelWidth - 2) / 2f));
            void Draw(Vector3[] positions, int[] tris, int index, float lift)
            {
                var screen = new Vector3[positions.Length];
                for (int i = 0; i < screen.Length; i++)
                {
                    var s = cam.ToImage(positions[i]);
                    screen[i] = new Vector3(s.X, s.Y, s.Z + lift);
                }
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    var a = screen[tris[t]];
                    var b = screen[tris[t + 1]];
                    var c = screen[tris[t + 2]];
                    int minX = Math.Max(xFrom, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X)) - 0.5f));
                    int maxX = Math.Min(xTo, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
                    int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) - 0.5f));
                    int maxY = Math.Min(height - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
                    if (minX > maxX || minY > maxY)
                        continue;
                    // The renderer's own edge test, at the PNG pixel's centre.
                    float denom = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
                    if (MathF.Abs(denom) < 1e-7f / 4)
                        continue;
                    float inv = 1f / denom;
                    for (int py = minY; py <= maxY; py++)
                    {
                        for (int px = minX; px <= maxX; px++)
                        {
                            float cx = px + 0.5f, cy = py + 0.5f;
                            float w0 = ((b.Y - c.Y) * (cx - c.X) + (c.X - b.X) * (cy - c.Y)) * inv;
                            float w1 = ((c.Y - a.Y) * (cx - c.X) + (a.X - c.X) * (cy - c.Y)) * inv;
                            float w2 = 1f - w0 - w1;
                            if (w0 < -1e-4f || w1 < -1e-4f || w2 < -1e-4f)
                                continue;
                            float z = w0 * a.Z + w1 * b.Z + w2 * c.Z;
                            int idx = py * width + px;
                            if (z <= depth[idx])
                                continue;
                            depth[idx] = z;
                            item[idx] = index;
                            triangle[idx] = t;
                            weights[idx] = new Vector2(w0, w1);
                        }
                    }
                }
            }
            if (body != null && showBody)
                Draw(body.Positions, body.Triangles, Body, 0);
            for (int k = 0; k < pieces.Count; k++)
                Draw(pieces[k].Positions, pieces[k].Mesh.Triangles, k, 0.0015f);
        }
        return new SceneProbe
        {
            Width = width, Height = height, Cameras = cameras, Pieces = pieces, Item = item, Triangle = triangle,
            Weights = weights, Depth = depth, BodyMesh = showBody ? body : null,
        };
    }

    /// <summary>The camera of the panel pixel column <paramref name="x"/> is in.</summary>
    public PreviewCamera CameraAt(int x)
    {
        int super = 2 * x + 1;
        foreach (var cam in Cameras)
            if (super >= cam.PanelX0 && super < cam.PanelX0 + cam.PanelWidth)
                return cam;
        return Cameras[^1];
    }

    public bool[] Mask => Item.Select(i => i != Nothing).ToArray();

    /// <summary>The point of the piece's pattern (its own cm) at pixel <paramref name="index"/>, when a piece is there.</summary>
    public Vector2 PatternAt(int index)
    {
        var p = Pieces[Item[index]];
        var (i0, i1, i2) = Corners(p.Mesh.Triangles, Triangle[index]);
        var w = Weights[index];
        return p.Mesh.Points[i0] * w.X + p.Mesh.Points[i1] * w.Y + p.Mesh.Points[i2] * (1 - w.X - w.Y);
    }

    /// <summary>The 3D point (metres) at pixel <paramref name="index"/>, on a piece or the body.</summary>
    public Vector3? PositionAt(int index)
    {
        int it = Item[index];
        if (it == Nothing)
            return null;
        var (positions, tris) = it == Body ? (BodyMesh!.Positions, BodyMesh.Triangles) : (Pieces[it].Positions, Pieces[it].Mesh.Triangles);
        var (i0, i1, i2) = Corners(tris, Triangle[index]);
        var w = Weights[index];
        return positions[i0] * w.X + positions[i1] * w.Y + positions[i2] * (1 - w.X - w.Y);
    }

    private static (int, int, int) Corners(int[] tris, int t) => (tris[t], tris[t + 1], tris[t + 2]);

    /// <summary>The outline edge of a piece nearest a point of its pattern: its index, name and distance in cm.</summary>
    public static (int Edge, string? Name, float DistanceCm) NearestEdge(PatternPiece piece, PieceMesh mesh, Vector2 at)
    {
        int best = -1;
        float bestD = float.MaxValue;
        for (int e = 0; e < mesh.EdgeChains.Length; e++)
        {
            var chain = mesh.EdgeChains[e];
            for (int k = 0; k + 1 < chain.Length; k++)
            {
                float d = DistanceToSegment(at, mesh.Points[chain[k]], mesh.Points[chain[k + 1]]);
                if (d < bestD)
                {
                    bestD = d;
                    best = e;
                }
            }
            if (chain.Length == 1 && Vector2.Distance(at, mesh.Points[chain[0]]) < bestD)
            {
                bestD = Vector2.Distance(at, mesh.Points[chain[0]]);
                best = e;
            }
        }
        string? name = null;
        if (best >= 0)
        {
            try { name = piece.PointAt(best).EdgeName; }
            catch (ArgumentOutOfRangeException) { }
        }
        return (best, name, best < 0 ? float.NaN : bestD);
    }

    public static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        float len = ab.LengthSquared();
        float t = len > 1e-12f ? Math.Clamp(Vector2.Dot(p - a, ab) / len, 0, 1) : 0;
        return Vector2.Distance(p, a + ab * t);
    }
}
