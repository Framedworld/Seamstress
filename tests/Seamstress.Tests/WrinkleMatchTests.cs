using System.Numerics;
using System.Text.Json;
using Seamstress.Core;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.IO;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;
using Seamstress.Mcp;

namespace Seamstress.Tests;

/// <summary>Reading wrinkles from a picture and laying them into a draped garment.</summary>
public class WrinkleMatchTests
{
    /// <summary>A grey figure on black with dark horizontal creases across it at the given rows.</summary>
    private static (RgbaImage Image, bool[] Mask) Figure(int w, int h, Func<int, int, bool> inFigure, IEnumerable<int> creaseRows)
    {
        var rgba = new byte[w * h * 4];
        var mask = new bool[w * h];
        var rows = creaseRows.ToHashSet();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                bool on = inFigure(x, y);
                mask[i] = on;
                // A crease: a soft dark valley a few pixels wide.
                float shade = 0;
                foreach (int r in rows)
                    shade = MathF.Max(shade, MathF.Exp(-(y - r) * (y - r) / 8f));
                byte v = on ? (byte)(150 - 90 * shade) : (byte)0;
                rgba[4 * i] = rgba[4 * i + 1] = rgba[4 * i + 2] = v;
                rgba[4 * i + 3] = 255;
            }
        return (new RgbaImage(w, h, rgba), mask);
    }

    [Fact]
    public void CreasesInAPictureAreFoundAsLinesAlongThem()
    {
        var (image, mask) = Figure(200, 400, (x, y) => x > 40 && x < 160 && y > 20 && y < 380, new[] { 120, 200, 280 });
        var found = WrinkleMatcher.Detect(image, mask, new WrinkleMatcher.Options(Sensitivity: 0.5f, FoldWidthShare: 0.008f));
        Assert.True(found.Count >= 3, $"found {found.Count}");
        foreach (int row in new[] { 120, 200, 280 })
        {
            // One of them runs along each crease: level, at its row, most of the way across.
            Assert.Contains(found, w => w.Valley && w.Pixels.All(p => MathF.Abs(p.Y - row) < 4)
                && w.Pixels.Max(p => p.X) - w.Pixels.Min(p => p.X) > 50);
        }
    }

    [Fact]
    public void FoldLinesAddedToADrapedPieceKeepItsShape()
    {
        var ws = new Workspace();
        var skirt = ws.AddTemplate("Skirt");
        var piece = skirt.Pieces[0];
        var mesh = ws.MeshFor(skirt).Find(piece.Id)!;
        var arranged = Mesher.Arrange(piece, mesh);
        piece.Drape = arranged.SelectMany(p => new[] { p.X, p.Y + 0.05f, p.Z }).ToArray();   // a "drape": arranged, lifted 5 cm
        piece.DrapeKey = mesh.Key;
        var lo = piece.Points.Select(p => p.Position).Aggregate(Vector2.Min);
        var hi = piece.Points.Select(p => p.Position).Aggregate(Vector2.Max);
        float midY = (lo.Y + hi.Y) / 2;
        var line = new[] { new PatternPoint(lo.X + 5, midY), new PatternPoint(hi.X - 5, midY) };

        var added = ws.AddFoldLinesKeepingShape(new[] { new Workspace.FoldLineSpec(piece.Id, line, 30, true, 0.5f, "wrinkle 1") }, "wrinkle");
        Assert.Single(added);
        var newMesh = ws.MeshFor(skirt).Find(piece.Id)!;
        Assert.NotEqual(mesh.Key, newMesh.Key);              // meshed again to follow the line
        Assert.Equal(newMesh.Key, piece.DrapeKey);           // and the drape carried over: still lifted 5 cm
        var now = Mesher.CurrentPositions(piece, newMesh);
        var flat = Mesher.Arrange(piece, newMesh);
        Assert.InRange(now.Zip(flat, (a, b) => a.Y - b.Y).Average(), 0.045f, 0.055f);

        // Running again replaces the earlier wrinkle lines, and the whole thing is one undo step.
        ws.AddFoldLinesKeepingShape(new[] { new Workspace.FoldLineSpec(piece.Id, line, 20, true, 0.5f, "wrinkle 1") }, "wrinkle");
        Assert.Single(piece.InternalLines);
        ws.History.Undo();
        Assert.Equal(30, ws.Document.FindPiece(piece.Id)!.InternalLines.Single().FoldAngle, 0.01f);
    }

    [Fact]
    public void AgentsCanMatchWrinklesFromAPicture()
    {
        var session = new GarmentSession();
        var tools = new McpToolRegistry(session);
        Assert.Contains(tools.GetToolDefinitions(), t => t!["name"]!.GetValue<string>() == "match_wrinkles");
        object Call(string name, string json)
        {
            using var args = JsonDocument.Parse(json);
            return tools.Dispatch(name, args.RootElement);
        }
        Call("add_template_garment", "{\"template\":\"Skirt\"}");
        Call("simulate", "{\"frames\":3,\"useGpu\":false}");
        var skirt = session.Doc.Garments[0];

        // The reference: the outfit's own silhouette from the front, with creases across the skirt.
        var scene = WrinkleMatcher.Rasterize(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar?.Mesh, 300, 600, PreviewRenderer.Named["front"]);
        var rows = Enumerable.Range(0, scene.Height).Where(y => Enumerable.Range(0, scene.Width).Any(x => scene.Piece[y * scene.Width + x] >= 0)).ToList();
        var creases = new[] { rows[rows.Count / 3], rows[rows.Count / 2], rows[2 * rows.Count / 3] };
        var mask = scene.Mask;
        var (image, _) = Figure(scene.Width, scene.Height, (x, y) => mask[y * scene.Width + x], creases);
        string dir = Path.Combine(Path.GetTempPath(), $"wrinkles-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string reference = Path.Combine(dir, "reference.png");
            PngWriter.WriteRgba(reference, image.Width, image.Height, image.Rgba);
            var report = JsonSerializer.SerializeToElement(Call("match_wrinkles",
                $"{{\"referencePath\":{JsonSerializer.Serialize(reference)},\"apply\":true,\"minLengthCm\":3,\"height\":600}}"));
            Assert.True(report.GetProperty("applied").GetInt32() > 0, report.ToString());
            Assert.True(File.Exists(report.GetProperty("overlayPath").GetString()));
            var lines = skirt.Pieces.SelectMany(p => p.InternalLines).Where(l => l.Name!.StartsWith("wrinkle", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(lines);
            Assert.All(lines, l => Assert.True(l.Valley && l.FoldAngle > 0));
            Assert.All(skirt.Pieces, p => Assert.NotNull(p.Drape));          // still draped
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TheFeelSaysHowMuchAndWhichWayARegionIsCreased()
    {
        // Level creases low down (the legs), none higher up.
        var (image, mask) = Figure(200, 400, (x, y) => x > 40 && x < 160 && y > 20 && y < 380, new[] { 260, 300, 340 });
        var found = WrinkleMatcher.Detect(image, mask, new WrinkleMatcher.Options(Sensitivity: 0.5f, FoldWidthShare: 0.008f));
        var feel = WrinkleMatcher.FeelByRegion(found, mask, 200, 400);
        var legs = feel.Single(f => f.Region == "legs");
        var chest = feel.Single(f => f.Region == "shoulders_chest");
        Assert.True(legs.Count >= 2 && legs.Density > 0);
        Assert.True(legs.Across > 0.8f, $"across {legs.Across}");
        Assert.Equal(0, chest.Density);
    }

    [Fact]
    public void PulledGarmentsCanMoveOthersOnlyNearThem()
    {
        var session = new GarmentSession();
        var tools = new McpToolRegistry(session);
        object Call(string name, string json)
        {
            using var args = JsonDocument.Parse(json);
            return tools.Dispatch(name, args.RootElement);
        }
        Call("add_template_garment", "{\"template\":\"Skirt\"}");
        Call("add_template_garment", "{\"template\":\"Skirt\"}");
        var (pulled, other) = (session.Doc.Garments[0], session.Doc.Garments[1]);
        // The other skirt a metre to the side, well away from the pulled one.
        foreach (var p in other.Pieces)
            p.Placement.Position += new Vector3(1f, 0, 0);
        Call("simulate", "{\"allGarments\":true,\"frames\":3,\"useGpu\":false,\"selfCollision\":false}");
        var before = (float[])other.Pieces[0].Drape!.Clone();
        var piece = pulled.Pieces[0];
        string drag = $"{{\"pieceId\":\"{piece.Id}\",\"x\":35,\"y\":25,\"radiusCm\":8,\"drag\":true,\"offsetCm\":[0,0,5],\"steps\":2,\"framesPerStep\":5,\"settleFrames\":0,\"withGarments\":\"{other.Id}\"";

        Call("pull_cloth", drag + ",\"looseCm\":10}");
        Assert.Equal(before, other.Pieces[0].Drape);                            // held still: nowhere near the pulled skirt
        Assert.Empty(other.Pieces[0].Pins);                                     // and its own pins put back

        Call("pull_cloth", drag + "}");
        Assert.NotEqual(before, other.Pieces[0].Drape);                         // without looseCm it moves (it falls)
    }
}
