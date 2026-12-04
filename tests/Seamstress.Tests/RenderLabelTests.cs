using System.Text.Json;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>render_preview's labels: piece names and seams drawn on the render, and nothing changes without them.</summary>
public class RenderLabelTests
{
    [Fact]
    public void LabelsNameThePiecesAndDrawTheSeamsOnlyWhenAskedFor()
    {
        var session = new GarmentSession();
        var tools = new McpToolRegistry(session);
        JsonElement Call(string name, string json)
        {
            using var args = JsonDocument.Parse(json);
            return JsonSerializer.SerializeToElement(tools.Dispatch(name, args.RootElement));
        }
        Call("add_template_garment", "{\"template\":\"Skirt\"}");
        Call("simulate", "{\"frames\":3,\"useGpu\":false}");
        var skirt = session.Doc.Garments[0];
        Assert.NotEmpty(skirt.Seams);

        string dir = Path.Combine(Path.GetTempPath(), $"labels-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string Render(string file, string extra)
            {
                string path = Path.Combine(dir, file);
                var r = Call("render_preview", $"{{\"pngPath\":{JsonSerializer.Serialize(path)},\"views\":\"front,back\",\"width\":480,\"height\":360{extra}}}");
                Assert.True(r.GetProperty("ok").GetBoolean());
                return path;
            }
            string plain = Render("plain.png", "");
            string off = Render("off.png", ",\"labels\":false");
            Assert.Equal(File.ReadAllBytes(plain), File.ReadAllBytes(off));           // the default output is unchanged

            string labelledPath = Path.Combine(dir, "labelled.png");
            var result = Call("render_preview", $"{{\"pngPath\":{JsonSerializer.Serialize(labelledPath)},\"views\":\"front,back\",\"width\":480,\"height\":360,\"labels\":true}}");
            Assert.NotEqual(File.ReadAllBytes(plain), File.ReadAllBytes(labelledPath));
            var labels = result.GetProperty("labels");
            var names = labels.GetProperty("pieces").EnumerateArray().Select(p => p.GetProperty("piece").GetString()).ToList();
            Assert.NotEmpty(names);
            Assert.All(names, n => Assert.Contains(skirt.Pieces, p => p.Name == n));
            Assert.Contains(labels.GetProperty("pieces").EnumerateArray(), p => p.GetProperty("view").GetString() == "back");
            var seams = labels.GetProperty("seams").EnumerateArray().ToList();
            Assert.NotEmpty(seams);
            Assert.All(seams, s => Assert.StartsWith("#", s.GetProperty("colour").GetString()));

            // The name is written where the result says.
            var plainImage = RgbaImage.Load(plain);
            var labelled = RgbaImage.Load(labelledPath);
            var first = labels.GetProperty("pieces")[0].GetProperty("at");
            int cx = first[0].GetInt32(), cy = first[1].GetInt32();
            int changed = 0;
            for (int y = Math.Max(0, cy - 6); y < Math.Min(360, cy + 6); y++)
                for (int x = Math.Max(0, cx - 20); x < Math.Min(480, cx + 20); x++)
                    if (plainImage.Rgba[4 * (y * 480 + x)] != labelled.Rgba[4 * (y * 480 + x)])
                        changed++;
            Assert.True(changed > 10, $"{changed} pixels changed round the label");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TheFontWritesEveryCharacterAPieceNameNeeds()
    {
        var draw = new ImageDraw(200, 20, new byte[200 * 20 * 4]);
        draw.Text("Sleeve L-2 (back)", 1, 1, 1, (255, 255, 255), outline: false);
        Assert.Contains(draw.Rgba, b => b == 255);
        Assert.Equal(17 * 6 - 1, ImageDraw.TextWidth("Sleeve L-2 (back)", 1));
    }
}
