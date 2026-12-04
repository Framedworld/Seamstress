using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Seamstress.Core.Model;

namespace Seamstress.Core.Geometry;

/// <summary>One piece of a sewing thread drawn in the 3D view: a thin coloured tube from A to B.</summary>
public readonly record struct ThreadSegment(Vector3 A, Vector3 B, Vector4 Colour, float Radius);

/// <summary>
/// The sewing threads the 3D view draws for seams that are not closed yet, the way the 2D pattern draws them: each
/// sewn edge outlined in its seam's colour, and threads across the gap between the two edges every few centimetres,
/// from each point to the point it is sewn to. A seam whose edges lie together draws nothing.
/// </summary>
public static class SewingThreads
{
    /// <summary>Two sewn points closer than this (metres) count as closed.</summary>
    public const float ClosedDistance = 0.004f;

    /// <summary>Roughly how far apart along an edge the threads across a gap are drawn (pattern cm).</summary>
    public const float SpacingCm = 4f;

    public const float ThreadRadius = 0.0025f;
    public const float EdgeRadius = 0.0035f;

    /// <summary>The colour of threads that tack lines together inside a piece (a stitched-down pleat).</summary>
    public static readonly Vector4 TackColour = ParseColour("#FF5A5F");

    private static readonly ConditionalWeakTable<PieceMesh, List<(int A, int B)>> Tacks = new();

    /// <summary>
    /// Adds the threads of a garment's open seams. <paramref name="positions"/> are where the vertices of each piece of
    /// <paramref name="mesh"/> are now; <paramref name="firstSeam"/> is the place of the garment's first seam among all
    /// the document's seams, which picks the colours (<see cref="Editing.PatternEditor.SeamColor"/>).
    /// </summary>
    public static void AddGarment(Garment garment, GarmentMesh mesh, Vector3[][] positions, int firstSeam,
        Func<PatternPiece, bool> shown, float shownThicknessMm, List<ThreadSegment> into)
    {
        var index = new Dictionary<string, int>(mesh.Pieces.Count);
        for (int i = 0; i < mesh.Pieces.Count; i++)
            index[mesh.Pieces[i].PieceId] = i;
        // Outlines go round the cloth's shown thickness so they are not buried in it.
        float edgeRadius = MathF.Max(EdgeRadius, shownThicknessMm * 0.0005f + 0.0008f);

        for (int s = 0; s < garment.Seams.Count; s++)
        {
            var seam = garment.Seams[s];
            // The pairing the mesher sews with (GarmentMesh.Build): edge A's vertices in order, edge B's from its end
            // unless the seam is reversed.
            if (!index.TryGetValue(seam.A.PieceId, out int pa) || !index.TryGetValue(seam.B.PieceId, out int pb))
                continue;
            var meshA = mesh.Pieces[pa];
            var meshB = mesh.Pieces[pb];
            if (seam.A.Edge < 0 || seam.A.Edge >= meshA.EdgeChains.Length || seam.B.Edge < 0 || seam.B.Edge >= meshB.EdgeChains.Length
                || (pa == pb && seam.A.Edge == seam.B.Edge))
                continue;
            var pieceA = garment.FindPiece(seam.A.PieceId);
            var pieceB = garment.FindPiece(seam.B.PieceId);
            if (pieceA == null || pieceB == null || !shown(pieceA) || !shown(pieceB))
                continue;
            var chainA = meshA.EdgeChains[seam.A.Edge];
            var chainB = meshB.EdgeChains[seam.B.Edge];
            int n = Math.Min(chainA.Length, chainB.Length);
            if (n == 0)
                continue;
            var pointsA = positions[pa];
            var pointsB = positions[pb];
            int Partner(int k) => seam.Reversed ? chainB[k] : chainB[chainB.Length - 1 - k];

            bool open = false;
            for (int k = 0; k < n && !open; k++)
                open = Vector3.Distance(pointsA[chainA[k]], pointsB[Partner(k)]) > ClosedDistance;
            if (!open)
                continue;

            var colour = ParseColour(Editing.PatternEditor.SeamColor(firstSeam + s));
            AddPolyline(pointsA, chainA, colour, edgeRadius, into);
            AddPolyline(pointsB, chainB, colour, edgeRadius, into);
            foreach (int k in Spaced(meshA.Points, n == chainA.Length ? chainA : chainA[..n]))
            {
                var a = pointsA[chainA[k]];
                var b = pointsB[Partner(k)];
                if (Vector3.Distance(a, b) > ClosedDistance)
                    into.Add(new ThreadSegment(a, b, colour, ThreadRadius));
            }
        }

        // Lines tacked together inside a piece (pleats stitched down).
        for (int i = 0; i < mesh.Pieces.Count; i++)
        {
            var piece = garment.FindPiece(mesh.Pieces[i].PieceId);
            if (piece == null || !shown(piece) || !piece.InternalLines.Any(l => l.TackLineId != null && l.TackLength > 0))
                continue;
            var pairs = Tacks.GetValue(mesh.Pieces[i], m => InternalLineMesher.TackPairs(piece, m));
            foreach (var (a, b) in pairs)
            {
                if (a < positions[i].Length && b < positions[i].Length && Vector3.Distance(positions[i][a], positions[i][b]) > ClosedDistance)
                    into.Add(new ThreadSegment(positions[i][a], positions[i][b], TackColour, ThreadRadius));
            }
        }
    }

    /// <summary>A tube along the vertices of an edge, one segment per stretch between two of them.</summary>
    public static void AddPolyline(Vector3[] points, int[] chain, Vector4 colour, float radius, List<ThreadSegment> into)
    {
        for (int k = 1; k < chain.Length; k++)
        {
            if (chain[k] < points.Length && chain[k - 1] < points.Length)
                into.Add(new ThreadSegment(points[chain[k - 1]], points[chain[k]], colour, radius));
        }
    }

    /// <summary>Threads spaced along an edge: indices into <paramref name="chain"/> about <see cref="SpacingCm"/> apart, both ends included.</summary>
    public static List<int> Spaced(Vector2[] pattern, int[] chain)
    {
        var picked = new List<int>();
        float along = 0;
        for (int k = 0; k < chain.Length; k++)
        {
            if (k > 0)
                along += Vector2.Distance(pattern[chain[k]], pattern[chain[k - 1]]);
            if (k == 0 || k == chain.Length - 1 || along >= SpacingCm)
            {
                // The end is always drawn; a thread just before it is dropped so the two do not crowd together.
                if (k == chain.Length - 1 && k > 0 && picked.Count > 1 && along < SpacingCm * 0.5f)
                    picked.RemoveAt(picked.Count - 1);
                picked.Add(k);
                along = 0;
            }
        }
        return picked;
    }

    /// <summary>"#RRGGBB" (or "#AARRGGBB") as an RGBA colour from 0 to 1; anything else is the first seam colour.</summary>
    public static Vector4 ParseColour(string hex)
    {
        string h = hex.TrimStart('#');
        if (h.Length == 8)
            h = h[2..];
        if (h.Length != 6 || !int.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
            return new Vector4(1f, 0.353f, 0.373f, 1f);
        return new Vector4(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1f);
    }

    /// <summary>
    /// The segments as one triangle mesh of six-sided tubes, coloured per vertex, ready for the viewport. Empty when
    /// there are no segments.
    /// </summary>
    public static (Vector3[] Positions, Vector3[] Normals, int[] Triangles, Vector4[] Colours) Tubes(IReadOnlyList<ThreadSegment> segments)
    {
        const int Sides = 6;
        int count = segments.Count(s => Vector3.DistanceSquared(s.A, s.B) > 1e-12f);
        var positions = new Vector3[count * Sides * 2];
        var normals = new Vector3[positions.Length];
        var colours = new Vector4[positions.Length];
        var triangles = new int[count * Sides * 6];
        int v = 0, t = 0;
        foreach (var s in segments)
        {
            var axis = s.B - s.A;
            float length = axis.Length();
            if (length * length <= 1e-12f)
                continue;
            axis /= length;
            // Vertex colours are taken as linear, unlike a material's base colour, so the sRGB seam colour is converted
            // to look the same as in the 2D view.
            var linear = new Vector4(MathF.Pow(s.Colour.X, 2.2f), MathF.Pow(s.Colour.Y, 2.2f), MathF.Pow(s.Colour.Z, 2.2f), s.Colour.W);
            // Any two directions across the segment.
            var helper = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            var u = Vector3.Normalize(Vector3.Cross(axis, helper));
            var w = Vector3.Cross(axis, u);
            int start = v;
            for (int i = 0; i < Sides; i++)
            {
                float angle = i * MathF.Tau / Sides;
                var n = u * MathF.Cos(angle) + w * MathF.Sin(angle);
                positions[v] = s.A + n * s.Radius;
                positions[v + 1] = s.B + n * s.Radius;
                normals[v] = normals[v + 1] = n;
                colours[v] = colours[v + 1] = linear;
                v += 2;
            }
            for (int i = 0; i < Sides; i++)
            {
                int a0 = start + 2 * i, a1 = a0 + 1;
                int b0 = start + 2 * ((i + 1) % Sides), b1 = b0 + 1;
                triangles[t++] = a0; triangles[t++] = b0; triangles[t++] = a1;
                triangles[t++] = a1; triangles[t++] = b0; triangles[t++] = b1;
            }
        }
        return (positions, normals, triangles, colours);
    }
}
