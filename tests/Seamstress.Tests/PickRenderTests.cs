using System.Numerics;
using System.Text.Json;
using Seamstress.Core.Geometry;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>pick_render: what is under a pixel of a render_preview image, on the same pixel grid.</summary>
public class PickRenderTests
{
    private static (GarmentSession Session, Func<string, string, JsonElement> Call) DrapedSkirt()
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
        return (session, Call);
    }

    [Fact]
    public void TheProbesPixelsAreTheRendersPixels()
    {
        var (session, _) = DrapedSkirt();
        string dir = Path.Combine(Path.GetTempPath(), $"pick-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var (views, w, h) in new[] { ("front,quarter_right", 240, 200), ("quarter", 151, 233), ("back", 300, 500) })
            {
                // render_preview's own renderer, without the darker cut edges (they are drawn over the backdrop too, a
                // pixel past the cloth, and along pieces seen edge-on that cover no pixel).
                string png = Path.Combine(dir, $"render-{w}.png");
                var viewList = views.Split(',').Select(v => PreviewRenderer.Named[v]).ToList();
                session.RenderDrapePreviewPng(png, w, h, viewList, null, null, showBody: false, outlines: false);
                var image = RgbaImage.Load(png);
                Assert.Equal((w, h), (image.Width, image.Height));
                var probe = SceneProbe.Build(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar?.Mesh, w, h, viewList, null, null, showBody: false);

                // The background colour is the corner's; cloth is anything else.
                bool Cloth(int x, int y)
                {
                    int i = 4 * (y * w + x);
                    return image.Rgba[i] != image.Rgba[0] || image.Rgba[i + 1] != image.Rgba[1] || image.Rgba[i + 2] != image.Rgba[2];
                }
                int agree = 0, probeHits = 0, hitOnly = 0, clothOnly = 0, interior = 0;
                int pMinX = w, pMaxX = -1, rMinX = w, rMaxX = -1, pMinY = h, pMaxY = -1, rMinY = h, rMaxY = -1;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        bool hit = probe.Item[y * w + x] >= 0, cloth = Cloth(x, y);
                        if (hit == cloth) agree++;
                        else if (hit) hitOnly++; else clothOnly++;
                        if (hit != cloth && x > 0 && y > 0 && x < w - 1 && y < h - 1)
                        {
                            bool same = true;
                            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) same &= (probe.Item[(y + dy) * w + x + dx] >= 0) == hit;
                            if (same) interior++;
                        }
                        if (hit) { probeHits++; pMinX = Math.Min(pMinX, x); pMaxX = Math.Max(pMaxX, x); pMinY = Math.Min(pMinY, y); pMaxY = Math.Max(pMaxY, y); }
                        if (cloth) { rMinX = Math.Min(rMinX, x); rMaxX = Math.Max(rMaxX, x); rMinY = Math.Min(rMinY, y); rMaxY = Math.Max(rMaxY, y); }
                    }
                Assert.True(probeHits > 200, $"{views}: {probeHits} cloth pixels");
                // Only pixels on the outline, part cloth and part background in the render, may disagree.
                Assert.True(agree >= w * h * 0.99, $"{views}: {agree} of {w * h} agree; hit only {hitOnly}, cloth only {clothOnly}, interior {interior}; bbox p {pMinX}-{pMaxX},{pMinY}-{pMaxY} r {rMinX}-{rMaxX},{rMinY}-{rMaxY}");
                Assert.Equal(0, interior);
                Assert.InRange(pMinX - rMinX, 0, 1);
                Assert.InRange(rMaxX - pMaxX, 0, 1);
                Assert.InRange(pMinY - rMinY, 0, 1);
                Assert.InRange(rMaxY - pMaxY, 0, 1);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void PickingAPixelGivesThePieceItsPatternPlaceAndThePoint()
    {
        var (session, call) = DrapedSkirt();
        const int W = 400, H = 400;
        var probe = SceneProbe.Build(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar?.Mesh, W, H,
            new[] { PreviewRenderer.Named["front"] }, null, null);
        var cam = probe.Cameras[0];
        // A vertex of a piece in plain sight, away from its edges.
        var (piece, mesh, vertex, pixel) = probe.Pieces.SelectMany((p, k) => Enumerable.Range(p.Mesh.BoundaryCount, p.Mesh.Points.Length - p.Mesh.BoundaryCount)
                .Select(v => (p, k, v, s: cam.ToImage(p.Positions[v]))))
            .Where(c => c.s.X >= 0 && c.s.Y >= 0 && c.s.X < W && c.s.Y < H && probe.Item[(int)c.s.Y * W + (int)c.s.X] == c.k)
            .Select(c => (c.p.Piece, c.p.Mesh, c.v, c.s))
            .First();

        string dir = Path.Combine(Path.GetTempPath(), $"pick-{Guid.NewGuid():N}");
        string png = Path.Combine(dir, "picked.png");
        try
        {
            var result = call("pick_render", $"{{\"views\":\"front\",\"width\":{W},\"height\":{H},\"pngPath\":{JsonSerializer.Serialize(png)},"
                + $"\"points\":[[{pixel.X:0.###},{pixel.Y:0.###}],[0,0],[{W + 5},10]]}}");
            Assert.True(File.Exists(png));
            var points = result.GetProperty("points");
            var hit = points[0];
            Assert.Equal("garment", hit.GetProperty("hit").GetString());
            Assert.Equal(piece.Id, hit.GetProperty("pieceId").GetString());
            Assert.Equal(piece.Name, hit.GetProperty("piece").GetString());
            Assert.Equal("front", hit.GetProperty("view").GetString());
            var pattern = hit.GetProperty("patternCm");
            Assert.True(Vector2.Distance(new Vector2(pattern[0].GetSingle(), pattern[1].GetSingle()), mesh.Points[vertex]) < 3f, hit.ToString());
            var pos = hit.GetProperty("position");
            var drape = Mesher.CurrentPositions(piece, mesh)[vertex];
            Assert.True(Vector3.Distance(new Vector3(pos[0].GetSingle(), pos[1].GetSingle(), pos[2].GetSingle()), drape) < 0.03f, hit.ToString());
            var edge = hit.GetProperty("nearestEdge");
            Assert.InRange(edge.GetProperty("index").GetInt32(), 0, mesh.EdgeChains.Length - 1);
            Assert.True(edge.GetProperty("distanceCm").GetSingle() > 0);
            Assert.Equal("nothing", points[1].GetProperty("hit").GetString());
            Assert.Equal("outside", points[2].GetProperty("hit").GetString());
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void PickRenderIsALookingTool()
    {
        Assert.False(UndoableTools.Changes("pick_render"));
        Assert.False(UndoableTools.Changes("compare_fit_by_region"));
        Assert.True(UndoableTools.Changes("project_texture"));
    }
}
