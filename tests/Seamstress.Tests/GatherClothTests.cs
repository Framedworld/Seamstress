using System.Numerics;
using System.Text.Json;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>Gathers, elastic and bunching: fullness put into cloth on purpose, measured on the drape.</summary>
public class GatherClothTests
{
    /// <summary>Every seam names real edges, and those <paramref name="check"/> picks (all by default) are equal to within <paramref name="tolerance"/>.</summary>
    private static void AssertSeamsValid(Garment garment, float tolerance = 0.1f, Func<Seam, bool>? check = null)
    {
        foreach (var seam in garment.Seams)
        {
            var a = garment.FindPiece(seam.A.PieceId);
            var b = garment.FindPiece(seam.B.PieceId);
            Assert.NotNull(a);
            Assert.NotNull(b);
            Assert.InRange(seam.A.Edge, 0, a!.EdgeCount - 1);
            Assert.InRange(seam.B.Edge, 0, b!.EdgeCount - 1);
            if (check?.Invoke(seam) == false)
                continue;
            Assert.Equal(Outline.EdgeLength(a, seam.A.Edge), Outline.EdgeLength(b, seam.B.Edge), tolerance);
        }
    }

    [Fact]
    public void BunchingASleeveCutsABandAndKeepsEverythingSewn()
    {
        var ws = new Workspace();
        var shirt = ws.AddTemplate("T-Shirt");
        var sleeve = shirt.Pieces.Single(p => p.Name == "Sleeve L");
        int seamsBefore = shirt.Seams.Count;

        var bunch = ws.BunchBetween(sleeve.Id, alongY: true, 4, 10, 30);

        Assert.Equal(3, bunch.Pieces.Count);
        Assert.True(bunch.AlongWarp);
        Assert.Equal(0.7f, bunch.Band.Physics.ShrinkWarp, 0.001f);
        var (min, max) = Outline.Bounds(bunch.Band);
        Assert.Equal(4, min.Y, 0.01f);
        Assert.Equal(10, max.Y, 0.01f);
        // Each part keeps its own underarm seam, and the parts are sewn to each other along the cuts.
        foreach (var part in bunch.Pieces)
            Assert.Contains(shirt.Seams, s => s.A.PieceId == part.Id && s.B.PieceId == part.Id);
        Assert.Equal(2, shirt.Seams.Count(s => s.A.PieceId != s.B.PieceId && bunch.Pieces.Any(p => p.Id == s.A.PieceId) && bunch.Pieces.Any(p => p.Id == s.B.PieceId)));
        Assert.Equal(seamsBefore + 4, shirt.Seams.Count);
        // The template's underarm edges differ by 0.4 cm (and its caps and armholes by 0.9): the parts share that out.
        AssertSeamsValid(shirt, 0.45f, s => bunch.Pieces.Any(p => p.Id == s.A.PieceId) && bunch.Pieces.Any(p => p.Id == s.B.PieceId));

        // One undo step takes it all back.
        ws.History.Undo();
        Assert.Equal(seamsBefore, ws.Document.Garments[0].Seams.Count);
        Assert.Equal(4, ws.Document.Garments[0].Pieces.Count);
    }

    [Fact]
    public void ChannelsShortenOnlyStripsAlongTheSidesSoTheBandRuches()
    {
        var ws = new Workspace();
        var shirt = ws.AddTemplate("T-Shirt");
        var sleeve = shirt.Pieces.Single(p => p.Name == "Sleeve L");
        var (sMin, sMax) = Outline.Bounds(sleeve);

        var bunch = ws.BunchBetween(sleeve.Id, alongY: true, 4, 12, 40, channelCm: 2);

        Assert.Equal(5, bunch.Pieces.Count);                     // above, below, the band and a channel at each side
        Assert.Equal(1f, bunch.Band.Physics.ShrinkWarp);         // the band keeps its length...
        var channels = bunch.Pieces.Where(p => p.Name.Contains("channel")).ToList();
        Assert.Equal(2, channels.Count);
        Assert.All(channels, c => Assert.Equal(0.6f, c.Physics.ShrinkWarp, 0.001f));   // ...the channels draw it in
        foreach (var c in channels)
        {
            var (min, max) = Outline.Bounds(c);
            Assert.Equal(4, min.Y, 0.05f);
            Assert.Equal(12, max.Y, 0.05f);
            Assert.InRange(max.X - min.X, 1.9f, 5f);             // a narrow strip along a slanted side
        }
        var (bMin, bMax) = Outline.Bounds(bunch.Band);
        Assert.True(bMax.X - bMin.X > sMax.X - sMin.X - 10);
        // The channels are sewn to the band and to each other's sides as the underarm seam was: everything still sewn.
        AssertSeamsValid(shirt, 0.45f, s => bunch.Pieces.Any(p => p.Id == s.A.PieceId) && bunch.Pieces.Any(p => p.Id == s.B.PieceId));
        foreach (var c in channels)
            Assert.Contains(shirt.Seams, s => (s.A.PieceId == c.Id) != (s.B.PieceId == c.Id) && (s.A.PieceId == bunch.Band.Id || s.B.PieceId == bunch.Band.Id));
        ws.History.Undo();
        Assert.Equal(4, ws.Document.Garments[0].Pieces.Count);
    }

    [Fact]
    public void BunchingTheSkirtFrontDividesTheBacksSideSeamsToMatch()
    {
        var ws = new Workspace();
        var skirt = ws.AddTemplate("Skirt");
        var front = skirt.Pieces[0];
        var back = skirt.Pieces[1];

        var bunch = ws.BunchBetween(front.Id, alongY: true, 10, 30, 20);

        Assert.Equal(3, bunch.Pieces.Count);
        Assert.Equal(8, back.Points.Count);            // each side seam edge divided twice
        Assert.Equal(8, skirt.Seams.Count);            // 2 x 3 side seam parts, and the two cuts
        AssertSeamsValid(skirt);
    }

    [Fact]
    public void AnElasticBandOnASlantedEdgeIsTurnedToRunAlongTheGrain()
    {
        var ws = new Workspace();
        var skirt = ws.AddTemplate("Skirt");
        var front = skirt.Pieces[0];

        // The waist runs along X: weft, nothing turned.
        var waist = ws.ElasticBand(front.Id, 2, 3, 0.8f);
        Assert.False(waist.AlongWarp);
        Assert.Equal(0, waist.TurnedDegrees, 0.01f);
        Assert.Equal(0.8f, waist.Band.Physics.ShrinkWeft, 0.001f);
        AssertSeamsValid(skirt);

        // The side seam runs at about 73 degrees: the band is turned to lie along X.
        var side = ws.ElasticBand(front.Id, 1, 3, 0.85f);
        Assert.InRange(MathF.Abs(side.TurnedDegrees), 60, 80);
        var (min, max) = Outline.Bounds(side.Band);
        Assert.True(max.X - min.X > 3 * (max.Y - min.Y), $"{max - min}");
        Assert.Equal(0.85f, side.Band.Physics.ShrinkWeft, 0.001f);
        Assert.NotNull(side.Band.Drape);                // kept where it was in 3D
        AssertSeamsValid(skirt);
    }

    [Fact]
    public void AgentsCanGatherElasticateAndBunchOnTheCpu()
    {
        var session = new GarmentSession();
        var tools = new McpToolRegistry(session);
        Assert.Contains(tools.GetToolDefinitions(), t => t!["name"]!.GetValue<string>() == "gather_cloth");
        JsonElement Call(string name, string json)
        {
            using var args = JsonDocument.Parse(json);
            return JsonSerializer.SerializeToElement(tools.Dispatch(name, args.RootElement));
        }
        Call("add_template_garment", "{\"template\":\"Skirt\"}");
        var skirt = session.Doc.Garments[0];
        var front = skirt.Pieces[0];

        // A ruffle 120 cm long gathered into the 70 cm hem.
        var ruffle = Call("add_rectangle_piece", $"{{\"garmentId\":\"{skirt.Id}\",\"name\":\"Ruffle\",\"widthCm\":120,\"heightCm\":10,\"x\":0,\"y\":0.5,\"z\":0.25}}");
        string ruffleId = ruffle.GetProperty("pieceId").GetString()!;
        var gather = Call("gather_cloth", $"{{\"mode\":\"gather\",\"pieceAId\":\"{ruffleId}\",\"edgeA\":2,\"pieceBId\":\"{front.Id}\",\"edgeB\":0,\"frames\":12,\"useGpu\":false}}");
        Assert.Equal(120f / 70f, gather.GetProperty("gatherRatio").GetSingle(), 0.01f);
        Assert.Equal("CPU", gather.GetProperty("simulation").GetProperty("backend").GetString());
        Assert.True(gather.GetProperty("gathered").GetProperty("drapedCm").GetSingle() > 0);
        Assert.Contains(skirt.Seams, s => s.A.PieceId == ruffleId || s.B.PieceId == ruffleId);

        var elastic = Call("gather_cloth", $"{{\"mode\":\"elastic\",\"pieceId\":\"{front.Id}\",\"edge\":2,\"widthCm\":3,\"shrink\":0.8,\"frames\":8,\"useGpu\":false}}");
        Assert.Equal(0.8f, elastic.GetProperty("shrink").GetSingle(), 0.001f);
        Assert.True(elastic.GetProperty("drapedCm").ValueKind == JsonValueKind.Number);

        var back = skirt.Pieces.First(p => p.Name.Contains("Back"));
        var bunch = Call("gather_cloth", $"{{\"mode\":\"bunch\",\"pieceId\":\"{back.Id}\",\"fromCm\":10,\"toCm\":25,\"percent\":25,\"frames\":8,\"useGpu\":false,\"creases\":true}}");
        Assert.Equal(15, bunch.GetProperty("patternCm").GetSingle(), 0.05f);
        Assert.True(bunch.GetProperty("drapedCm").ValueKind == JsonValueKind.Number);
        Assert.Equal(JsonValueKind.Object, bunch.GetProperty("creases").ValueKind);
        AssertSeamsValid(skirt, 0.15f, s => s.A.PieceId != ruffleId && s.B.PieceId != ruffleId);
    }
}
