using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;

namespace Seamstress.Mcp;

/// <summary>
/// fabric_drape_test: a virtual Cusick drape test. A circle of the fabric is clamped on a round pedestal in a project of
/// its own (the user's project is not touched) and left to hang; the drape coefficient, the number of folds and how far
/// the hem drops say how the fabric behaves before it goes into a garment. See docs/MCP.md.
/// </summary>
public static class DrapeTestTools
{
    private const float DiscHeight = 1.0f;          // metres above the floor: nothing reaches the ground
    private const float ColumnHeight = 0.5f;
    private const float DefaultSpacing = 2f;      // a garment's own default particle distance

    public static JsonObject Definition() => new()
    {
        ["name"] = "fabric_drape_test",
        ["description"] = "Test how a fabric drapes before using it, like a Cusick drape tester: a circle of it (fabricRadiusCm, default 15) is clamped flat on a round pedestal (pedestalRadiusCm, default 9; the clamp is the pinned centre disc, a capsule column below it) with no avatar, in a throwaway project that leaves yours alone, and hangs until it settles. Reports the drape coefficient DC = (shadow area - pedestal disc) / (fabric circle - pedestal disc) as seen from above (1 = stays flat, 0 = hangs straight down), the number of folds (lobes round the hem), the hem drop and the fold depth. Reference ranges for real cloth: about 0.2 to 0.4 soft jersey and silk, 0.5 to 0.7 cotton shirting, 0.7 to 0.9 denim and canvas (the simulation drapes softer on finer meshes, as garments do, so it tests at the garment's spacing: 2 cm unless copied from a piece or given). Give one fabric (preset, set_fabric fields, or copyFromPieceId) or a list in fabrics to compare several in one call. imagePath writes a PNG per fabric from above and the side.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = FabricFields(new JsonObject
            {
                ["fabrics"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "object", ["properties"] = FabricFields(new JsonObject { ["name"] = P("string", "A label for this fabric in the report.") }) },
                    ["description"] = "Several fabrics to test and compare, each with the same fields as a single one (preset, copyFromPieceId, density, stretch, ...).",
                },
                ["fabricRadiusCm"] = P("number", "Radius of the fabric circle (default 15, the standard 30 cm specimen)."),
                ["pedestalRadiusCm"] = P("number", "Radius of the pedestal disc it is clamped on (default 9, the standard 18 cm disc)."),
                ["particleDistanceCm"] = P("number", "Mesh spacing of the test circle in cm (default: the copied piece's own, else 2, the garment default). The simulated drape depends on it as garments do (finer drapes softer), so test at the spacing the garment uses."),
                ["maxFrames"] = P("integer", "Most frames to let it hang (default 360, 6 s); it stops earlier once still."),
                ["useGpu"] = P("boolean", "Simulate on the GPU when there is one (default true)."),
                ["imagePath"] = P("string", "Write a PNG of each draped circle from above and the side here (a fabric's name is added before .png when testing several)."),
            }),
        },
    };

    private static JsonObject FabricFields(JsonObject properties)
    {
        properties["preset"] = P("string", "Fabric preset: Cotton, Silk, Jersey Knit, Denim, Leather, Wool or Chiffon.");
        properties["copyFromPieceId"] = P("string", "Test the fabric of this piece of the open project.");
        foreach (var (key, what) in new[]
        {
            ("density", "Weight in g/m2."), ("stretch", "0-100."), ("shear", "0-100."), ("bend", "0-100: resistance to folding."),
            ("damping", "0-100."), ("friction", "0-100."), ("thickness", "Collision thickness in mm."),
        })
            properties[key] = P("number", what);
        return properties;
    }

    public static object Run(GarmentSession session, JsonElement args)
    {
        float radius = Math.Clamp(ToolArgs.Float(args, "fabricRadiusCm") ?? 15f, 5f, 60f);
        float pedestal = Math.Clamp(ToolArgs.Float(args, "pedestalRadiusCm") ?? 9f, 2f, radius - 1f);
        float? spacing = ToolArgs.Float(args, "particleDistanceCm") is { } given ? Math.Clamp(given, 0.4f, 4f) : null;
        int maxFrames = Math.Clamp(ToolArgs.Int(args, "maxFrames") ?? 360, 30, 3000);
        bool useGpu = ToolArgs.Bool(args, "useGpu") ?? true;
        string? imagePath = ToolArgs.Str(args, "imagePath");

        var specs = new List<(string Name, FabricPhysics Fabric, float? Spacing)>();
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("fabrics", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var item in list.EnumerateArray())
                specs.Add(Fabric(session, item, ++i));
        }
        if (specs.Count == 0)
            specs.Add(Fabric(session, args, 1));
        if (specs.Count > 8)
            throw new ArgumentException("Test at most 8 fabrics in one call.");

        var results = new List<object>();
        foreach (var (name, fabric, own) in specs)
        {
            string? png = imagePath == null ? null
                : specs.Count == 1 ? imagePath
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(imagePath)) ?? ".",
                    $"{Path.GetFileNameWithoutExtension(imagePath)}-{Safe(name)}{(Path.HasExtension(imagePath) ? Path.GetExtension(imagePath) : ".png")}");
            results.Add(Test(name, fabric, radius, pedestal, spacing ?? own ?? DefaultSpacing, maxFrames, useGpu, png));
        }
        return new
        {
            ok = true,
            fabricRadiusCm = radius,
            pedestalRadiusCm = pedestal,
            setup = "Circle clamped on the pinned centre disc (a flat round top), capsule column below; no avatar; a throwaway project.",
            reference = "Drape coefficient of real cloth: about 0.2-0.4 soft jersey/silk, 0.5-0.7 cotton shirting, 0.7-0.9 denim/canvas. The simulation drapes softer on finer meshes, as garments do: compare fabrics at the spacing your garment uses.",
            results,
        };
    }

    private static (string Name, FabricPhysics Fabric, float? Spacing) Fabric(GarmentSession session, JsonElement spec, int index)
    {
        FabricPhysics fabric;
        float? spacing = null;
        string? name = ToolArgs.Str(spec, "name");
        if (ToolArgs.Str(spec, "copyFromPieceId") is { Length: > 0 } pieceId)
        {
            var piece = session.Doc.FindPiece(pieceId) ?? throw new ArgumentException($"Piece '{pieceId}' not found.");
            fabric = piece.Physics.Clone();
            name ??= $"{piece.Name} ({fabric.Preset})";
            spacing = session.Doc.GarmentOfPiece(piece.Id)?.EffectiveParticleDistance(piece);
        }
        else if (ToolArgs.Str(spec, "preset") is { Length: > 0 } preset)
        {
            if (!FabricPhysics.Presets.Any(p => p.Preset.Equals(preset, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"No fabric preset '{preset}'. Presets: {string.Join(", ", FabricPhysics.Presets.Select(p => p.Preset))}.");
            fabric = FabricPhysics.FromPreset(preset);
        }
        else
        {
            fabric = FabricPhysics.FromPreset("Cotton");
        }
        bool custom = false;
        void Set(string key, Action<float> apply)
        {
            if (ToolArgs.Float(spec, key) is { } v && float.IsFinite(v))
            {
                apply(v);
                custom = true;
            }
        }
        Set("density", v => fabric.Density = Math.Clamp(v, 5, 5000));
        Set("stretch", v => fabric.Stretch = Math.Clamp(v, 0, 100));
        Set("shear", v => fabric.Shear = Math.Clamp(v, 0, 100));
        Set("bend", v => fabric.Bend = Math.Clamp(v, 0, 100));
        Set("damping", v => fabric.Damping = Math.Clamp(v, 0, 100));
        Set("friction", v => fabric.Friction = Math.Clamp(v, 0, 100));
        Set("thickness", v => fabric.Thickness = Math.Clamp(v, 0.1f, 50));
        // Elastic is how a piece is made up, not the cloth: the test is of the cloth alone.
        fabric.ShrinkWeft = fabric.ShrinkWarp = 1;
        if (custom)
            fabric.Preset = "Custom";
        return (name ?? (custom ? $"Fabric {index}" : fabric.Preset), fabric, spacing);
    }

    private static object Test(string name, FabricPhysics fabric, float radius, float pedestal, float spacing, int maxFrames, bool useGpu, string? png)
    {
        // A project of its own: one garment, one circle lying flat at the top of the pedestal.
        var ws = new Workspace();
        var doc = ws.Document;
        var piece = new PatternPiece { Name = "Drape test", Physics = fabric.Clone(), ParticleDistance = spacing };
        int sides = Math.Max(48, (int)MathF.Ceiling(2 * MathF.PI * radius / spacing));
        for (int i = 0; i < sides; i++)
        {
            float a = 2 * MathF.PI * i / sides;
            piece.Points.Add(new PatternPoint(radius * MathF.Cos(a), radius * MathF.Sin(a)));
        }
        // The rim of the clamp as an internal line, so the mesh has vertices all round it and the clamped disc is round.
        int rim = Math.Max(24, (int)MathF.Ceiling(2 * MathF.PI * pedestal / spacing));
        PatternFolds.AddLine(piece, Enumerable.Range(0, rim + 1)
            .Select(i => new PatternPoint(pedestal * MathF.Cos(2 * MathF.PI * i / rim), pedestal * MathF.Sin(2 * MathF.PI * i / rim))).ToList());
        piece.Placement = new Placement { Position = new Vector3(0, DiscHeight, 0), Rotation = new Vector3(-90, 0, 0) };
        var garment = new Garment { Name = "Drape test" };
        garment.Pieces.Add(piece);
        doc.Garments.Add(garment);

        var garmentMesh = ws.MeshFor(garment);
        var mesh = garmentMesh.Find(piece.Id)!;
        var flat = Mesher.Arrange(piece, mesh);
        var centre = flat.Select((p, i) => (p, i)).OrderBy(x => mesh.Points[x.i].LengthSquared()).First().p;
        // The clamp: every vertex on the pedestal's disc holds still.
        piece.Pins = Enumerable.Range(0, mesh.VertexCount).Where(i => mesh.Points[i].Length() <= pedestal + 0.01f).ToHashSet();
        piece.PinKey = mesh.Key;
        var column = new CollisionForm
        {
            Name = "Pedestal",
            Shape = CollisionShape.Capsule,
            Position = centre - new Vector3(0, 0.004f + ColumnHeight / 2, 0),
            Size = new Vector3(2 * pedestal / 100f, ColumnHeight, 2 * pedestal / 100f),
            Friction = 60,
        };

        var settings = doc.Simulation.Clone();
        settings.SelfCollision = true;
        bool previous = ClothAcceleration.Enabled;
        ClothAcceleration.Enabled = useGpu;
        var watch = Stopwatch.StartNew();
        int frames = 0;
        bool settled = false;
        string backend;
        try
        {
            using var solver = ClothSolver.Create(new[] { garmentMesh }, Array.Empty<GarmentMesh>(), null, settings, new[] { column });
            backend = solver.BackendName;
            while (frames < maxFrames)
            {
                solver.Step();
                frames++;
                if (frames >= 90 && frames % 15 == 0 && solver.PeakSpeed < 0.01f)
                {
                    settled = true;
                    break;
                }
            }
            piece.Drape = solver.ExtractDrape(solver.Pieces[0]);
            piece.DrapeKey = mesh.Key;
        }
        finally
        {
            ClothAcceleration.Enabled = previous;
        }
        watch.Stop();

        var positions = Mesher.CurrentPositions(piece, mesh);
        var measure = Measure(mesh, positions, centre, radius, pedestal, Outline.Area(piece));
        string? written = null;
        if (png != null)
        {
            string full = Path.GetFullPath(png);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            PreviewRenderer.Render(doc, ws.MeshFor, null, full, 960, 480,
                new[] { new PreviewView("top", 0, 89), PreviewRenderer.Named["side"] }, centre - new Vector3(0, radius * 0.004f, 0), radius * 0.028f, false, true);
            written = full;
        }
        return new
        {
            fabric = name,
            preset = fabric.Preset,
            physics = new { fabric.Density, fabric.Stretch, fabric.Shear, fabric.Bend, fabric.Damping, fabric.Friction, fabric.Thickness },
            particleDistanceCm = spacing,
            drapeCoefficient = MathF.Round(measure.Coefficient, 3),
            reads = Reads(measure.Coefficient),
            folds = measure.Folds,
            hemDropCm = new { mean = MathF.Round(measure.DropMean, 2), max = MathF.Round(measure.DropMax, 2), overhangCm = MathF.Round(radius - pedestal, 2) },
            foldDepthCm = MathF.Round(measure.FoldDepth, 2),
            hemRadiusCm = new { min = MathF.Round(measure.RadiusMin, 2), max = MathF.Round(measure.RadiusMax, 2) },
            shadowAreaCm2 = MathF.Round(measure.Shadow, 1),
            settled,
            frames,
            backend,
            elapsedMs = Math.Round(watch.Elapsed.TotalMilliseconds),
            imagePath = written,
        };
    }

    private static string Reads(float dc) => dc switch
    {
        < 0.4f => "soft and fluid (jersey, silk range)",
        < 0.5f => "soft to medium",
        < 0.7f => "medium body (cotton shirting range)",
        < 0.9f => "stiff (denim, canvas range)",
        _ => "very stiff: it barely drapes",
    };

    private readonly record struct DrapeMeasure(float Coefficient, int Folds, float DropMean, float DropMax, float FoldDepth, float RadiusMin, float RadiusMax, float Shadow);

    /// <summary>
    /// The drape coefficient from the shadow seen from above (rasterised at 1 mm), and the folds from the hem's radius
    /// round the pedestal: the lobes of its profile, counted with some hysteresis so ripples are not folds.
    /// </summary>
    private static DrapeMeasure Measure(PieceMesh mesh, Vector3[] positions, Vector3 centre, float radius, float pedestal, float fabricArea)
    {
        // Shadow area, in cm².
        const float cell = 0.1f;
        float extent = radius + 1;
        int size = (int)MathF.Ceiling(2 * extent / cell);
        var covered = new bool[size * size];
        Vector2 Plan(Vector3 p) => new((p.X - centre.X) * 100, (p.Z - centre.Z) * 100);
        for (int t = 0; t < mesh.Triangles.Length; t += 3)
        {
            var a = Plan(positions[mesh.Triangles[t]]);
            var b = Plan(positions[mesh.Triangles[t + 1]]);
            var c = Plan(positions[mesh.Triangles[t + 2]]);
            float area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            if (MathF.Abs(area) < 1e-8f)
                continue;
            int x0 = Math.Max(0, (int)((MathF.Min(a.X, MathF.Min(b.X, c.X)) + extent) / cell));
            int x1 = Math.Min(size - 1, (int)((MathF.Max(a.X, MathF.Max(b.X, c.X)) + extent) / cell));
            int y0 = Math.Max(0, (int)((MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) + extent) / cell));
            int y1 = Math.Min(size - 1, (int)((MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) + extent) / cell));
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    var p = new Vector2((x + 0.5f) * cell - extent, (y + 0.5f) * cell - extent);
                    float w0 = ((b.X - p.X) * (c.Y - p.Y) - (b.Y - p.Y) * (c.X - p.X)) / area;
                    float w1 = ((c.X - p.X) * (a.Y - p.Y) - (c.Y - p.Y) * (a.X - p.X)) / area;
                    if (w0 >= 0 && w1 >= 0 && w0 + w1 <= 1)
                        covered[y * size + x] = true;
                }
            }
        }
        float shadow = covered.Count(v => v) * cell * cell;
        float disc = MathF.PI * pedestal * pedestal;
        if (fabricArea <= disc)
            fabricArea = MathF.PI * radius * radius;
        float coefficient = Math.Clamp((shadow - disc) / (fabricArea - disc), 0, 1.05f);

        // The hem: the outline's vertices, by angle round the pedestal.
        var hem = mesh.EdgeChains.SelectMany(c => c).Distinct().ToList();
        const int bins = 72;
        var reach = new float[bins];
        Array.Fill(reach, float.NaN);
        float dropSum = 0, dropMax = 0;
        foreach (int i in hem)
        {
            var p = Plan(positions[i]);
            float r = p.Length();
            int bin = ((int)MathF.Floor((MathF.Atan2(p.Y, p.X) + MathF.PI) / (2 * MathF.PI) * bins) % bins + bins) % bins;
            if (float.IsNaN(reach[bin]) || r > reach[bin])
                reach[bin] = r;
            float drop = (centre.Y - positions[i].Y) * 100;
            dropSum += drop;
            dropMax = MathF.Max(dropMax, drop);
        }
        FillGaps(reach);
        var smooth = new float[bins];
        for (int i = 0; i < bins; i++)
            smooth[i] = (reach[(i - 1 + bins) % bins] + 2 * reach[i] + reach[(i + 1) % bins]) / 4;
        float min = smooth.Min(), max = smooth.Max();
        return new DrapeMeasure(coefficient, CountLobes(smooth), hem.Count > 0 ? dropSum / hem.Count : 0, dropMax, max - min, min, max, shadow);
    }

    private static void FillGaps(float[] values)
    {
        int n = values.Length;
        if (values.All(float.IsNaN))
        {
            Array.Fill(values, 0);
            return;
        }
        for (int i = 0; i < n; i++)
        {
            if (!float.IsNaN(values[i]))
                continue;
            int back = 1, ahead = 1;
            while (float.IsNaN(values[(i - back + n) % n])) back++;
            while (float.IsNaN(values[(i + ahead) % n])) ahead++;
            float a = values[(i - back + n) % n], b = values[(i + ahead) % n];
            values[i] = a + (b - a) * back / (back + ahead);
        }
    }

    /// <summary>
    /// Lobes of a closed profile: its peaks that stand out from the valleys either side of them (their prominence) by at
    /// least a fifth of the profile's whole range and 1.5 mm, so ripples on a fold are not counted as folds.
    /// </summary>
    private static int CountLobes(float[] profile)
    {
        int n = profile.Length;
        float min = profile.Min(), max = profile.Max();
        if (max - min < 0.3f)
            return 0;   // a level hem: no folds to count
        float needed = MathF.Max(0.15f, 0.2f * (max - min));
        int lobes = 0;
        for (int i = 0; i < n; i++)
        {
            float v = profile[i];
            if (!(v >= profile[(i - 1 + n) % n] && v > profile[(i + 1) % n]))
                continue;
            float Valley(int step)
            {
                float low = v;
                for (int k = 1; k < n; k++)
                {
                    float w = profile[((i + step * k) % n + n) % n];
                    if (w > v)
                        break;
                    low = MathF.Min(low, w);
                }
                return low;
            }
            if (v - MathF.Max(Valley(-1), Valley(1)) >= needed)
                lobes++;
        }
        return lobes;
    }

    private static string Safe(string name) => new(name.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray());

    private static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };
}
