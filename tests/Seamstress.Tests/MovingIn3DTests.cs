using System.Numerics;
using Seamstress.Core.Editing;

namespace Seamstress.Tests;

/// <summary>While pieces are dragged with the 3D handles, only their place changes (so the interface redraws less).</summary>
public class MovingIn3DTests
{
    [Fact]
    public void MovingAndTurningPiecesLeavesThePatternAlone()
    {
        var ws = new Workspace();
        var skirt = ws.AddTemplate("Skirt");
        var piece = skirt.Pieces[0];
        var points = piece.AllPoints().Select(p => p.Position).ToArray();
        ws.SelectPiece(piece.Id);
        Assert.False(ws.IsMovingIn3D);

        Assert.True(ws.BeginPlacementEdit());
        int changes = 0;
        ws.History.Changed += () => changes++;
        ws.ApplyPlacementEdit(new Vector3(0.1f, 0, 0), Quaternion.Identity);
        ws.ApplyPlacementEdit(new Vector3(0.1f, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.3f));
        Assert.True(ws.IsMovingIn3D);
        Assert.True(changes >= 2);                                           // the 3D view still hears of every step
        Assert.Equal(points, piece.AllPoints().Select(p => p.Position));     // and the pattern is as it was
        ws.EndPlacementEdit();
        Assert.False(ws.IsMovingIn3D);                                       // the drag's end refreshes everything

        // Scaling reshapes the pattern, so it is not just a move.
        Assert.True(ws.BeginPlacementEdit());
        ws.ApplyPlacementScale(Vector3.Zero, 1.2f);
        Assert.False(ws.IsMovingIn3D);
        Assert.NotEqual(points, piece.AllPoints().Select(p => p.Position));
        ws.EndPlacementEdit();
    }
}
