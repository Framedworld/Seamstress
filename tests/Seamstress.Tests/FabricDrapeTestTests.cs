using System.Text.Json;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>The virtual drape tester: soft cloth hangs in more folds and a lower coefficient than stiff cloth.</summary>
public class FabricDrapeTestTests
{
    [Fact]
    public void SilkDrapesMoreThanDenimAndTheProjectIsLeftAlone()
    {
        var session = new GarmentSession();
        var tools = new McpToolRegistry(session);
        Assert.Contains(tools.GetToolDefinitions(), t => t!["name"]!.GetValue<string>() == "fabric_drape_test");
        JsonElement Call(string name, string json)
        {
            using var args = JsonDocument.Parse(json);
            return JsonSerializer.SerializeToElement(tools.Dispatch(name, args.RootElement));
        }
        Call("add_template_garment", "{\"template\":\"Skirt\"}");
        var piece = session.Doc.Garments[0].Pieces[0];
        int garments = session.Doc.Garments.Count;
        string dir = Path.Combine(Path.GetTempPath(), $"drape-{Guid.NewGuid():N}");
        try
        {
            var report = Call("fabric_drape_test", "{\"fabrics\":[{\"preset\":\"Silk\"},{\"preset\":\"Denim\"},{\"copyFromPieceId\":\"" + piece.Id + "\",\"name\":\"skirt\"}],"
                + "\"maxFrames\":300,\"useGpu\":false,\"imagePath\":" + JsonSerializer.Serialize(Path.Combine(dir, "drape.png")) + "}");
            var results = report.GetProperty("results").EnumerateArray().ToList();
            Assert.Equal(3, results.Count);
            float silk = results[0].GetProperty("drapeCoefficient").GetSingle();
            float denim = results[1].GetProperty("drapeCoefficient").GetSingle();
            // At the garment's default 2 cm spacing the presets land near real cloth: silk soft, denim with body.
            Assert.InRange(silk, 0.05f, 0.4f);
            Assert.InRange(denim, 0.4f, 0.95f);
            Assert.Equal(2f, results[0].GetProperty("particleDistanceCm").GetSingle(), 0.001f);
            Assert.True(results[0].GetProperty("hemDropCm").GetProperty("mean").GetSingle() > results[1].GetProperty("hemDropCm").GetProperty("mean").GetSingle());
            Assert.True(results[0].GetProperty("folds").GetInt32() >= 3, results[0].ToString());
            Assert.Equal("skirt", results[2].GetProperty("fabric").GetString());
            Assert.All(results, r => Assert.True(File.Exists(r.GetProperty("imagePath").GetString())));
            // The test ran in a project of its own.
            Assert.Equal(garments, session.Doc.Garments.Count);
            Assert.Null(piece.Drape);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}
