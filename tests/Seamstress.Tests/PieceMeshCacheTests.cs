using System.Numerics;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;

namespace Seamstress.Tests;

/// <summary>Editing one piece of a garment re-meshes only the pieces that changed.</summary>
public class PieceMeshCacheTests
{
    [Fact]
    public void OnlyChangedPiecesAreMeshedAgain()
    {
        var ws = new Workspace();
        var shirt = ws.AddTemplate("T-Shirt");
        var before = Mesher.Build(shirt);
        var again = Mesher.Build(shirt);
        Assert.All(before.Pieces.Zip(again.Pieces), p => Assert.Same(p.First, p.Second));

        // Nudge an inner point of a piece no seam runs along: only that piece changes.
        var piece = shirt.Pieces.OrderByDescending(p => p.Points.Count).First();
        var unsewnEdge = Enumerable.Range(0, piece.EdgeCount)
            .FirstOrDefault(e => !shirt.Seams.Any(s => (s.A.PieceId == piece.Id && s.A.Edge == e) || (s.B.PieceId == piece.Id && s.B.Edge == e)), -1);
        Assert.True(unsewnEdge >= 0);
        var point = piece.Points[(unsewnEdge + 1) % piece.Points.Count];
        point.Position += new Vector2(0.5f, 0.3f);
        var after = Mesher.Build(shirt);
        var edited = after.Find(piece.Id)!;
        Assert.NotSame(before.Find(piece.Id), edited);
        Assert.NotEqual(before.Find(piece.Id)!.Key, edited.Key);
        // It is the mesh a fresh build gives.
        Assert.Equal(Mesher.BuildPiece(piece, edited.EdgeChains.Select(c => c.Length - 1).ToArray(),
            shirt.EffectiveParticleDistance(piece), shirt.Topology).Key, edited.Key);
        // And put back, the first mesh comes back.
        point.Position -= new Vector2(0.5f, 0.3f);
        Assert.Same(before.Find(piece.Id), Mesher.Build(shirt).Find(piece.Id));
    }
}
