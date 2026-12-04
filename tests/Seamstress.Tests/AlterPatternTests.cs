using System.Numerics;
using System.Text.Json;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>Tailoring alterations: lengthen, shorten, widen, take in and let out, keeping seams equal and drapes in place.</summary>
public class AlterPatternTests
{
    private static Workspace.AlterLine Across(PatternPiece piece, float y, bool belowMoves = true)
        => new(piece.Id, new Vector2(-10, y), new Vector2(200, y), belowMoves ? -Vector2.UnitY : Vector2.UnitY);

    private static float Length(PatternPiece piece, int edge) => Outline.EdgeLength(piece, edge);

    [Fact]
    public void LengtheningASleeveLengthensBothSleevesAndKeepsTheirSeamsEqual()
    {
        var ws = new Workspace();
        var shirt = ws.AddTemplate("T-Shirt");
        var left = shirt.Pieces.Single(p => p.Name == "Sleeve L");
        var right = shirt.Pieces.Single(p => p.Name == "Sleeve R");
        var front = shirt.Pieces.Single(p => p.Name == "Front");
        var cuff = left.Points[0].Position;
        var cap = left.Points[3].Position;
        float underarm = Length(left, 1);
        var frontPoints = front.Points.Select(p => p.Position).ToArray();
        var mismatch = ws.SeamLengthsOf(shirt.Pieces.Select(p => p.Id).ToHashSet()).ToDictionary(s => s.SeamId, s => s.MismatchCm);

        var outcome = ws.AlterAtLine(Across(left, 8), 3);

        Assert.Contains(left.Id, outcome.Altered);
        Assert.Contains(right.Id, outcome.Altered);                       // its twin, cut the same
        Assert.DoesNotContain(front.Id, outcome.Altered);                  // the line crosses no seam to the body
        Assert.Equal(cuff - new Vector2(0, 3), left.Points[0].Position);   // the cuff end moved down
        Assert.Equal(cap, left.Points[3].Position);                        // the cap stayed
        Assert.Equal(left.Points.Select(p => p.Position), right.Points.Select(p => p.Position));
        Assert.InRange(Length(left, 1) - underarm, 2.5f, 3.1f);
        Assert.Equal(frontPoints, front.Points.Select(p => p.Position));
        // The template's own small differences (cap and armhole, the two underarm edges) are no bigger than they were.
        Assert.All(outcome.Seams, s => Assert.True(s.MismatchCm < mismatch[s.SeamId] + 0.1f, $"{s.PieceA} {s.EdgeA}/{s.PieceB} {s.EdgeB}: {s.MismatchCm}"));

        // One undo step puts both sleeves back.
        Assert.True(ws.History.Undo());
        Assert.Equal(cuff, ws.Document.FindPiece(left.Id)!.Points[0].Position);
        Assert.Equal(cuff, ws.Document.FindPiece(right.Id)!.Points[0].Position);
    }

    [Fact]
    public void LengtheningTheFrontOfASkirtLengthensTheBackAlongTheSideSeams()
    {
        var ws = new Workspace();
        var skirt = ws.AddTemplate("Skirt");
        var front = skirt.Pieces[0];
        var back = skirt.Pieces[1];
        float hemBack = back.Points[0].Position.Y;

        var outcome = ws.AlterAtLine(Across(front, 25), 5, twins: false);

        Assert.Contains(back.Id, outcome.Altered);
        Assert.Contains(outcome.Notes, n => n.Contains(back.Name));
        Assert.Equal(hemBack - 5, back.Points[0].Position.Y, 0.01f);
        foreach (var seam in skirt.Seams)
            Assert.Equal(Length(skirt.FindPiece(seam.A.PieceId)!, seam.A.Edge), Length(skirt.FindPiece(seam.B.PieceId)!, seam.B.Edge), 0.05f);

        // Shortening takes it back out again, seams still equal.
        ws.AlterAtLine(Across(front, 25), -5, twins: false);
        Assert.Equal(hemBack, back.Points[0].Position.Y, 0.01f);
        foreach (var seam in skirt.Seams)
            Assert.Equal(Length(skirt.FindPiece(seam.A.PieceId)!, seam.A.Edge), Length(skirt.FindPiece(seam.B.PieceId)!, seam.B.Edge), 0.05f);
    }

    [Fact]
    public void ASlashAndSpreadFanFlaresTheHemAndLeavesTheWaist()
    {
        var ws = new Workspace();
        var skirt = ws.AddTemplate("Skirt");
        var front = skirt.Pieces[0];
        float hem = Length(front, 0), waist = Length(front, 2);
        var line = new Workspace.AlterLine(front.Id, new Vector2(35, 50), new Vector2(35, -1), Vector2.UnitX, Hinge: new Vector2(35, 50));

        ws.AlterAtLine(line, 6, propagate: false, twins: false);

        Assert.InRange(Length(front, 0) - hem, 4.5f, 6.5f);       // the hem opened by about the amount
        Assert.InRange(MathF.Abs(Length(front, 2) - waist), 0, 0.3f);
    }

    [Fact]
    public void TakingInASideSeamMovesBothEdgesInAndTheTaperFades()
    {
        var ws = new Workspace();
        var skirt = ws.AddTemplate("Skirt");
        var front = skirt.Pieces[0];
        var back = skirt.Pieces[1];
        var a = front.Points[1].Position;   // side seam, hem end
        var b = front.Points[2].Position;   // side seam, waist end
        var inward = Vector2.Normalize(new Vector2(-(b - a).Y, (b - a).X));
        var backStart = back.Points[3].Position;

        var outcome = ws.AlterSeam(front.Id, 1, 1f);

        Assert.Contains(back.Id, outcome.Altered);
        Assert.Equal(1f, Vector2.Dot(front.Points[1].Position - a, inward), 0.01f);
        Assert.Equal(1f, Vector2.Dot(front.Points[2].Position - a, inward), 0.01f);
        Assert.Equal(0, front.Points[1].Position.Y, 0.001f);                 // slid along the hem
        Assert.True(Vector2.Distance(back.Points[3].Position, backStart) > 0.9f);
        foreach (var seam in skirt.Seams)
            Assert.Equal(Length(skirt.FindPiece(seam.A.PieceId)!, seam.A.Edge), Length(skirt.FindPiece(seam.B.PieceId)!, seam.B.Edge), 0.05f);

        // Tapered: nothing at the hem, the full amount from 40 cm along the edge.
        ws.History.Undo();
        front = ws.Document.FindPiece(front.Id)!;
        ws.AlterSeam(front.Id, 1, 2f, taperFromCm: 0, taperToCm: 40);
        Assert.Equal(a, front.Points[1].Position);
        Assert.Equal(2f, Vector2.Dot(front.Points[2].Position - a, inward), 0.01f);
        Assert.NotNull(front.Points[1].Curve);   // the taper bends the edge
    }

    [Fact]
    public void ADrapedPieceKeepsItsShapeWhereItDidNotChange()
    {
        var ws = new Workspace();
        var skirt = ws.AddTemplate("Skirt");
        var front = skirt.Pieces[0];
        var mesh = ws.MeshFor(skirt).Find(front.Id)!;
        var arranged = Mesher.Arrange(front, mesh);
        front.Drape = arranged.SelectMany(p => new[] { p.X, p.Y + 0.05f, p.Z }).ToArray();   // a "drape": lifted 5 cm
        front.DrapeKey = mesh.Key;
        var waistCorner = new Vector2(15, 50);
        int oldVertex = Nearest(mesh.Points, waistCorner);
        var before = Mesher.CurrentPositions(front, mesh)[oldVertex];

        var outcome = ws.AlterAtLine(Across(front, 25), 4, propagate: false, twins: false);

        var newMesh = ws.MeshFor(skirt).Find(front.Id)!;
        Assert.NotEqual(mesh.Key, newMesh.Key);
        Assert.Equal(newMesh.Key, front.DrapeKey);
        Assert.Contains(front.Id, outcome.DrapeCarried);
        var after = Mesher.CurrentPositions(front, newMesh)[Nearest(newMesh.Points, waistCorner)];
        Assert.True(Vector3.Distance(before, after) < 0.002f, $"{before} -> {after}");

        // keepDrape false lays the altered piece flat instead.
        ws.History.Undo();
        front = ws.Document.FindPiece(front.Id)!;
        var flat = ws.AlterAtLine(Across(front, 25), 4, propagate: false, twins: false, keepDrape: false);
        Assert.Contains(front.Id, flat.DrapeReset);
        Assert.Null(ws.Document.FindPiece(front.Id)!.Drape);
    }

    private static int Nearest(Vector2[] points, Vector2 at)
        => Enumerable.Range(0, points.Length).OrderBy(i => Vector2.DistanceSquared(points[i], at)).First();

    [Fact]
    public void AgentsCanAlterAPatternAndReadTheSeams()
    {
        var session = new GarmentSession();
        var tools = new McpToolRegistry(session);
        Assert.Contains(tools.GetToolDefinitions(), t => t!["name"]!.GetValue<string>() == "alter_pattern");
        JsonElement Call(string name, string json)
        {
            using var args = JsonDocument.Parse(json);
            return JsonSerializer.SerializeToElement(tools.Dispatch(name, args.RootElement));
        }
        Call("add_template_garment", "{\"template\":\"T-Shirt\"}");
        var shirt = session.Doc.Garments[0];
        var sleeve = shirt.Pieces.Single(p => p.Name == "Sleeve L");

        var report = Call("alter_pattern", $"{{\"operation\":\"shorten\",\"pieceId\":\"{sleeve.Id}\",\"atY\":8,\"amountCm\":2}}");
        Assert.Equal(2, report.GetProperty("altered").GetArrayLength());
        var underarm = report.GetProperty("seams").EnumerateArray().First(s => s.GetProperty("pieceA").GetString() == "Sleeve L" && s.GetProperty("edgeA").GetInt32() == 1);
        Assert.True(underarm.GetProperty("changed").GetBoolean());
        Assert.True(underarm.GetProperty("lengthACm").GetSingle() < underarm.GetProperty("wasACm").GetSingle() - 1.5f);

        var front = shirt.Pieces.Single(p => p.Name == "Front");
        var taken = Call("alter_pattern", $"{{\"operation\":\"take_in\",\"pieceId\":\"{front.Id}\",\"edge\":1,\"amountCm\":1}}");
        Assert.Equal(-2, taken.GetProperty("circumferenceChangeCm").GetSingle(), 0.01f);
        Assert.Throws<ArgumentException>(() => Call("alter_pattern", $"{{\"operation\":\"lengthen\",\"pieceId\":\"{front.Id}\",\"atY\":500,\"amountCm\":2}}"));
    }
}
