using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.IO;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;

namespace Seamstress.Mcp;

/// <summary>A named copy of the whole project kept by <c>snapshot</c>.</summary>
public sealed record ProjectSnapshot(string Name, Document Document, DateTime SavedAt, string? Note, string? SavedTo);

public sealed partial class GarmentSession
{
    /// <summary>Named copies of the project kept by the <c>snapshot</c> tool for this session (in memory only).</summary>
    public Dictionary<string, ProjectSnapshot> Snapshots { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// <c>snapshot</c>: keep named copies of the project to come back to, and compare two of them (or one with the project
/// as it is now): how far each garment's cloth moved and which seams are open in each.
/// </summary>
public static class SnapshotTools
{
    public const int MaxSnapshots = 30;
    public const string Current = "current";

    public static JsonObject Definition() => new()
    {
        ["name"] = "snapshot",
        ["description"] = "Keep named copies of the whole project (patterns, seams, arrangement, drapes, fabrics) to try something and come "
            + "back. action save keeps the project as it is now under name (optionally also written to a project file at path); "
            + "restore puts a kept copy back (one undoable step; keepCurrentAs first keeps the project as it is); list shows them; "
            + "delete forgets one; compare measures two copies against each other, or one against the project as it is now (other "
            + "\"current\", the default): per garment the mean and largest movement of the cloth (mm), the piece that moved most, "
            + "pieces meshed differently, and the open seams in each; with render it also writes the two side by side. Snapshots "
            + "live in memory for this session only (save to path to keep one). The avatar loaded is not part of a snapshot.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = P("string", "save, restore, list, delete or compare."),
                ["name"] = P("string", "The snapshot's name (save, restore, delete, compare)."),
                ["note"] = P("string", "save: a few words on what this state is (\"before tucking the shirt\")."),
                ["path"] = P("string", "save: also write the copy to this project file (.garment.json); the open project's own file is left alone."),
                ["overwrite"] = P("boolean", "save: replace a snapshot of the same name (default true)."),
                ["keepCurrentAs"] = P("string", "restore: first keep the project as it is now under this name."),
                ["other"] = P("string", "compare: the snapshot to compare name with, or \"current\" for the project as it is now (default)."),
                ["render"] = P("boolean", "compare: also write a picture of the two side by side (default false)."),
                ["outputPath"] = P("string", "compare with render: the PNG to write (default: in the temp folder)."),
                ["view"] = P("string", "compare with render: a named view (front, back, side, quarter, ...; default front)."),
                ["yaw"] = P("number", "compare with render: degrees round the figure instead of view (0 = front)."),
                ["height"] = P("integer", "compare with render: height in pixels of each panel (default 640)."),
                ["showAvatar"] = P("boolean", "compare with render: draw the body (default true)."),
            },
            ["required"] = new JsonArray("action"),
        },
    };

    private static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };

    public static object Run(GarmentSession session, JsonElement args)
    {
        string action = (Str(args, "action") ?? throw new ArgumentException("Missing required string 'action' (save, restore, list, delete or compare)."))
            .Trim().ToLowerInvariant();
        return action switch
        {
            "save" => Save(session, RequireName(args), Str(args, "note"), Str(args, "path"), Bool(args, "overwrite") ?? true),
            "restore" => Restore(session, RequireName(args), Str(args, "keepCurrentAs")),
            "list" => List(session),
            "delete" => Delete(session, RequireName(args)),
            "compare" => Compare(session, RequireName(args), Str(args, "other") ?? Current, args),
            _ => throw new ArgumentException($"Unknown action '{action}'. Use save, restore, list, delete or compare."),
        };
    }

    /// <summary>True when the call can change the project (only restore does).</summary>
    public static bool Changes(JsonElement args) => string.Equals(Str(args, "action")?.Trim(), "restore", StringComparison.OrdinalIgnoreCase);

    private static string RequireName(JsonElement args)
    {
        string? name = Str(args, "name")?.Trim();
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("Give the snapshot a 'name'.");
        return name;
    }

    public static object Save(GarmentSession session, string name, string? note, string? path, bool overwrite)
    {
        if (string.Equals(name, Current, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"'{Current}' stands for the project as it is now; choose another name.");
        bool replacing = session.Snapshots.ContainsKey(name);
        if (replacing && !overwrite)
            throw new ArgumentException($"There is already a snapshot '{name}' (pass overwrite true to replace it).");
        if (!replacing && session.Snapshots.Count >= MaxSnapshots)
            throw new InvalidOperationException($"{MaxSnapshots} snapshots are kept at most: delete one first ({string.Join(", ", session.Snapshots.Keys)}).");
        var copy = session.Doc.Clone();
        string? savedTo = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            savedTo = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(savedTo)!);
            GarmentFile.Save(copy, savedTo);
        }
        var snapshot = new ProjectSnapshot(name, copy, DateTime.Now, note, savedTo);
        session.Snapshots[name] = snapshot;
        return new
        {
            ok = true,
            saved = Describe(snapshot),
            replaced = replacing,
            snapshots = session.Snapshots.Count,
        };
    }

    public static object Restore(GarmentSession session, string name, string? keepCurrentAs)
    {
        var snapshot = Find(session, name);
        object? kept = null;
        if (!string.IsNullOrWhiteSpace(keepCurrentAs))
            kept = Save(session, keepCurrentAs.Trim(), $"kept before restoring '{snapshot.Name}'", null, true);
        // A copy goes back, so the snapshot itself stays as it was and can be restored again.
        var content = snapshot.Document.Clone();
        // In the window the step is the tool call's own ("Agent: snapshot", translated); this name is only seen headless.
        session.Workspace.History.Execute($"Restore snapshot {snapshot.Name}", doc =>
        {
            doc.Garments = content.Garments;
            doc.Materials = content.Materials;
            doc.Simulation = content.Simulation;
            doc.References = content.References;
            doc.Colliders = content.Colliders;
        });
        return new
        {
            ok = true,
            restored = Describe(snapshot),
            keptCurrent = kept,
            undo = "One undo step (Undo in the app takes it back).",
            note = "The avatar is left as it is; the project's name and file stay the same.",
        };
    }

    private static object List(GarmentSession session) => new
    {
        count = session.Snapshots.Count,
        snapshots = session.Snapshots.Values.OrderBy(s => s.SavedAt).Select(Describe),
    };

    private static object Delete(GarmentSession session, string name)
    {
        var snapshot = Find(session, name);
        session.Snapshots.Remove(snapshot.Name);
        return new { ok = true, deleted = snapshot.Name, left = session.Snapshots.Keys.ToList() };
    }

    private static ProjectSnapshot Find(GarmentSession session, string name)
        => session.Snapshots.TryGetValue(name, out var s) ? s
            : throw new ArgumentException(session.Snapshots.Count == 0
                ? $"No snapshot '{name}': none are kept yet (snapshot with action save first)."
                : $"No snapshot '{name}'. Kept: {string.Join(", ", session.Snapshots.Keys)}.");

    private static object Describe(ProjectSnapshot s)
    {
        var pieces = s.Document.Garments.SelectMany(g => g.Pieces).ToList();
        return new
        {
            name = s.Name,
            note = s.Note,
            savedAt = s.SavedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            garments = s.Document.Garments.Select(g => g.Name).ToList(),
            pieces = pieces.Count,
            drapedPieces = pieces.Count(p => p.Drape != null),
            seams = s.Document.Garments.Sum(g => g.Seams.Count),
            savedTo = s.SavedTo,
        };
    }

    // ---- Compare --------------------------------------------------------------------------------------------------

    public sealed record PieceMove(string Piece, string PieceId, int Vertices, float MeanMm, float MaxMm, bool Remeshed);

    public sealed record GarmentMove(string Garment, string GarmentId, string Status, int Vertices, float MeanMm, float MaxMm,
        PieceMove? MostMoved, List<string> Remeshed, List<string> OnlyInA, List<string> OnlyInB,
        List<SeamIssue> OpenA, List<SeamIssue> OpenB);

    /// <summary>How the cloth of each garment differs between two documents, piece by piece where they are meshed alike.</summary>
    public static List<GarmentMove> Differences(Document a, Func<Garment, GarmentMesh> meshA, Document b, Func<Garment, GarmentMesh> meshB)
    {
        var result = new List<GarmentMove>();
        var ids = a.Garments.Select(g => g.Id).Concat(b.Garments.Select(g => g.Id)).Distinct();
        foreach (string id in ids)
        {
            var ga = a.FindGarment(id);
            var gb = b.FindGarment(id);
            var openA = ga == null ? new List<SeamIssue>() : SeamReport.OpenSeams(a, meshA, ga);
            var openB = gb == null ? new List<SeamIssue>() : SeamReport.OpenSeams(b, meshB, gb);
            if (ga == null || gb == null)
            {
                var g = (ga ?? gb)!;
                result.Add(new GarmentMove(g.Name, g.Id, ga == null ? "only_in_other" : "only_in_snapshot", 0, 0, 0, null, new(),
                    ga?.Pieces.Select(p => p.Name).ToList() ?? new(), gb?.Pieces.Select(p => p.Name).ToList() ?? new(), openA, openB));
                continue;
            }
            var ma = meshA(ga);
            var mb = meshB(gb);
            var moves = new List<PieceMove>();
            var remeshed = new List<string>();
            double sum = 0;
            int count = 0;
            float max = 0;
            foreach (var pa in ga.Pieces)
            {
                var pb = gb.FindPiece(pa.Id);
                var xa = ma.Find(pa.Id);
                var xb = pb == null ? null : mb.Find(pb.Id);
                if (pb == null || xa == null || xb == null)
                    continue;
                if (xa.Points.Length != xb.Points.Length)
                {
                    remeshed.Add(pa.Name);
                    continue;
                }
                var va = Mesher.CurrentPositions(pa, xa);
                var vb = Mesher.CurrentPositions(pb, xb);
                double ps = 0;
                float pm = 0;
                for (int i = 0; i < va.Length; i++)
                {
                    float d = Vector3.Distance(va[i], vb[i]) * 1000f;
                    ps += d;
                    pm = MathF.Max(pm, d);
                }
                sum += ps;
                count += va.Length;
                max = MathF.Max(max, pm);
                moves.Add(new PieceMove(pa.Name, pa.Id, va.Length, va.Length > 0 ? MathF.Round((float)(ps / va.Length), 1) : 0, MathF.Round(pm, 1), false));
            }
            var onlyA = ga.Pieces.Where(p => gb.FindPiece(p.Id) == null).Select(p => p.Name).ToList();
            var onlyB = gb.Pieces.Where(p => ga.FindPiece(p.Id) == null).Select(p => p.Name).ToList();
            float mean = count > 0 ? MathF.Round((float)(sum / count), 1) : 0;
            string status = count == 0 && remeshed.Count == 0 && onlyA.Count == 0 && onlyB.Count == 0 ? "empty"
                : max < 0.05f && remeshed.Count == 0 && onlyA.Count == 0 && onlyB.Count == 0 ? "unchanged" : "changed";
            result.Add(new GarmentMove(ga.Name, ga.Id, status, count, mean, MathF.Round(max, 1), moves.MaxBy(m => m.MaxMm), remeshed,
                onlyA, onlyB, openA, openB));
        }
        return result;
    }

    private static object Compare(GarmentSession session, string name, string other, JsonElement args)
    {
        var a = Find(session, name);
        // Each side is meshed by a workspace of its own, as the app would mesh it, so a snapshot's drapes are read on
        // the mesh they were made for.
        var wa = new Workspace(a.Document.Clone());
        Document docB;
        Func<Garment, GarmentMesh> meshB;
        string otherName;
        if (string.Equals(other, Current, StringComparison.OrdinalIgnoreCase))
        {
            docB = session.Doc;
            meshB = session.Workspace.MeshFor;
            otherName = Current;
        }
        else
        {
            var b = Find(session, other);
            var wb = new Workspace(b.Document.Clone());
            docB = wb.Document;
            meshB = wb.MeshFor;
            otherName = b.Name;
        }
        var diffs = Differences(wa.Document, wa.MeshFor, docB, meshB);

        string? picture = null;
        if (Bool(args, "render") == true)
            picture = RenderSideBySide(session, wa.Document, wa.MeshFor, docB, meshB, name, otherName, args);

        static object Open(SeamIssue s) => new { kind = s.Kind, id = s.Id, pieceA = s.PieceA, edgeA = s.EdgeA, pieceB = s.PieceB, edgeB = s.EdgeB, gapMm = s.GapMm };
        var changed = diffs.Where(d => d.Status != "unchanged" && d.Status != "empty").ToList();
        return new
        {
            a = name,
            b = otherName,
            summary = changed.Count == 0
                ? "The cloth is the same in both."
                : string.Join("; ", changed.Select(d => d.Status switch
                {
                    "only_in_snapshot" => $"{d.Garment} only in {name}",
                    "only_in_other" => $"{d.Garment} only in {otherName}",
                    _ => $"{d.Garment} moved {d.MeanMm:0.#} mm on average (up to {d.MaxMm:0.#} mm), open seams {d.OpenA.Count} -> {d.OpenB.Count}",
                })),
            garments = diffs.Select(d => new
            {
                garment = d.Garment,
                garmentId = d.GarmentId,
                status = d.Status,
                comparedVertices = d.Vertices,
                meanMoveMm = d.MeanMm,
                maxMoveMm = d.MaxMm,
                mostMoved = d.MostMoved is { } m ? new { piece = m.Piece, pieceId = m.PieceId, meanMm = m.MeanMm, maxMm = m.MaxMm } : null,
                remeshedPieces = d.Remeshed.Count > 0 ? d.Remeshed : null,
                piecesOnlyInA = d.OnlyInA.Count > 0 && d.Status == "changed" ? d.OnlyInA : null,
                piecesOnlyInB = d.OnlyInB.Count > 0 && d.Status == "changed" ? d.OnlyInB : null,
                openSeams = new { a = d.OpenA.Select(Open), b = d.OpenB.Select(Open) },
            }),
            picture,
            note = "a is the first snapshot, b the other (or the project as it is now). Movement compares the cloth vertex by vertex where "
                + "a piece is meshed alike in both (remeshedPieces were changed in between and cannot be compared). Open seams are "
                + "those more than 5 mm apart.",
        };
    }

    private static string RenderSideBySide(GarmentSession session, Document a, Func<Garment, GarmentMesh> meshA, Document b,
        Func<Garment, GarmentMesh> meshB, string nameA, string nameB, JsonElement args)
    {
        var view = Float(args, "yaw") is { } yaw
            ? new PreviewView("custom", yaw, 4f)
            : PreviewRenderer.Named.TryGetValue(Str(args, "view") ?? "front", out var named) ? named
            : throw new ArgumentException($"Unknown view '{Str(args, "view")}'. Use: {string.Join(", ", PreviewRenderer.Named.Keys)}.");
        int height = Math.Clamp(Int(args, "height") ?? 640, 128, 2048);
        int width = Math.Max(64, height * 3 / 4);
        bool body = Bool(args, "showAvatar") ?? true;
        string output = Str(args, "outputPath") is { Length: > 0 } path
            ? Path.GetFullPath(path)
            : Path.Combine(Path.GetTempPath(), "seamstress", $"snapshot_{Safe(nameA)}_vs_{Safe(nameB)}.png");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string ta = Path.Combine(Path.GetTempPath(), $"seamstress_snap_{Guid.NewGuid():N}_a.png");
        string tb = Path.Combine(Path.GetTempPath(), $"seamstress_snap_{Guid.NewGuid():N}_b.png");
        try
        {
            var avatar = session.ActiveAvatar?.Mesh;
            PreviewRenderer.Render(a, meshA, avatar, ta, width, height, new[] { view }, null, null, body);
            PreviewRenderer.Render(b, meshB, avatar, tb, width, height, new[] { view }, null, null, body);
            var ia = RgbaImage.Load(ta);
            var ib = RgbaImage.Load(tb);
            int gap = 8;
            int w = ia.Width + gap + ib.Width, h = Math.Max(ia.Height, ib.Height);
            var rgba = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                rgba[4 * i] = rgba[4 * i + 1] = rgba[4 * i + 2] = 40;
                rgba[4 * i + 3] = 255;
            }
            void Blit(RgbaImage img, int x0)
            {
                for (int y = 0; y < img.Height; y++)
                    Buffer.BlockCopy(img.Rgba, y * img.Width * 4, rgba, (y * w + x0) * 4, img.Width * 4);
            }
            Blit(ia, 0);
            Blit(ib, ia.Width + gap);
            PngWriter.WriteRgba(output, w, h, rgba);
            return output;
        }
        finally
        {
            foreach (string t in new[] { ta, tb })
                try { File.Delete(t); } catch (IOException) { }
        }
    }

    private static string Safe(string name) => string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private static string? Str(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool? Bool(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
    private static int? Int(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
    private static float? Float(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : null;
}
