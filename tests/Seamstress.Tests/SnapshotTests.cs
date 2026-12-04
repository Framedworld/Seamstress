using System.Text.Json;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>snapshot: named copies of the project kept, listed, compared and put back as one undo step.</summary>
public class SnapshotTests
{
    private static JsonElement Json(object result) => JsonDocument.Parse(JsonSerializer.Serialize(result)).RootElement;

    private static object Call(Func<string, JsonElement, object> run, string name, object args)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(args));
        return run(name, json.RootElement.Clone());
    }

    /// <summary>Gives every piece of the garment a "drape": its arrangement lifted by <paramref name="lift"/> metres.</summary>
    private static void FakeDrape(GarmentSession s, Garment g, float lift)
    {
        foreach (var pm in s.Workspace.MeshFor(g).Pieces)
        {
            var piece = g.FindPiece(pm.PieceId)!;
            piece.Drape = Mesher.Arrange(piece, pm).SelectMany(p => new[] { p.X, p.Y + lift, p.Z }).ToArray();
            piece.DrapeKey = pm.Key;
        }
    }

    private static float FirstY(GarmentSession s, Garment g)
    {
        var piece = s.Doc.FindGarment(g.Id)!.Pieces[0];
        return Mesher.CurrentPositions(piece, s.Workspace.MeshFor(s.Doc.FindGarment(g.Id)!).Find(piece.Id)!)[0].Y;
    }

    [Fact]
    public void ASnapshotIsKeptComparedAndPutBackAsOneUndoStep()
    {
        var session = new GarmentSession();
        var registry = new McpToolRegistry(session);
        Assert.Contains(registry.GetToolDefinitions(), t => t!["name"]!.GetValue<string>() == "snapshot");
        var tools = new UndoableTools(session.Workspace, registry);
        object Run(object args) => Call(tools.Run, "snapshot", args);

        var skirt = session.Workspace.AddTemplate("Skirt");
        FakeDrape(session, skirt, 0f);
        float y0 = FirstY(session, skirt);
        string undoBefore = session.Workspace.History.UndoName;

        var saved = Json(Run(new { action = "save", name = "before", note = "as draped" }));
        Assert.True(saved.GetProperty("ok").GetBoolean());
        Assert.Equal(undoBefore, session.Workspace.History.UndoName);          // keeping a copy is not an edit

        // The cloth moves 5 cm up: compare sees it.
        FakeDrape(session, skirt, 0.05f);
        var compare = Json(Run(new { action = "compare", name = "before" }));
        Assert.Equal("current", compare.GetProperty("b").GetString());
        var g = Assert.Single(compare.GetProperty("garments").EnumerateArray());
        Assert.Equal("changed", g.GetProperty("status").GetString());
        Assert.InRange(g.GetProperty("meanMoveMm").GetSingle(), 49f, 51f);
        Assert.InRange(g.GetProperty("maxMoveMm").GetSingle(), 49f, 51f);
        Assert.True(g.GetProperty("openSeams").TryGetProperty("a", out _));

        // Restore puts the cloth back as one undo step; the snapshot can be restored again afterwards.
        var restored = Json(Run(new { action = "restore", name = "before", keepCurrentAs = "lifted" }));
        Assert.True(restored.GetProperty("ok").GetBoolean());
        Assert.Equal(y0, FirstY(session, skirt), 1e-4f);
        Assert.Equal("Agent: snapshot", session.Workspace.History.UndoName);
        session.Workspace.History.Undo();
        Assert.Equal(y0 + 0.05f, FirstY(session, skirt), 1e-4f);
        Run(new { action = "restore", name = "before" });
        Assert.Equal(y0, FirstY(session, skirt), 1e-4f);

        // Two snapshots compared with each other; the same state compares unchanged.
        var between = Json(Run(new { action = "compare", name = "before", other = "lifted" }));
        Assert.InRange(Assert.Single(between.GetProperty("garments").EnumerateArray()).GetProperty("meanMoveMm").GetSingle(), 49f, 51f);
        var same = Json(Run(new { action = "compare", name = "before" }));
        Assert.Equal("unchanged", Assert.Single(same.GetProperty("garments").EnumerateArray()).GetProperty("status").GetString());

        var list = Json(Run(new { action = "list" }));
        Assert.Equal(2, list.GetProperty("count").GetInt32());
        Assert.Equal(new[] { "before", "lifted" }, list.GetProperty("snapshots").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Run(new { action = "delete", name = "lifted" });
        Assert.Single(session.Snapshots);
        Assert.Throws<ArgumentException>(() => Run(new { action = "restore", name = "lifted" }));
    }

    [Fact]
    public void RestoringWithoutTheWindowIsAnUndoStepOfItsOwnAndAGarmentAddedSinceGoes()
    {
        var session = new GarmentSession();
        var registry = new McpToolRegistry(session);
        object Run(object args) => Call(registry.Dispatch, "snapshot", args);
        session.Workspace.AddTemplate("Skirt");
        Run(new { action = "save", name = "one" });
        var shirt = session.Workspace.AddTemplate("T-Shirt");
        Assert.Equal(2, session.Doc.Garments.Count);

        var compare = Json(Run(new { action = "compare", name = "one" }));
        Assert.Contains(compare.GetProperty("garments").EnumerateArray(),
            x => x.GetProperty("garmentId").GetString() == shirt.Id && x.GetProperty("status").GetString() == "only_in_other");

        Run(new { action = "restore", name = "one" });
        Assert.Single(session.Doc.Garments);
        Assert.Equal("Restore snapshot one", session.Workspace.History.UndoName);
        session.Workspace.History.Undo();
        Assert.Equal(2, session.Doc.Garments.Count);
    }

    [Fact]
    public void ACompareCanBeRenderedSideBySideAndASnapshotWrittenToAFile()
    {
        var session = new GarmentSession();
        var registry = new McpToolRegistry(session);
        object Run(object args) => Call(registry.Dispatch, "snapshot", args);
        var skirt = session.Workspace.AddTemplate("Skirt");
        FakeDrape(session, skirt, 0f);
        string dir = Path.Combine(Path.GetTempPath(), "seamstress-snapshot-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string file = Path.Combine(dir, "before.garment.json");
            var saved = Json(Run(new { action = "save", name = "before", path = file }));
            Assert.True(File.Exists(file));
            Assert.Equal(Path.GetFullPath(file), saved.GetProperty("saved").GetProperty("savedTo").GetString());
            Assert.Null(session.Workspace.FilePath);                         // the project's own file is left alone

            FakeDrape(session, skirt, 0.1f);
            string png = Path.Combine(dir, "compare.png");
            var compare = Json(Run(new { action = "compare", name = "before", render = true, outputPath = png, height = 160 }));
            Assert.Equal(png, compare.GetProperty("picture").GetString());
            var image = RgbaImage.Load(png);
            Assert.Equal(160, image.Height);
            Assert.Equal(2 * 120 + 8, image.Width);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}
