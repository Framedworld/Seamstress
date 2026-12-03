using System.Numerics;
using System.Text.Json;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;
using Seamstress.Mcp;
using Xunit;
using Xunit.Abstractions;

namespace Seamstress.Tests;

/// <summary>The agent tools for collision forms and inflation (add/set/delete_collision_form, set_garment inflation).</summary>
// These switch the process-wide ClothAcceleration.Enabled, so they run one at a time.
[Collection("Cloth acceleration")]
public class CollisionFormToolTests
{
    private readonly ITestOutputHelper _output;

    public CollisionFormToolTests(ITestOutputHelper output) => _output = output;

    private static JsonElement Json(object result) => JsonDocument.Parse(JsonSerializer.Serialize(result)).RootElement;

    private static object Call(Func<string, JsonElement, object> run, string name, object args)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(args));
        return run(name, json.RootElement.Clone());
    }

    [Fact]
    public void FormsAreAddedChangedAndDeletedAsUndoSteps()
    {
        var session = new GarmentSession();
        var registry = new McpToolRegistry(session);
        foreach (string name in new[] { "add_collision_form", "set_collision_form", "delete_collision_form" })
            Assert.Contains(registry.GetToolDefinitions(), t => t!["name"]!.GetValue<string>() == name);
        var tools = new UndoableTools(session.Workspace, registry);
        object Run(string name, object args) => Call(tools.Run, name, args);
        var garment = new Garment { Name = "Hoodie" };
        session.Doc.Garments.Add(garment);

        var added = Json(Run("add_collision_form", new
        {
            shape = "capsule", position = new[] { 0.1f, 1.4f, 0f }, rotationDeg = new[] { 0f, 0f, 90f },
            diameterCm = 12, heightCm = 40, frictionPercent = 70, garmentId = garment.Id, name = "Shoulders",
        }));
        string id = added.GetProperty("form").GetProperty("id").GetString()!;
        var form = Assert.Single(session.Doc.Colliders);
        Assert.Equal(id, form.Id);
        Assert.Equal(CollisionShape.Capsule, form.Shape);
        Assert.Equal(new Vector3(0.12f, 0.40f, 0.12f), form.Size);
        Assert.Equal(new Vector3(0.1f, 1.4f, 0f), form.Position);
        Assert.Equal(90f, form.Rotation.Z);
        Assert.Equal(70f, form.Friction);
        Assert.Equal(garment.Id, form.GarmentId);
        Assert.True(form.Collides);
        Assert.Equal("Agent: add collision form", session.Workspace.History.UndoName);

        Run("set_collision_form", new { id = "Shoulders", collides = false, visible = false, garmentId = "all", position = new[] { 0f, 1.5f, 0.02f } });
        form = Assert.Single(session.Doc.Colliders);
        Assert.False(form.Collides);
        Assert.False(form.Visible);
        Assert.Null(form.GarmentId);
        Assert.Equal(new Vector3(0, 1.5f, 0.02f), form.Position);
        Assert.Equal(new Vector3(0.12f, 0.40f, 0.12f), form.Size); // untouched fields stay
        Assert.Equal("Agent: set collision form", session.Workspace.History.UndoName);

        Run("set_collision_form", new { id, shape = "box", sizeCm = new[] { 30, 10, 20 } });
        Assert.Equal(CollisionShape.Box, session.Doc.Colliders[0].Shape);
        Assert.Equal(new Vector3(0.3f, 0.1f, 0.2f), session.Doc.Colliders[0].Size);

        // A wrong argument leaves the form as it was and makes no undo step.
        Assert.ThrowsAny<Exception>(() => Run("set_collision_form", new { id, sizeCm = new[] { 0, 10, 20 } }));
        Assert.Equal(new Vector3(0.3f, 0.1f, 0.2f), session.Doc.Colliders[0].Size);

        Run("delete_collision_form", new { id });
        Assert.Empty(session.Doc.Colliders);
        Assert.Equal("Agent: delete collision form", session.Workspace.History.UndoName);

        session.Workspace.History.Undo();
        Assert.Equal(CollisionShape.Box, Assert.Single(session.Doc.Colliders).Shape);
        session.Workspace.History.Undo();
        session.Workspace.History.Undo();
        Assert.Equal(CollisionShape.Capsule, Assert.Single(session.Doc.Colliders).Shape);
        Assert.True(session.Doc.Colliders[0].Collides);
        session.Workspace.History.Undo();
        Assert.Empty(session.Doc.Colliders);

        // The summary lists forms and each garment's inflation; set_garment sets it.
        Run("add_collision_form", new { shape = "sphere", position = new[] { 0f, 1f, 0f }, radiusCm = 10 });
        var inflated = Json(Run("set_garment", new { garmentId = garment.Id, inflation = 140 }));
        Assert.Equal(100f, inflated.GetProperty("inflation").GetSingle());
        var summary = Json(registry.Dispatch("get_project_summary", default));
        var listed = Assert.Single(summary.GetProperty("collisionForms").EnumerateArray());
        Assert.Equal("sphere", listed.GetProperty("shape").GetString());
        Assert.Equal(20f, listed.GetProperty("diameterCm").GetSingle(), 0.001f);
        Assert.Equal(100f, summary.GetProperty("garments").EnumerateArray()
            .Single(g => g.GetProperty("id").GetString() == garment.Id).GetProperty("inflation").GetSingle());
    }

    [Fact]
    public void AFormAroundTheHeadSitsOnTheMeasuredHead()
    {
        var session = new GarmentSession();
        var tools = new McpToolRegistry(session);
        var result = Json(Call(tools.Dispatch, "add_collision_form", new { around = "head" }));
        var form = Assert.Single(session.Doc.Colliders);
        var m = BodyMeasurements.Measure(session.Avatar.Mesh);
        var widest = m.Head.MaxBy(s => s.WidthCm)!;
        _output.WriteLine($"head form at {form.Position}, {form.Size.X * 100:F1} cm across; widest head section {widest.WidthCm:F1} x {widest.DepthCm:F1} cm at {widest.Centre}");
        Assert.Equal(CollisionShape.Sphere, form.Shape);
        Assert.True(Vector3.Distance(form.Position, widest.Centre) < 0.001f);
        Assert.True(form.Position.Y * 100 > m.NeckHeightCm && form.Position.Y * 100 < m.HeadTopCm, "the form is at head height");
        Assert.True(form.Size.X * 100 > MathF.Max(widest.WidthCm, widest.DepthCm), "the form is a little larger than the head");
        Assert.True(form.Size.X * 100 < MathF.Max(widest.WidthCm, widest.DepthCm) + 6, "but only a little");
        Assert.Equal("sphere", result.GetProperty("form").GetProperty("shape").GetString());
        Assert.Throws<ArgumentException>(() => Call(tools.Dispatch, "add_collision_form", new { around = "elbow" }));
    }

    [Fact]
    public void ClothSimulatedByTheAgentDrapesOverASphereForm()
    {
        var session = new GarmentSession();
        var tools = new McpToolRegistry(session);
        // A 40 cm square held level 1.1 m up, well to the side of the mannequin, over a 20 cm sphere.
        var piece = new PatternPiece { Name = "Sheet" };
        piece.Points.Add(new PatternPoint(0, 0));
        piece.Points.Add(new PatternPoint(40, 0));
        piece.Points.Add(new PatternPoint(40, 40));
        piece.Points.Add(new PatternPoint(0, 40));
        piece.Placement = new Placement { Position = new Vector3(1.2f, 1.1f, 0), Rotation = new Vector3(-90, 0, 0) };
        var garment = new Garment { Name = "Sheet", ParticleDistance = 2f };
        garment.Pieces.Add(piece);
        session.Doc.Garments.Add(garment);
        session.Workspace.SetActiveGarment(garment.Id);
        var mesh = session.Workspace.MeshFor(garment).Pieces[0];
        var start = Mesher.CurrentPositions(piece, mesh);
        var centre = start.Aggregate(Vector3.Zero, (a, b) => a + b) / start.Length;
        var sphere = centre - new Vector3(0, 0.15f, 0);

        Call(tools.Dispatch, "add_collision_form", new { shape = "sphere", position = new[] { sphere.X, sphere.Y, sphere.Z }, diameterCm = 20 });
        Call(tools.Dispatch, "simulate", new { garmentId = garment.Id, frames = 150, useGpu = false, selfCollision = false });

        var draped = Mesher.CurrentPositions(piece, session.Workspace.MeshFor(garment).Pieces[0]);
        float closest = draped.Min(p => Vector3.Distance(p, sphere));
        float top = draped.Max(p => p.Y);
        _output.WriteLine($"closest cloth {closest * 100:F2} cm from the sphere's centre (radius 10 cm); highest cloth at {top:F3} m, sphere top at {sphere.Y + 0.1f:F3} m");
        Assert.True(closest >= 0.0999f, $"cloth ended inside the form: {closest * 100:F2} cm from its centre");
        Assert.True(top > sphere.Y + 0.09f, "the cloth rests on the form instead of falling past it");
    }
}
