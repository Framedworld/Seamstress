using System.Numerics;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.IO;

namespace Seamstress.Tests;

/// <summary>A drape saved with a project is still the piece's drape when the project is opened again.</summary>
public class DrapeRoundTripTests
{
    [Fact]
    public void DrapesSurviveSavingPatternsWhosePointsAreNotRound()
    {
        var ws = new Workspace();
        var shirt = ws.AddTemplate("T-Shirt");
        // Points moved by an alteration land on arbitrary values; rounded on saving, some mesh vertices used to fall
        // the other side of the key's rounding and the drape was dropped when the file was read back.
        int moved = 0;
        foreach (var piece in shirt.Pieces)
        {
            foreach (var point in piece.Points)
                point.Position += new Vector2(0.0123457f * (1 + moved % 7), -0.0098761f * (1 + moved++ % 5));
        }
        var mesh = ws.MeshFor(shirt);
        foreach (var piece in shirt.Pieces)
        {
            var pm = mesh.Find(piece.Id)!;
            piece.Drape = Mesher.Arrange(piece, pm).SelectMany(p => new[] { p.X, p.Y, p.Z }).ToArray();
            piece.DrapeKey = pm.Key;
        }

        var loaded = GarmentFile.Deserialize(GarmentFile.Serialize(ws.Document));
        var garment = loaded.FindGarment(shirt.Id)!;
        var again = Mesher.Build(garment);
        foreach (var piece in garment.Pieces)
        {
            Assert.Equal(shirt.FindPiece(piece.Id)!.Points.Select(p => p.Position), piece.Points.Select(p => p.Position));
            Assert.Equal(piece.DrapeKey, again.Find(piece.Id)!.Key);
        }
    }
}
