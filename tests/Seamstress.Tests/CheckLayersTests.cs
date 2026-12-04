using System.Numerics;
using System.Text.Json;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>
/// check_layers: spots where a tee pokes out through a jacket, with their places on both patterns, and whole pieces on
/// the wrong side. The "body" is an upright cylinder of radius 15 cm round the Y axis; nothing is simulated.
/// </summary>
public class CheckLayersTests
{
    private const float BodyRadius = 0.15f;

    private static JsonElement Json(object result) => JsonDocument.Parse(JsonSerializer.Serialize(result)).RootElement;

    private static object Call(McpToolRegistry registry, string name, object args)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(args));
        return registry.Dispatch(name, json.RootElement.Clone());
    }

    private static Avatar CylinderBody() => new()
    {
        Name = "cylinder",
        Mesh = new TriMesh { Positions = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }, Triangles = new[] { 0, 1, 2 } },
        Sdf = SdfGrid.FromFunction(p => MathF.Sqrt(p.X * p.X + p.Z * p.Z) - BodyRadius,
            new Vector3(-0.5f, -0.1f, -0.5f), new Vector3(0.5f, 2.1f, 0.5f), 0.01f),
    };

    private static PatternPiece Rect(Garment g, string name, float w, float h)
    {
        var piece = new PatternPiece
        {
            Name = name,
            Points = new() { new PatternPoint(0, 0), new PatternPoint(w, 0), new PatternPoint(w, h), new PatternPoint(0, h) },
        };
        g.Pieces.Add(piece);
        return piece;
    }

    private static void Drape(GarmentSession s, Garment g, PatternPiece piece, Func<Vector2, Vector3> at)
    {
        var mesh = s.Workspace.MeshFor(g).Find(piece.Id)!;
        piece.Drape = mesh.Points.SelectMany(p => { var q = at(p); return new[] { q.X, q.Y, q.Z }; }).ToArray();
        piece.DrapeKey = mesh.Key;
    }

    /// <summary>A pattern point wrapped round the body at a radius: u runs round the front, v up from y0.</summary>
    private static Vector3 Wrap(Vector2 p, float radius, float y0, float u0)
    {
        float angle = (p.X - u0) * 0.01f / radius;
        return new Vector3(radius * MathF.Sin(angle), y0 + p.Y * 0.01f, radius * MathF.Cos(angle));
    }

    /// <summary>A tee under a jacket; <paramref name="inner"/> gives the tee's radius at each of its pattern points.</summary>
    private static (GarmentSession Session, Garment Tee, Garment Jacket) Layers(Func<Vector2, float> inner)
    {
        var s = new GarmentSession();
        s.SetAvatar(CylinderBody());
        var tee = new Garment { Name = "Tee", Layer = 0, ParticleDistance = 1f };
        var jacket = new Garment { Name = "Jacket", Layer = 1, BodyOffset = 8, ParticleDistance = 1f };
        s.Doc.Garments.Add(tee);
        s.Doc.Garments.Add(jacket);
        var t = Rect(tee, "Tee front", 30, 30);
        var j = Rect(jacket, "Jacket front", 40, 40);
        Drape(s, tee, t, q => Wrap(q, inner(q), 1f, 15));
        Drape(s, jacket, j, q => Wrap(q, 0.19f, 0.95f, 20));
        return (s, tee, jacket);
    }

    [Fact]
    public void AnInnerLayerPokingThroughIsFoundOnBothPatterns()
    {
        var (s, tee, jacket) = Layers(q => Vector2.Distance(q, new Vector2(15, 15)) < 4f ? 0.20f : 0.17f);
        var registry = new McpToolRegistry(s);
        Assert.Contains(registry.GetToolDefinitions(), t => t!["name"]!.GetValue<string>() == "check_layers");
        var result = Json(Call(registry, "check_layers", new { }));

        Assert.False(result.GetProperty("ok").GetBoolean());
        var spot = Assert.Single(result.GetProperty("spots").EnumerateArray());
        Assert.Equal("show_through", spot.GetProperty("type").GetString());
        var inner = spot.GetProperty("inner");
        var outer = spot.GetProperty("outer");
        Assert.Equal("Tee", inner.GetProperty("garment").GetString());
        Assert.Equal("Tee front", inner.GetProperty("piece").GetString());
        Assert.Equal("Jacket", outer.GetProperty("garment").GetString());
        // The bulge is centred on the tee's (15, 15); the jacket over it is 5 cm further round and 5 cm higher up its own pattern.
        var ip = inner.GetProperty("patternCm");
        Assert.InRange(Vector2.Distance(new Vector2(ip[0].GetSingle(), ip[1].GetSingle()), new Vector2(15, 15)), 0f, 4f);
        var op = outer.GetProperty("patternCm");
        Assert.InRange(Vector2.Distance(new Vector2(op[0].GetSingle(), op[1].GetSingle()), new Vector2(20, 20)), 0f, 4f);
        Assert.InRange(spot.GetProperty("depthMm").GetSingle(), 7f, 12f);
        Assert.InRange(spot.GetProperty("areaCm2").GetSingle(), 20f, 70f);         // a disc of radius 4 cm is 50 cm²
        Assert.True(spot.GetProperty("vertices").GetInt32() >= 20);
        Assert.InRange(spot.GetProperty("look").GetProperty("yaw").GetSingle(), -10f, 10f);   // it is at the front
        var fixes = spot.GetProperty("fixes").EnumerateArray().Select(f => f.GetProperty("tool").GetString()).ToList();
        Assert.Equal("tuck_layers", fixes[0]);
        Assert.Contains("set_garment", fixes);
        Assert.Empty(result.GetProperty("wrongSide").EnumerateArray());
        var pair = Assert.Single(result.GetProperty("pairs").EnumerateArray());
        Assert.Equal("Tee", pair.GetProperty("inner").GetString());
        Assert.Equal("Jacket", pair.GetProperty("outer").GetString());

        // Only the garments asked about; the clean outfit has nothing to report.
        Assert.NotEmpty(LayerCheckTools.Analyse(s.Doc, s.Workspace.MeshFor, s.ActiveAvatar, new() { GarmentId = jacket.Id }).Spots);
        var (clean, _, _) = Layers(_ => 0.17f);
        var none = Json(Call(new McpToolRegistry(clean), "check_layers", new { }));
        Assert.True(none.GetProperty("ok").GetBoolean());
        Assert.Empty(none.GetProperty("spots").EnumerateArray());
        Assert.False(UndoableTools.Changes("check_layers"));
    }

    [Fact]
    public void AnEdgeOverTheOuterLayerIsAHemStackedTheWrongWay()
    {
        var (s, _, _) = Layers(q => q.Y < 1.2f && q.X > 5 && q.X < 25 ? 0.21f : 0.17f);
        var report = LayerCheckTools.Analyse(s.Doc, s.Workspace.MeshFor, s.ActiveAvatar);
        var spot = Assert.Single(report.Spots);
        Assert.Equal(LayerCheckTools.HemOrder, spot.Type);
        Assert.InRange(spot.Inner.PatternCm.Y, 0f, 1.2f);
        Assert.Contains(spot.Fixes, f => f.Tool == "pull_cloth");
        Assert.Empty(report.WrongSides);
    }

    [Fact]
    public void AWholePieceOverTheLayerMeantToCoverItIsFlagged()
    {
        // The whole tee front lies 2 cm out over the jacket (a hood that ended up over the cloak).
        var (s, tee, jacket) = Layers(_ => 0.21f);
        var report = LayerCheckTools.Analyse(s.Doc, s.Workspace.MeshFor, s.ActiveAvatar);
        var wrong = Assert.Single(report.WrongSides);
        Assert.Equal(LayerCheckTools.PieceOutside, wrong.Type);
        Assert.Equal("Tee front", wrong.Piece.Piece);
        Assert.Equal("Jacket", wrong.Other.Garment);
        Assert.True(wrong.Share > 0.9f);
        Assert.InRange(wrong.MeanOutMm, 15f, 25f);
        Assert.NotNull(wrong.PieceBodyMm);
        Assert.True(wrong.PieceBodyMm > wrong.OtherBodyMm);                    // further from the body than the jacket
        Assert.Contains(wrong.Fixes, f => f.Tool == "reset_drape" && (string?)f.Args!["garmentId"] == jacket.Id);
        Assert.Empty(report.Spots);                                             // its spots are not listed again
    }

    [Fact]
    public void APieceOfTheOuterGarmentUnderTheInnerOneIsFlagged()
    {
        // A small jacket panel ended up 1 cm under the tee it is worn over.
        var (s, _, jacket) = Layers(_ => 0.17f);
        var panel = Rect(jacket, "Jacket panel", 10, 10);
        Drape(s, jacket, panel, q => Wrap(q, 0.16f, 1.1f, 5));
        var report = LayerCheckTools.Analyse(s.Doc, s.Workspace.MeshFor, s.ActiveAvatar);
        var wrong = Assert.Single(report.WrongSides, w => w.Type == LayerCheckTools.PieceUnder);
        Assert.Equal("Jacket panel", wrong.Piece.Piece);
        Assert.Equal("Tee", wrong.Other.Garment);
        Assert.DoesNotContain(report.WrongSides, w => w.Type == LayerCheckTools.PieceOutside);
    }
}
