using System.Numerics;
using System.Text.Json;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;
using Seamstress.Mcp;
using Xunit.Abstractions;

namespace Seamstress.Tests;

/// <summary>
/// check_pattern: each problem built into a small garment is found, ranked and given a fix, without simulating. The
/// "body" is an upright cylinder of radius 15 cm round the Y axis.
/// </summary>
public class CheckPatternTests
{
    private readonly ITestOutputHelper _output;

    public CheckPatternTests(ITestOutputHelper output) => _output = output;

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
        Sdf = SdfGrid.FromFunction(p => MathF.Sqrt(p.X * p.X + p.Z * p.Z) - 0.15f,
            new Vector3(-0.6f, -0.1f, -0.6f), new Vector3(0.6f, 2.1f, 0.6f), 0.01f),
    };

    private static PatternPiece Rect(Garment g, string name, float w, float h, Vector3 at, float ry = 0, string? bottom = null)
    {
        var piece = new PatternPiece
        {
            Name = name,
            Points = new()
            {
                new PatternPoint(0, 0) { EdgeName = bottom }, new PatternPoint(w, 0), new PatternPoint(w, h), new PatternPoint(0, h),
            },
            Placement = new Placement { Position = at, Rotation = new Vector3(0, ry, 0) },
        };
        g.Pieces.Add(piece);
        return piece;
    }

    private static (GarmentSession Session, Garment Garment) Setup()
    {
        var s = new GarmentSession();
        s.SetAvatar(CylinderBody());
        var g = new Garment { Name = "Top", ParticleDistance = 2f };
        s.Doc.Garments.Add(g);
        return (s, g);
    }

    private static List<PatternCheckTools.Issue> Check(GarmentSession s)
        => PatternCheckTools.Analyse(s.Doc, s.Workspace.MeshFor, s.ActiveAvatar);

    [Fact]
    public void TwoPanelsSewnSideBySideAreClean()
    {
        var (s, g) = Setup();
        // Two panels in front of the body, side by side, facing out; the right edge of one sewn to the left edge of the other.
        var a = Rect(g, "Left", 20, 30, new Vector3(-0.1f, 1.1f, 0.3f), bottom: "hem");
        var b = Rect(g, "Right", 20, 30, new Vector3(0.1f, 1.1f, 0.3f), bottom: "hem");
        g.Seams.Add(new Seam { A = new EdgeRef(a.Id, 1), B = new EdgeRef(b.Id, 3) });
        var registry = new McpToolRegistry(s);
        Assert.Contains(registry.GetToolDefinitions(), t => t!["name"]!.GetValue<string>() == "check_pattern");
        var result = Json(Call(registry, "check_pattern", new { }));
        _output.WriteLine(result.ToString());
        Assert.True(result.GetProperty("ok").GetBoolean());
        var issues = result.GetProperty("issues").EnumerateArray().ToList();
        Assert.DoesNotContain(issues, i => i.GetProperty("severity").GetString() is "critical" or "major");
        // The hems are listed as meant to be open, the other unsewn edges as worth a look.
        Assert.Contains(issues, i => i.GetProperty("type").GetString() == PatternCheckTools.OpenEdges && i.GetProperty("severity").GetString() == "info");
        Assert.Contains(issues, i => i.GetProperty("type").GetString() == PatternCheckTools.OpenEdges && i.GetProperty("severity").GetString() == "minor");
        Assert.False(UndoableTools.Changes("check_pattern"));
    }

    [Fact]
    public void ASeamSewnTheWayThatTwistsIsFound()
    {
        var (s, g) = Setup();
        var a = Rect(g, "Left", 20, 30, new Vector3(-0.1f, 1.1f, 0.3f));
        var b = Rect(g, "Right", 20, 30, new Vector3(0.1f, 1.1f, 0.3f));
        var seam = new Seam { A = new EdgeRef(a.Id, 1), B = new EdgeRef(b.Id, 3), Reversed = true };
        g.Seams.Add(seam);
        var issue = Assert.Single(Check(s), i => i.Type == PatternCheckTools.Twisted);
        Assert.Equal("critical", issue.Severity);
        Assert.Equal(seam.Id, issue.SeamId);
        Assert.Equal("reverse_seam", issue.Fix.Tool);
        Assert.Equal(seam.Id, issue.Fix.Args!["seamId"]);
    }

    [Fact]
    public void EdgesOfDifferentLengthsAreReportedWithTheIntent()
    {
        var (s, g) = Setup();
        var a = Rect(g, "Skirt", 20, 40, new Vector3(-0.1f, 1.1f, 0.3f));
        var b = Rect(g, "Panel", 20, 30, new Vector3(0.1f, 1.1f, 0.3f));
        g.Seams.Add(new Seam { A = new EdgeRef(a.Id, 1), B = new EdgeRef(b.Id, 3) });
        var issue = Assert.Single(Check(s), i => i.Type == PatternCheckTools.LengthMismatch);
        Assert.Equal("Skirt", issue.Piece);
        Assert.Equal(25f, (float)issue.Details["percent"]!, 0.5f);
        Assert.Contains("gather", issue.Description);

        // Small ease is fine below the threshold.
        var (s2, g2) = Setup();
        var c = Rect(g2, "Back", 20, 30.5f, new Vector3(-0.1f, 1.1f, 0.3f));
        var d = Rect(g2, "Front", 20, 30, new Vector3(0.1f, 1.1f, 0.3f));
        g2.Seams.Add(new Seam { A = new EdgeRef(c.Id, 1), B = new EdgeRef(d.Id, 3) });
        Assert.DoesNotContain(Check(s2), i => i.Type == PatternCheckTools.LengthMismatch);
    }

    [Fact]
    public void SeamsSewnTwiceToThemselvesOrToNothingAreFound()
    {
        var (s, g) = Setup();
        var a = Rect(g, "Left", 20, 30, new Vector3(-0.1f, 1.1f, 0.3f));
        var b = Rect(g, "Right", 20, 30, new Vector3(0.1f, 1.1f, 0.3f));
        var loose = Rect(g, "Pocket", 10, 10, new Vector3(0f, 1.0f, 0.3f));
        g.Seams.Add(new Seam { A = new EdgeRef(a.Id, 1), B = new EdgeRef(b.Id, 3) });
        g.Seams.Add(new Seam { A = new EdgeRef(b.Id, 3), B = new EdgeRef(a.Id, 1) });              // the same seam again
        g.Seams.Add(new Seam { A = new EdgeRef(a.Id, 2), B = new EdgeRef(a.Id, 2) });              // an edge to itself
        g.Seams.Add(new Seam { A = new EdgeRef(a.Id, 0), B = new EdgeRef(b.Id, 0) });
        g.Seams.Add(new Seam { A = new EdgeRef(a.Id, 0), B = new EdgeRef(b.Id, 2) });              // edge 0 of Left twice
        g.Seams.Add(new Seam { A = new EdgeRef("gone", 0), B = new EdgeRef(b.Id, 1) });            // a piece deleted since
        var issues = Check(s);
        Assert.Single(issues, i => i.Type == PatternCheckTools.DuplicateSeam);
        Assert.Single(issues, i => i.Type == PatternCheckTools.SelfSewn);
        Assert.Single(issues, i => i.Type == PatternCheckTools.BrokenSeam);
        var twice = Assert.Single(issues, i => i.Type == PatternCheckTools.SewnTwice);
        Assert.Equal("Left", twice.Piece);
        var unsewn = Assert.Single(issues, i => i.Type == PatternCheckTools.UnsewnPiece);
        Assert.Equal("Pocket", unsewn.Piece);
        // Ranked: the broken and self-sewn seams come before the rest.
        Assert.Equal("critical", issues[0].Severity);
        Assert.True(issues.Zip(issues.Skip(1)).All(p => p.First.Score >= p.Second.Score));
    }

    [Fact]
    public void PiecesArrangedInsideOutOrInsideTheBodyAreFound()
    {
        var (s, g) = Setup();
        var a = Rect(g, "Front", 20, 30, new Vector3(0f, 1.1f, 0.3f), ry: 180);      // facing the body
        var b = Rect(g, "Back", 20, 30, new Vector3(0f, 1.1f, -0.05f), ry: 180);     // in the body
        g.Seams.Add(new Seam { A = new EdgeRef(a.Id, 1), B = new EdgeRef(b.Id, 3) });
        var issues = Check(s);
        var inward = Assert.Single(issues, i => i.Type == PatternCheckTools.FacingInward);
        Assert.Equal("Front", inward.Piece);
        Assert.Equal("arrange_piece_3d", inward.Fix.Tool);
        Assert.Equal(0f, (float)inward.Fix.Args!["ry"]!, 0.1f);
        var inBody = Assert.Single(issues, i => i.Type == PatternCheckTools.InBody);
        Assert.Equal("Back", inBody.Piece);
        Assert.True((float)inBody.Fix.Args!["z"]! < -0.15f);                          // moved out behind the body
    }

    [Fact]
    public void ASeamWithTheBodyBetweenItsEdgesIsFound()
    {
        var (s, g) = Setup();
        // Front and back panels narrower than the body: their side seam has to pass through it.
        var front = Rect(g, "Front", 12, 30, new Vector3(0f, 1.1f, 0.3f));
        var back = Rect(g, "Back", 12, 30, new Vector3(0f, 1.1f, -0.3f), ry: 180);
        g.Seams.Add(new Seam { A = new EdgeRef(front.Id, 1), B = new EdgeRef(back.Id, 3) });
        var issue = Assert.Single(Check(s), i => i.Type == PatternCheckTools.BodyBetween);
        Assert.InRange((float)issue.Details["depthCm"]!, 7f, 11f);
        Assert.Equal("major", issue.Severity);

        // Panels wider than the body meet round its sides.
        var (s2, g2) = Setup();
        var wideFront = Rect(g2, "Front", 40, 30, new Vector3(0f, 1.1f, 0.3f));
        var wideBack = Rect(g2, "Back", 40, 30, new Vector3(0f, 1.1f, -0.3f), ry: 180);
        g2.Seams.Add(new Seam { A = new EdgeRef(wideFront.Id, 1), B = new EdgeRef(wideBack.Id, 3) });
        Assert.DoesNotContain(Check(s2), i => i.Type == PatternCheckTools.BodyBetween);
    }

    [Fact]
    public void ASurfaceStitchRunningOffItsHostIsFound()
    {
        var (s, g) = Setup();
        var host = Rect(g, "Front", 20, 30, new Vector3(0f, 1.1f, 0.3f));
        var patch = Rect(g, "Pocket", 12, 10, new Vector3(0f, 1.1f, 0.32f));
        g.SurfaceStitches.Add(new SurfaceStitch
        {
            SourcePieceId = patch.Id, SourceEdge = 0, TargetPieceId = host.Id,
            TargetStart = new Vector2(14, 5), TargetEnd = new Vector2(26, 5),
        });
        var issue = Assert.Single(Check(s), i => i.Type == PatternCheckTools.StitchOffHost);
        Assert.InRange((float)issue.Details["outsideCm"]!, 5f, 7f);
        Assert.Equal("sew_surface_stitch", issue.Fix.Tool);
        Assert.DoesNotContain(Check(s), i => i.Type == PatternCheckTools.UnsewnPiece);   // the pocket is stitched on

        g.SurfaceStitches[0].TargetStart = new Vector2(4, 5);
        g.SurfaceStitches[0].TargetEnd = new Vector2(16, 5);
        Assert.DoesNotContain(Check(s), i => i.Type == PatternCheckTools.StitchOffHost);
    }

    [Fact]
    public void ATemplateGarmentHasNoSeriousProblems()
    {
        var s = new GarmentSession();                    // the mannequin
        var shirt = s.Workspace.AddTemplate("T-Shirt");
        var result = Json(Call(new McpToolRegistry(s), "check_pattern", new { garmentId = shirt.Id }));
        _output.WriteLine(result.ToString());
        Assert.DoesNotContain(result.GetProperty("issues").EnumerateArray(), i => i.GetProperty("severity").GetString() == "critical");
    }
}
