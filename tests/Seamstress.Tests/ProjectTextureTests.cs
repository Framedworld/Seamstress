using System.Text.Json;
using Seamstress.Core.IO;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>project_texture: a picture projected onto the drape and baked into a texture per piece.</summary>
public class ProjectTextureTests
{
    [Theory]
    [InlineData("camera")]
    [InlineData("figure")]
    public void APictureProjectedFromTheFrontLandsOnTheClothWhereItShows(string align)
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

        string dir = Path.Combine(Path.GetTempPath(), $"project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // The reference: the outfit from the front, its figure painted green on the image's left and blue on its right.
            const int W = 300, H = 600;
            string render = Path.Combine(dir, "render.png");
            Call("render_preview", $"{{\"pngPath\":{JsonSerializer.Serialize(render)},\"views\":\"front\",\"width\":{W},\"height\":{H}}}");
            var image = RgbaImage.Load(render);
            var probe = SceneProbe.Build(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar?.Mesh, W, H, new[] { PreviewRenderer.Named["front"] }, null, null);
            var cloth = Enumerable.Range(0, W * H).Where(i => probe.Item[i] >= 0).ToList();
            float mid = (float)cloth.Average(i => i % W);
            for (int i = 0; i < W * H; i++)
            {
                if (image.Rgba[4 * i] == image.Rgba[0] && image.Rgba[4 * i + 1] == image.Rgba[1] && image.Rgba[4 * i + 2] == image.Rgba[2])
                    continue;                                // the backdrop stays
                bool left = i % W < mid;
                image.Rgba[4 * i] = 40;
                image.Rgba[4 * i + 1] = left ? (byte)200 : (byte)60;
                image.Rgba[4 * i + 2] = left ? (byte)60 : (byte)220;
            }
            string reference = Path.Combine(dir, "painted.png");
            PngWriter.WriteRgba(reference, W, H, image.Rgba);

            var result = Call("project_texture", $"{{\"referencePath\":{JsonSerializer.Serialize(reference)},\"align\":\"{align}\",\"height\":{H},"
                + $"\"pxPerCm\":2,\"outputDir\":{JsonSerializer.Serialize(Path.Combine(dir, "tex"))}}}");
            Assert.True(result.GetProperty("ok").GetBoolean(), result.ToString());
            var textured = result.GetProperty("textured").EnumerateArray().ToList();
            Assert.NotEmpty(textured);
            foreach (var t in textured)
            {
                Assert.True(File.Exists(t.GetProperty("texturePath").GetString()));
                var piece = session.Doc.FindPiece(t.GetProperty("pieceId").GetString())!;
                var mat = session.Doc.FindMaterial(piece.MaterialId)!;
                Assert.True(mat.FitsTextureToPiece);
                Assert.Equal(t.GetProperty("texturePath").GetString(), mat.Texture);
            }
            Assert.Contains(textured, t => t.GetProperty("seenShare").GetSingle() > 0.3f);

            // Rendered again from the front, the cloth is green where the picture was green and blue where it was blue.
            string after = Path.Combine(dir, "after.png");
            Call("render_preview", $"{{\"pngPath\":{JsonSerializer.Serialize(after)},\"views\":\"front\",\"width\":{W},\"height\":{H}}}");
            var shown = RgbaImage.Load(after);
            int green = 0, blue = 0, leftCount = 0, rightCount = 0;
            foreach (int i in cloth)
            {
                int x = i % W;
                if (MathF.Abs(x - mid) < 6)
                    continue;                                // the boundary between the two colours
                byte r = shown.Rgba[4 * i], g = shown.Rgba[4 * i + 1], b = shown.Rgba[4 * i + 2];
                if (x < mid) { leftCount++; if (g > r && g > b) green++; }
                else { rightCount++; if (b > r && b > g) blue++; }
            }
            Assert.True(green >= leftCount * 0.85, $"{green} of {leftCount} green");
            Assert.True(blue >= rightCount * 0.85, $"{blue} of {rightCount} blue");

            // Projecting again replaces the textures in place rather than piling up materials.
            int materials = session.Doc.Materials.Count;
            Call("project_texture", $"{{\"referencePath\":{JsonSerializer.Serialize(reference)},\"align\":\"{align}\",\"height\":{H},"
                + $"\"pxPerCm\":2,\"unseen\":\"keep\",\"outputDir\":{JsonSerializer.Serialize(Path.Combine(dir, "tex"))}}}");
            Assert.Equal(materials, session.Doc.Materials.Count);
            Assert.All(skirt.Pieces.Where(p => p.MaterialId != null), p => Assert.NotNull(session.Doc.FindMaterial(p.MaterialId)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
