using System.Numerics;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;

namespace Seamstress.Tests;

/// <summary>The sewing threads the 3D view draws between seams that are not closed yet.</summary>
public class SewingThreadsTests
{
    [Fact]
    public void OpenSeamsGetThreadsInTheirTwoDColours()
    {
        var ws = new Workspace();
        var skirt = ws.AddTemplate("Skirt");
        var mesh = ws.MeshFor(skirt);
        var positions = mesh.Pieces.Select(m => Mesher.Arrange(skirt.FindPiece(m.PieceId)!, m)).ToArray();
        Assert.NotEmpty(skirt.Seams);

        // Arranged around the body, the pieces are apart: every seam is outlined and threaded across the gap.
        var threads = new List<ThreadSegment>();
        SewingThreads.AddGarment(skirt, mesh, positions, 0, _ => true, 0, threads);
        Assert.NotEmpty(threads);
        for (int s = 0; s < skirt.Seams.Count; s++)
        {
            var colour = SewingThreads.ParseColour(PatternEditor.SeamColor(s));
            Assert.Contains(threads, t => t.Colour == colour && t.Radius == SewingThreads.ThreadRadius);
            Assert.Contains(threads, t => t.Colour == colour && t.Radius == SewingThreads.EdgeRadius);
        }
        // Threads come every few centimetres, not at every vertex of the edge.
        int threadCount = threads.Count(t => t.Radius == SewingThreads.ThreadRadius);
        Assert.True(threadCount < mesh.Stitches.Count, $"{threadCount} threads for {mesh.Stitches.Count} stitches");

        // A garment after the first takes its colours from after the first one's seams.
        var shifted = new List<ThreadSegment>();
        SewingThreads.AddGarment(skirt, mesh, positions, 3, _ => true, 0, shifted);
        Assert.Contains(shifted, t => t.Colour == SewingThreads.ParseColour(PatternEditor.SeamColor(3)));

        // Hidden pieces draw nothing, and neither do seams whose edges lie together.
        var hidden = new List<ThreadSegment>();
        SewingThreads.AddGarment(skirt, mesh, positions, 0, _ => false, 0, hidden);
        Assert.Empty(hidden);
        var together = positions.Select(p => new Vector3[p.Length]).ToArray();
        var closed = new List<ThreadSegment>();
        SewingThreads.AddGarment(skirt, mesh, together, 0, _ => true, 0, closed);
        Assert.Empty(closed);
    }

    [Fact]
    public void ThreadsBecomeColouredTubes()
    {
        var red = SewingThreads.ParseColour("#FF0000");
        Assert.Equal(new Vector4(1, 0, 0, 1), red);
        var segments = new[]
        {
            new ThreadSegment(Vector3.Zero, new Vector3(0, 0, 1), red, 0.01f),
            new ThreadSegment(Vector3.One, Vector3.One, red, 0.01f),               // no length: left out
        };
        var (positions, normals, triangles, colours) = SewingThreads.Tubes(segments);
        Assert.Equal(12, positions.Length);
        Assert.Equal(36, triangles.Length);
        Assert.All(triangles, i => Assert.InRange(i, 0, positions.Length - 1));
        Assert.All(positions, p => Assert.Equal(0.01f, new Vector2(p.X, p.Y).Length(), 0.0001f));
        Assert.All(normals, n => Assert.Equal(1f, n.Length(), 0.0001f));
        Assert.All(colours, c => Assert.Equal(new Vector4(1, 0, 0, 1), c));
        Assert.Empty(SewingThreads.Tubes(Array.Empty<ThreadSegment>()).Positions);
    }
}
