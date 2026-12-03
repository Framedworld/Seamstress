using System.Numerics;
using System.Text.Json;
using Seamstress.Core;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>A hood made worn up, and pulling one garment while others move with it.</summary>
public class HoodUpTests
{
    private static readonly TriMesh Body = Avatar.CreateMannequin().Mesh;
    private static readonly BodyMeasurements Measured = BodyMeasurements.Measure(Body);

    [Fact]
    public void TheHeadIsMeasured()
    {
        Assert.True(Measured.Head.Count >= 3);
        Assert.Equal(Body.Bounds().Max.Y * 100f, Measured.HeadTopCm, 0.5f);
        Assert.All(Measured.Head, h => Assert.InRange(h.Centre.Y * 100f, Measured.NeckHeightCm - 0.1f, Measured.HeadTopCm));
        // Wider round the skull than round the neck.
        Assert.True(Measured.Head.Max(h => h.WidthCm) > Measured.Head[0].WidthCm);
    }

    [Fact]
    public void AHoodWornUpStandsRoundTheHead()
    {
        var ws = new Workspace();
        var hoodie = ws.AddTemplate("Fitted Hoodie", Body.Bounds().Max.Y, Body, new FitOptions { Sleeves = "none", Hood = false, OpenFront = true });
        var down = ws.AddHood(hoodie.Id, Measured);
        var up = ws.AddHood(hoodie.Id, Measured, up: true);
        float neck = Measured.NeckHeightCm * 0.01f, top = Measured.HeadTopCm * 0.01f;
        var head = Measured.Head.MaxBy(h => h.WidthCm)!;

        var upMesh = Mesher.Build(up);
        foreach (var piece in up.Pieces)
        {
            var points = Mesher.Arrange(piece, upMesh.Find(piece.Id)!);
            float side = piece.Name.StartsWith("Hood L", StringComparison.Ordinal) ? 1 : -1;
            var centre = points.Aggregate(Vector3.Zero, (a, p) => a + p) / points.Length;
            // Beside its side of the head, from the neck up past the crown.
            Assert.True(centre.X * side > head.Centre.X * side + head.WidthCm * 0.004f, $"{piece.Name} is not beside the head");
            Assert.InRange(points.Min(p => p.Y), neck - 0.06f, neck + 0.04f);
            Assert.True(points.Max(p => p.Y) > top - 0.02f, $"{piece.Name} does not reach the crown");
        }
        // Laid down, the same hood hangs below the neck instead.
        var downMesh = Mesher.Build(down);
        Assert.All(down.Pieces, p => Assert.True(Mesher.Arrange(p, downMesh.Find(p.Id)!).Average(q => q.Y) < neck));
    }

    [Fact]
    public void PullingOneGarmentCanMoveOthersWithIt()
    {
        var session = new GarmentSession();
        var tools = new McpToolRegistry(session);
        Assert.Contains(tools.GetToolDefinitions(), t => t!["name"]!.GetValue<string>() == "pull_cloth"
            && t["inputSchema"]!["properties"]!["withGarments"] != null);
        object Call(string name, string json)
        {
            using var args = JsonDocument.Parse(json);
            return tools.Dispatch(name, args.RootElement);
        }
        Call("add_template_garment", "{\"template\":\"Skirt\"}");
        Call("add_template_garment", "{\"template\":\"Skirt\"}");
        var (pulled, other) = (session.Doc.Garments[0], session.Doc.Garments[1]);
        Call("simulate", "{\"allGarments\":true,\"frames\":5,\"useGpu\":false}");
        var before = (float[])other.Pieces[0].Drape!.Clone();
        var piece = pulled.Pieces[0];

        // Alone, the other skirt stays exactly where it was.
        Call("pull_cloth", $"{{\"pieceId\":\"{piece.Id}\",\"x\":35,\"y\":25,\"radiusCm\":8,\"offsetCm\":[0,0,3],\"steps\":1,\"framesPerStep\":3,\"settleFrames\":0}}");
        Assert.Equal(before, other.Pieces[0].Drape);

        // With it, it simulates too.
        Call("pull_cloth", $"{{\"pieceId\":\"{piece.Id}\",\"x\":35,\"y\":25,\"radiusCm\":8,\"offsetCm\":[0,0,3],\"steps\":1,\"framesPerStep\":3,\"settleFrames\":0,\"withGarments\":\"{other.Id}\"}}");
        Assert.NotEqual(before, other.Pieces[0].Drape);

        using var bad = JsonDocument.Parse($"{{\"pieceId\":\"{piece.Id}\",\"x\":35,\"y\":25,\"offsetCm\":[0,0,1],\"withGarments\":\"nope\"}}");
        Assert.Throws<ArgumentException>(() => tools.Dispatch("pull_cloth", bad.RootElement));
    }
}
