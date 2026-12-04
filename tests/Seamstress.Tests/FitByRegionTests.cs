using System.Text.Json;
using Seamstress.Core.IO;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>compare_fit_by_region: the outfit's silhouette against a reference's, band by band, in centimetres.</summary>
public class FitByRegionTests
{
    [Fact]
    public void ARenderMatchesItselfAndAWiderReferenceSaysTooNarrow()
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

        string dir = Path.Combine(Path.GetTempPath(), $"fit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // The reference: the outfit's own render, cut out (a transparent background, as concept art often has).
            string render = Path.Combine(dir, "render.png");
            Call("render_preview", $"{{\"pngPath\":{JsonSerializer.Serialize(render)},\"views\":\"front\",\"width\":300,\"height\":600}}");
            var cut = RgbaImage.Load(render);
            for (int i = 0; i < cut.Width * cut.Height; i++)
                if (cut.Rgba[4 * i] == cut.Rgba[0] && cut.Rgba[4 * i + 1] == cut.Rgba[1] && cut.Rgba[4 * i + 2] == cut.Rgba[2])
                    cut.Rgba[4 * i + 3] = 0;
            string self = Path.Combine(dir, "self.png");
            PngWriter.WriteRgba(self, cut.Width, cut.Height, cut.Rgba);
            var same = Call("compare_fit_by_region", $"{{\"referencePath\":{JsonSerializer.Serialize(self)},\"height\":600}}");
            Assert.True(same.GetProperty("ok").GetBoolean(), same.ToString());
            Assert.True(File.Exists(same.GetProperty("overlayPath").GetString()));
            Assert.InRange(same.GetProperty("figureHeightCm").GetSingle(), 120f, 220f);
            int compared = 0;
            foreach (var band in same.GetProperty("bands").EnumerateArray())
            {
                if (band.GetProperty("renderMinusReferenceCm").ValueKind != JsonValueKind.Object)
                    continue;
                compared++;
                var d = band.GetProperty("renderMinusReferenceCm");
                Assert.InRange(d.GetProperty("left").GetSingle(), -1.6f, 1.6f);
                Assert.InRange(d.GetProperty("right").GetSingle(), -1.6f, 1.6f);
            }
            Assert.True(compared >= 15, $"{compared} bands compared");
            Assert.Empty(same.GetProperty("hints").EnumerateArray());
            var hem = same.GetProperty("hems").EnumerateArray().Single();
            Assert.InRange(hem.GetProperty("hemAtPercent").GetSingle(), 30f, 95f);

            // The same picture stretched 25% wider about its middle: the render is too narrow on both sides.
            var image = RgbaImage.Load(self);
            var wide = new byte[image.Rgba.Length];
            float cx = image.Width / 2f;
            for (int y = 0; y < image.Height; y++)
                for (int x = 0; x < image.Width; x++)
                {
                    int sx = Math.Clamp((int)MathF.Floor((x + 0.5f - cx) / 1.25f + cx), 0, image.Width - 1);
                    Array.Copy(image.Rgba, 4 * (y * image.Width + sx), wide, 4 * (y * image.Width + x), 4);
                }
            string widePath = Path.Combine(dir, "wide.png");
            PngWriter.WriteRgba(widePath, image.Width, image.Height, wide);
            var report = Call("compare_fit_by_region", $"{{\"referencePath\":{JsonSerializer.Serialize(widePath)},\"height\":600}}");
            var widths = report.GetProperty("bands").EnumerateArray()
                .Where(b => b.GetProperty("renderMinusReferenceCm").ValueKind == JsonValueKind.Object)
                .Select(b => b.GetProperty("renderMinusReferenceCm").GetProperty("width").GetSingle()).ToList();
            Assert.True(widths.Count(v => v < -2f) >= widths.Count * 0.7, string.Join(", ", widths));
            var hints = report.GetProperty("hints").EnumerateArray().Select(h => h.GetString()!).ToList();
            Assert.NotEmpty(hints);
            Assert.Contains(hints, h => h.Contains("too narrow") && h.Contains("avatar's right"));
            Assert.Contains(hints, h => h.Contains("too narrow") && h.Contains("avatar's left"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RowEdgesIgnoreSpecksAndTakeTheOutermostFigure()
    {
        const int w = 20;
        var mask = new bool[w * 3];
        for (int y = 0; y < 3; y++)
        {
            mask[y * w + 1] = true;                          // a one-pixel speck
            for (int x = 4; x <= 7; x++) mask[y * w + x] = true;
            for (int x = 12; x <= 15; x++) mask[y * w + x] = true;
        }
        var e = FitTools.RowEdges(mask, w, 3, 1, 1)!;
        Assert.Equal(4, e.Left);
        Assert.Equal(15, e.Right);
    }
}
