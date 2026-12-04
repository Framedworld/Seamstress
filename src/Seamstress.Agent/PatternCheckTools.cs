using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Editing;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;

namespace Seamstress.Mcp;

/// <summary>
/// <c>check_pattern</c>: a quick look over the pattern and how it is sewn and arranged, before simulating: seams whose
/// edges differ in length, seams that will twist, edges sewn twice or to themselves, pieces sewn to nothing, edges left
/// open, pieces arranged inside out or inside the body, seams that have far to go, and surface stitches off their host.
/// No simulation; changes nothing.
/// </summary>
public static class PatternCheckTools
{
    public const string BrokenSeam = "broken_seam";
    public const string SelfSewn = "edge_sewn_to_itself";
    public const string DuplicateSeam = "duplicate_seam";
    public const string SewnTwice = "edge_sewn_twice";
    public const string LengthMismatch = "length_mismatch";
    public const string Twisted = "seam_twisted";
    public const string UnsewnPiece = "piece_not_sewn";
    public const string OpenEdges = "open_edges";
    public const string FacingInward = "piece_facing_inward";
    public const string InBody = "piece_in_body";
    public const string BodyBetween = "body_between_seam";
    public const string FarApart = "seam_far_apart";
    public const string OpenSeam = "open_seam";
    public const string StitchOffHost = "stitch_off_host";
    public const string StitchLength = "stitch_length_mismatch";

    /// <summary>Edge names that are meant to stay open (a hem, a neckline, a cuff): listed as information only.</summary>
    private static readonly string[] OpeningWords =
    {
        "hem", "neck", "cuff", "opening", "waist", "armhole", "wrist", "ankle", "face", "placket", "fly", "front_edge",
        "centre_front", "center_front", "vent", "slit", "brim", "hole",
    };

    public static JsonObject Definition() => new()
    {
        ["name"] = "check_pattern",
        ["description"] = "Check the pattern, its seams and its 3D arrangement before simulating, in a moment (no simulation): sewn edges "
            + "whose lengths differ by more than mismatchPercent (the longer one gathers: fine for ease or gathers, so check the "
            + "intent), seams that will twist given where the pieces are arranged (as sew_edges works out the direction), edges sewn "
            + "more than once or to themselves, seams to missing pieces or edges, pieces sewn to nothing in a garment of several, "
            + "edges left open on each piece (named hem, neck, cuff, opening, waist and the like are listed as information only), "
            + "pieces arranged facing inward (inside out) or partly inside the body, seams whose edges are far apart in 3D or have "
            + "the body between them, seams already draped that are still open, and surface stitches whose line falls outside the "
            + "host piece. Ranked by severity, each with a suggested fix (a tool and its arguments where one fits). Changes nothing.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["garmentId"] = P("string", "Only this garment (default: every garment)."),
                ["mismatchPercent"] = P("number", "Length difference between two sewn edges, as a percentage of the longer, that is reported (default 3)."),
                ["farCm"] = P("number", "Distance in cm between two sewn edges, as arranged, that is reported as far apart (default 45)."),
                ["includeInfo"] = P("boolean", "List the information items too (open edges meant to be open) (default true)."),
                ["maxIssues"] = P("integer", "Most issues listed (default 60); counts cover all of them."),
            },
        },
    };

    private static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };

    public sealed class Options
    {
        public string? GarmentId { get; set; }
        public float MismatchPercent { get; set; } = 3f;
        public float FarCm { get; set; } = 45f;
    }

    public sealed record Issue(string Type, string Severity, float Score, string Garment, string GarmentId, string? Piece, string? PieceId,
        string? OtherPiece, string? SeamId, string Description, CritiqueFix Fix, Dictionary<string, object?> Details);

    public static object Check(GarmentSession session, JsonElement args)
    {
        var options = new Options
        {
            GarmentId = Str(args, "garmentId"),
            MismatchPercent = Math.Clamp(Float(args, "mismatchPercent") ?? 3f, 0.1f, 100f),
            FarCm = Math.Clamp(Float(args, "farCm") ?? 45f, 1f, 500f),
        };
        bool info = Bool(args, "includeInfo") ?? true;
        int max = Math.Clamp(Int(args, "maxIssues") ?? 60, 1, 1000);
        var all = Analyse(session.Doc, session.Workspace.MeshFor, session.ActiveAvatar, options);
        var shown = all.Where(i => info || i.Severity != "info").ToList();
        var counts = all.GroupBy(i => i.Type).ToDictionary(g => g.Key, g => g.Count());
        var problems = all.Where(i => i.Severity != "info").ToList();
        return new
        {
            ok = all.All(i => i.Severity is "minor" or "info"),
            summary = problems.Count == 0
                ? "No problems found in the pattern, its seams or its arrangement."
                : string.Join(", ", problems.GroupBy(i => i.Type).OrderByDescending(g => g.Max(i => i.Score))
                    .Select(g => $"{g.Count()} {g.Key.Replace('_', ' ')}")),
            counts,
            severities = all.GroupBy(i => i.Severity).ToDictionary(g => g.Key, g => g.Count()),
            listed = Math.Min(max, shown.Count),
            total = shown.Count,
            issues = shown.Take(max).Select((i, n) => new
            {
                rank = n + 1,
                type = i.Type,
                severity = i.Severity,
                garment = i.Garment,
                garmentId = i.GarmentId,
                piece = i.Piece,
                pieceId = i.PieceId,
                otherPiece = i.OtherPiece,
                seamId = i.SeamId,
                description = i.Description,
                details = i.Details.Count > 0 ? i.Details : null,
                fix = new { tool = i.Fix.Tool, args = i.Fix.Args, note = i.Fix.Note },
            }),
            note = "Severity: critical breaks the garment, major will spoil the drape, minor is worth a look, info is for your "
                + "own check (edges meant to stay open). Twists, distances and the body are judged from the pieces' current 3D "
                + "places (the drape where there is one, otherwise the arrangement). Edge numbers are 0-based (edge n starts at point n).",
        };
    }

    public static List<Issue> Analyse(Document doc, Func<Garment, GarmentMesh> meshFor, Avatar? avatar, Options? options = null)
    {
        options ??= new Options();
        var garments = options.GarmentId == null
            ? doc.Garments.ToList()
            : new List<Garment> { doc.FindGarment(options.GarmentId) ?? throw new ArgumentException($"Garment '{options.GarmentId}' not found.") };
        var issues = new List<Issue>();
        foreach (var g in garments)
        {
            if (g.Pieces.Count == 0)
                continue;
            var check = new GarmentCheck(doc, g, meshFor(g), avatar, options, issues);
            check.Run();
            // Seams already draped that have not closed.
            foreach (var open in SeamReport.OpenSeams(doc, meshFor, g, 5f).Where(o => o.Kind == "seam"))
            {
                var seam = g.Seams.FirstOrDefault(s => s.Id == open.Id);
                issues.Add(Make(OpenSeam, 55f + MathF.Min(open.GapMm, 60f) * 0.3f, g, g.FindPiece(seam?.A.PieceId), open.PieceB, open.Id,
                    $"The seam {open.PieceA} edge {open.EdgeA} to {open.PieceB} edge {open.EdgeB} is draped but still {open.GapMm:0.#} mm open. {open.Hint}",
                    open.Hint.Contains("reverse_seam") ? new CritiqueFix("reverse_seam", new() { ["seamId"] = open.Id }, "Then simulate again.")
                        : new CritiqueFix("simulate", new() { ["garmentId"] = g.Id }, "Simulate longer, or fix what blocks it (see the description)."),
                    new() { ["gapMm"] = open.GapMm }));
            }
        }
        issues.Sort((a, b) => b.Score.CompareTo(a.Score));
        return issues;
    }

    private sealed class GarmentCheck
    {
        private readonly Document _doc;
        private readonly Garment _g;
        private readonly GarmentMesh _mesh;
        private readonly Avatar? _avatar;
        private readonly Options _options;
        private readonly List<Issue> _issues;
        private readonly Dictionary<string, Vector3[]> _positions = new();
        private readonly Vector3 _axis;

        public GarmentCheck(Document doc, Garment g, GarmentMesh mesh, Avatar? avatar, Options options, List<Issue> issues)
        {
            _doc = doc;
            _g = g;
            _mesh = mesh;
            _avatar = avatar;
            _options = options;
            _issues = issues;
            var sum = Vector3.Zero;
            int n = 0;
            foreach (var other in doc.Garments)
                foreach (var p in other.Pieces)
                {
                    sum += p.Placement.Position;
                    n++;
                }
            _axis = n > 0 ? sum / n : Vector3.Zero;
        }

        private Vector3[]? Positions(PatternPiece piece)
        {
            if (_positions.TryGetValue(piece.Id, out var x))
                return x;
            var pm = _mesh.Find(piece.Id);
            if (pm == null)
                return null;
            return _positions[piece.Id] = Mesher.CurrentPositions(piece, pm);
        }

        private static bool Draped(PatternPiece piece, PieceMesh? pm)
            => pm != null && piece.Drape != null && piece.DrapeKey == pm.Key && piece.Drape.Length == pm.Points.Length * 3;

        public void Run()
        {
            var uses = new Dictionary<(string, int), List<Seam>>();
            var pairs = new HashSet<(string, int, string, int)>();
            foreach (var seam in _g.Seams)
            {
                var a = _g.FindPiece(seam.A.PieceId) ?? _doc.FindPiece(seam.A.PieceId);
                var b = _g.FindPiece(seam.B.PieceId) ?? _doc.FindPiece(seam.B.PieceId);
                if (a == null || b == null || seam.A.Edge < 0 || seam.B.Edge < 0 || seam.A.Edge >= a.EdgeCount || seam.B.Edge >= b.EdgeCount)
                {
                    string what = a == null || b == null ? "a piece that no longer exists" : "an edge the piece no longer has";
                    _issues.Add(Make(BrokenSeam, 95f, _g, a ?? b, b?.Name, seam.Id, $"A seam sews {what}: it does nothing and may confuse the simulation.",
                        new CritiqueFix("delete_seam", new() { ["seamId"] = seam.Id }, "Delete it, then sew the edges you meant."), new()));
                    continue;
                }
                if (seam.A.PieceId == seam.B.PieceId && seam.A.Edge == seam.B.Edge)
                {
                    _issues.Add(Make(SelfSewn, 92f, _g, a, a.Name, seam.Id, $"Edge {EdgeLabel(a, seam.A.Edge)} of {a.Name} is sewn to itself.",
                        new CritiqueFix("delete_seam", new() { ["seamId"] = seam.Id }, "Delete it and sew the edge to the one it should meet."), new()));
                    continue;
                }
                var key = Order(seam.A, seam.B);
                if (!pairs.Add(key))
                {
                    _issues.Add(Make(DuplicateSeam, 85f, _g, a, b.Name, seam.Id,
                        $"{a.Name} edge {EdgeLabel(a, seam.A.Edge)} and {b.Name} edge {EdgeLabel(b, seam.B.Edge)} are sewn together twice.",
                        new CritiqueFix("delete_seam", new() { ["seamId"] = seam.Id }, "Delete the second seam."), new()));
                    continue;
                }
                foreach (var r in new[] { seam.A, seam.B })
                {
                    if (!uses.TryGetValue((r.PieceId, r.Edge), out var list))
                        uses[(r.PieceId, r.Edge)] = list = new();
                    list.Add(seam);
                }
                CheckLengths(seam, a, b);
                CheckPlaces(seam, a, b);
            }

            foreach (var ((pieceId, edge), list) in uses.Where(u => u.Value.Count > 1))
            {
                var piece = _doc.FindPiece(pieceId)!;
                var others = list.Select(s => s.A.Matches(pieceId, edge) ? s.B : s.A)
                    .Select(r => $"{_doc.FindPiece(r.PieceId)?.Name} edge {r.Edge}").ToList();
                _issues.Add(Make(SewnTwice, 72f, _g, piece, null, list[^1].Id,
                    $"Edge {EdgeLabel(piece, edge)} of {piece.Name} is sewn {list.Count} times (to {string.Join(", ", others)}): it is pulled two "
                    + "ways at once. Sewing one edge to two only works where they lie one after the other along it; cut the edge in two "
                    + "(cut_piece, or a point on the edge) and sew each part once.",
                    new CritiqueFix("delete_seam", new() { ["seamId"] = list[^1].Id }, "Delete the seam that is not wanted."),
                    new() { ["seamIds"] = list.Select(s => s.Id).ToList() }));
            }

            var stitched = new HashSet<string>();
            foreach (var stitch in _g.SurfaceStitches)
            {
                stitched.Add(stitch.SourcePieceId);
                stitched.Add(stitch.TargetPieceId);
                CheckStitch(stitch);
            }

            var sewnPieces = _g.Seams.SelectMany(s => new[] { s.A.PieceId, s.B.PieceId }).ToHashSet();
            // Pieces of other garments sewn on to this one's pieces count as sewn.
            foreach (var other in _doc.Garments)
                foreach (var stitch in other.SurfaceStitches)
                {
                    stitched.Add(stitch.SourcePieceId);
                    stitched.Add(stitch.TargetPieceId);
                }
            bool several = _g.Pieces.Count > 1;
            foreach (var piece in _g.Pieces)
            {
                var pm = _mesh.Find(piece.Id);
                bool hard = Attachments.IsHardPart(piece, pm) || piece.Attachment != null;
                if (several && !hard && !sewnPieces.Contains(piece.Id) && !stitched.Contains(piece.Id))
                {
                    _issues.Add(Make(UnsewnPiece, 62f, _g, piece, null, null,
                        $"{piece.Name} is not sewn to anything in {_g.Name}: it will drape as a loose sheet (or fall away).",
                        new CritiqueFix("sew_named", new() { ["pieceAId"] = piece.Id }, "Sew it to the piece it belongs to (sew_named with the shared edge names, or sew_edges); delete it if it is left over."),
                        new()));
                }
                else
                {
                    CheckOpenEdges(piece, several, hard);
                }
                if (!hard)
                    CheckArrangement(piece, pm);
            }
        }

        private void CheckLengths(Seam seam, PatternPiece a, PatternPiece b)
        {
            float la = Outline.EdgeLength(a, seam.A.Edge);
            float lb = Outline.EdgeLength(b, seam.B.Edge);
            float longer = MathF.Max(la, lb);
            if (longer < 1e-3f)
                return;
            float pct = MathF.Abs(la - lb) / longer * 100f;
            if (pct <= _options.MismatchPercent)
                return;
            var (longPiece, longEdge, shortPiece, shortEdge) = la >= lb ? (a, seam.A.Edge, b, seam.B.Edge) : (b, seam.B.Edge, a, seam.A.Edge);
            string intent = pct >= 25f
                ? "That is gathering (a gathered skirt into a waistband, a puffed sleeve): keep it if meant, otherwise shorten the longer edge."
                : pct <= 8f
                    ? "That is ease (a sleeve cap into an armhole, a back shoulder into the front): fine if meant; elsewhere the longer edge ripples."
                    : "That is more than ease and less than gathers: the longer edge will ripple or pucker. Make the two match unless the fullness is wanted.";
            float score = pct >= 25f ? 30f : pct > 12f ? 48f : 22f + pct;
            _issues.Add(Make(LengthMismatch, score, _g, longPiece, shortPiece.Name, seam.Id,
                $"{longPiece.Name} edge {EdgeLabel(longPiece, longEdge)} is {MathF.Max(la, lb):0.#} cm and {shortPiece.Name} edge "
                + $"{EdgeLabel(shortPiece, shortEdge)} is {MathF.Min(la, lb):0.#} cm: {pct:0.#}% longer. {intent}",
                new CritiqueFix(null, null, $"Move a point of {longPiece.Name} edge {longEdge} (or of {shortPiece.Name} edge {shortEdge}) so they match; add_piece again with corrected points if easier."),
                new() { ["lengthsCm"] = new[] { MathF.Round(la, 2), MathF.Round(lb, 2) }, ["percent"] = MathF.Round(pct, 1) }));
        }

        private void CheckPlaces(Seam seam, PatternPiece a, PatternPiece b)
        {
            var pa = _mesh.Find(a.Id);
            var pb = _mesh.Find(b.Id);
            if (pa == null || pb == null || seam.A.Edge >= pa.EdgeChains.Length || seam.B.Edge >= pb.EdgeChains.Length)
                return;
            var ca = pa.EdgeChains[seam.A.Edge];
            var cb = pb.EdgeChains[seam.B.Edge];
            if (ca.Length < 2 || cb.Length < 2 || Positions(a) is not { } xa || Positions(b) is not { } xb)
                return;
            bool draped = Draped(a, pa) && Draped(b, pb);
            if (draped)
                return;             // the drape decides now: open seams are checked from it

            // Twists: as sew_edges chooses the direction, from where the two edges' ends are.
            Vector3 aS = xa[ca[0]], aE = xa[ca[^1]], bS = xb[cb[0]], bE = xb[cb[^1]];
            float natural = Vector3.Distance(aS, bE) + Vector3.Distance(aE, bS);
            float reversed = Vector3.Distance(aS, bS) + Vector3.Distance(aE, bE);
            float current = seam.Reversed ? reversed : natural;
            float other = seam.Reversed ? natural : reversed;
            if (!seam.Folded && other < current * 0.7f && current - other > 0.03f)
            {
                _issues.Add(Make(Twisted, 78f, _g, a, b.Name, seam.Id,
                    $"The seam {a.Name} edge {EdgeLabel(a, seam.A.Edge)} to {b.Name} edge {EdgeLabel(b, seam.B.Edge)} is sewn "
                    + $"{(seam.Reversed ? "start to start" : "start to end")}, but as the pieces are arranged the ends meet the other way "
                    + $"({other * 100f:0} cm of travel against {current * 100f:0} cm): it will twist.",
                    new CritiqueFix("reverse_seam", new() { ["seamId"] = seam.Id }, "Flip the seam's direction (or arrange the pieces so the edges face each other)."),
                    new() { ["travelCm"] = MathF.Round(current * 100f, 1), ["reversedTravelCm"] = MathF.Round(other * 100f, 1) }));
            }

            // Far apart, or the body between the two edges.
            int n = Math.Min(ca.Length, cb.Length);
            float worstBody = 0, sum = 0;
            var samples = new[] { 0, n / 2, n - 1 }.Distinct();
            for (int k = 0; k < n; k++)
                sum += Vector3.Distance(xa[ca[Index(ca.Length, n, k)]], xb[Partner(cb, n, k, seam.Reversed)]);
            float mean = sum / n;
            // A piece closed on itself (a sleeve's underarm seam) wraps round the limb inside it: that is how it is meant.
            if (_avatar != null && a.Id != b.Id)
            {
                foreach (int k in samples)
                {
                    var p = xa[ca[Index(ca.Length, n, k)]];
                    var q = xb[Partner(cb, n, k, seam.Reversed)];
                    for (int s = 1; s < 10; s++)
                    {
                        float d = _avatar.Sdf.Sample(Vector3.Lerp(p, q, s / 10f), out _);
                        if (d != float.MaxValue)
                            worstBody = MathF.Min(worstBody, d);
                    }
                }
            }
            if (worstBody < -0.04f)
            {
                _issues.Add(Make(BodyBetween, 50f + MathF.Min(-worstBody * 100f, 15f), _g, a, b.Name, seam.Id,
                    $"The body lies between {a.Name} edge {EdgeLabel(a, seam.A.Edge)} and {b.Name} edge {EdgeLabel(b, seam.B.Edge)} as "
                    + $"they are arranged (the straight line between them runs {-worstBody * 100f:0.#} cm deep through it): the seam will "
                    + "catch on the body or pull through it.",
                    new CritiqueFix("arrange_piece_3d", new() { ["pieceId"] = b.Id },
                        $"Arrange {b.Name} (or {a.Name}) so the two edges meet round the body rather than through it: beside each other, a little out from the skin."),
                    new() { ["depthCm"] = MathF.Round(-worstBody * 100f, 1), ["gapCm"] = MathF.Round(mean * 100f, 1) }));
            }
            else if (mean * 100f > _options.FarCm)
            {
                _issues.Add(Make(FarApart, 35f + MathF.Min(mean * 100f - _options.FarCm, 30f) * 0.5f, _g, a, b.Name, seam.Id,
                    $"{a.Name} edge {EdgeLabel(a, seam.A.Edge)} and {b.Name} edge {EdgeLabel(b, seam.B.Edge)} are {mean * 100f:0} cm apart "
                    + "as arranged: the seam has far to pull them, and the cloth may tangle or catch on its way.",
                    new CritiqueFix("arrange_piece_3d", new() { ["pieceId"] = b.Id }, $"Arrange {b.Name} nearer to {a.Name}, round the body where it is worn."),
                    new() { ["gapCm"] = MathF.Round(mean * 100f, 1) }));
            }
        }

        private static int Index(int length, int n, int k) => n == length ? k : (int)MathF.Round(k * (length - 1) / (float)Math.Max(1, n - 1));

        private static int Partner(int[] chain, int n, int k, bool reversed)
        {
            int i = Index(chain.Length, n, k);
            return chain[reversed ? i : chain.Length - 1 - i];
        }

        private void CheckStitch(SurfaceStitch stitch)
        {
            var source = _doc.FindPiece(stitch.SourcePieceId);
            var host = _doc.FindPiece(stitch.TargetPieceId);
            if (source == null || host == null || stitch.SourceEdge < 0 || stitch.SourceEdge >= source.EdgeCount)
            {
                _issues.Add(Make(BrokenSeam, 90f, _g, source ?? host, host?.Name, stitch.Id,
                    "A surface stitch refers to a piece or edge that no longer exists.",
                    new CritiqueFix(null, null, "Sew the patch on again with sew_surface_stitch (and remove the broken stitch in the app)."), new()));
                return;
            }
            var outline = Outline.Flatten(host);
            var holes = Outline.FlattenHoles(host);
            float worst = 0;
            Vector2 worstAt = stitch.TargetStart;
            for (int s = 0; s <= 10; s++)
            {
                var p = Vector2.Lerp(stitch.TargetStart, stitch.TargetEnd, s / 10f);
                bool inside = Outline.Contains(outline, p) && !holes.Any(h => Outline.Contains(h, p));
                if (inside)
                    continue;
                float d = Outline.DistanceToPolyline(p, outline, true);
                foreach (var h in holes)
                    d = MathF.Min(d, Outline.DistanceToPolyline(p, h, true));
                if (d > worst)
                {
                    worst = d;
                    worstAt = p;
                }
            }
            if (worst > 0.5f)
            {
                _issues.Add(Make(StitchOffHost, 74f, _g, source, host.Name, stitch.Id,
                    $"The line {source.Name} edge {EdgeLabel(source, stitch.SourceEdge)} is stitched along runs off {host.Name}: "
                    + $"({worstAt.X:0.#}, {worstAt.Y:0.#}) is {worst:0.#} cm outside it. That part of the edge has nothing to hold on to.",
                    new CritiqueFix("sew_surface_stitch", new()
                    {
                        ["sourcePieceId"] = source.Id,
                        ["sourceEdge"] = stitch.SourceEdge,
                        ["targetPieceId"] = host.Id,
                    }, $"Stitch it again along a line inside {host.Name} (locate_on_piece finds pattern points), and remove this one in the app."),
                    new() { ["outsideCm"] = MathF.Round(worst, 1), ["line"] = new[] { Round2(stitch.TargetStart), Round2(stitch.TargetEnd) } }));
            }
            float edge = Outline.EdgeLength(source, stitch.SourceEdge);
            float line = Vector2.Distance(stitch.TargetStart, stitch.TargetEnd);
            float longer = MathF.Max(edge, line);
            if (longer > 1e-3f && MathF.Abs(edge - line) / longer * 100f > MathF.Max(_options.MismatchPercent, 10f))
            {
                _issues.Add(Make(StitchLength, 24f, _g, source, host.Name, stitch.Id,
                    $"{source.Name} edge {EdgeLabel(source, stitch.SourceEdge)} is {edge:0.#} cm but the line it is stitched along on "
                    + $"{host.Name} is {line:0.#} cm: the patch will {(edge > line ? "pucker" : "stretch")}. Fine for a gathered or bellows patch.",
                    new CritiqueFix(null, null, "Make the line as long as the edge, or the edge as long as the line."),
                    new() { ["edgeCm"] = MathF.Round(edge, 1), ["lineCm"] = MathF.Round(line, 1) }));
            }
        }

        private void CheckOpenEdges(PatternPiece piece, bool several, bool hard)
        {
            if (hard)
                return;
            var sewn = new HashSet<int>();
            foreach (var g in _doc.Garments)
            {
                foreach (var s in g.Seams)
                {
                    if (s.A.PieceId == piece.Id) sewn.Add(s.A.Edge);
                    if (s.B.PieceId == piece.Id) sewn.Add(s.B.Edge);
                }
                foreach (var s in g.SurfaceStitches)
                    if (s.SourcePieceId == piece.Id)
                        sewn.Add(s.SourceEdge);
            }
            var open = Enumerable.Range(0, piece.EdgeCount).Where(e => !sewn.Contains(e)).ToList();
            if (open.Count == 0)
                return;
            var meant = open.Where(e => piece.InHole(e) || IsOpening(piece.PointAt(e).EdgeName)).ToList();
            var other = open.Except(meant).ToList();
            object Edges(IEnumerable<int> edges) => edges.Select(e => new
            {
                edge = e,
                name = piece.PointAt(e).EdgeName,
                lengthCm = MathF.Round(Outline.EdgeLength(piece, e), 1),
            }).ToList();
            if (meant.Count > 0)
            {
                _issues.Add(Make(OpenEdges, 1f, _g, piece, null, null,
                    $"{piece.Name}: {meant.Count} edge(s) left open that look meant to be ({string.Join(", ", meant.Select(e => EdgeLabel(piece, e)))}).",
                    new CritiqueFix(null, null, "Nothing to do if these are the openings (hem, neckline, cuffs)."),
                    new() { ["edges"] = Edges(meant) }) with { Severity = "info" });
            }
            if (other.Count > 0)
            {
                bool single = !several;
                _issues.Add(Make(OpenEdges, single ? 1f : 18f, _g, piece, null, null,
                    $"{piece.Name}: {other.Count} edge(s) not sewn to anything ({string.Join(", ", other.Select(e => EdgeLabel(piece, e)))}). "
                    + (single ? "A one-piece garment is open all round; nothing to do if that is meant." : "Check each is meant to be open; name the openings (hem, neck, cuff) to mark them."),
                    new CritiqueFix(single ? null : "sew_edges", single ? null : new() { ["pieceAId"] = piece.Id, ["edgeA"] = other[0] },
                        single ? "Nothing to do if meant." : "Sew the ones that should be closed."),
                    new() { ["edges"] = Edges(other) }) with { Severity = single ? "info" : "minor" });
            }
        }

        private static bool IsOpening(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;
            string n = name.ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
            return OpeningWords.Any(w => n.Contains(w));
        }

        private void CheckArrangement(PatternPiece piece, PieceMesh? pm)
        {
            if (pm == null || pm.Points.Length == 0 || Draped(piece, pm))
                return;          // the arrangement only matters before the piece is draped
            var x = Mesher.Arrange(piece, pm);
            var t = pm.Triangles;
            var normal = Vector3.Zero;
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                var a2 = pm.Points[t[k]];
                var b2 = pm.Points[t[k + 1]];
                var c2 = pm.Points[t[k + 2]];
                float flat = (b2.X - a2.X) * (c2.Y - a2.Y) - (b2.Y - a2.Y) * (c2.X - a2.X);
                // The front of the cloth: the side its counter-clockwise pattern is seen from.
                var n = Vector3.Cross(x[t[k + 1]] - x[t[k]], x[t[k + 2]] - x[t[k]]);
                normal += flat >= 0 ? n : -n;
            }
            var centre = x.Aggregate(Vector3.Zero, (s, p) => s + p) / x.Length;
            float total = 0;
            for (int k = 0; k + 2 < t.Length; k += 3)
                total += Vector3.Cross(x[t[k + 1]] - x[t[k]], x[t[k + 2]] - x[t[k]]).Length();
            // A piece wrapped right round (a tube) faces every way: no single direction to judge.
            if (total < 1e-8f || normal.Length() < 0.35f * total)
                return;
            normal = Vector3.Normalize(normal);

            float depth = 0;
            int inside = 0;
            Vector3 outward = Vector3.Zero;
            if (_avatar != null)
            {
                float dc = _avatar.Sdf.Sample(centre, out var grad);
                if (dc != float.MaxValue && float.IsFinite(grad.X) && grad.LengthSquared() > 1e-8f)
                    outward = Vector3.Normalize(grad);
                foreach (var p in x)
                {
                    float d = _avatar.Sdf.Sample(p, out _);
                    if (d != float.MaxValue && d < 0)
                    {
                        inside++;
                        depth = MathF.Max(depth, -d);
                    }
                }
            }
            if (outward == Vector3.Zero)
            {
                var away = centre - _axis;
                away.Y = 0;
                if (away.LengthSquared() > 1e-6f)
                    outward = Vector3.Normalize(away);
            }

            if (outward != Vector3.Zero && Vector3.Dot(normal, outward) < -0.5f)
            {
                var rot = piece.Placement.Rotation;
                _issues.Add(Make(FacingInward, 66f, _g, piece, null, null,
                    $"{piece.Name} is arranged facing the body (inside out): its seams will twist and its outer side will drape inwards.",
                    new CritiqueFix("arrange_piece_3d", new()
                    {
                        ["pieceId"] = piece.Id,
                        ["x"] = MathF.Round(piece.Placement.Position.X, 3),
                        ["y"] = MathF.Round(piece.Placement.Position.Y, 3),
                        ["z"] = MathF.Round(piece.Placement.Position.Z, 3),
                        ["rx"] = MathF.Round(rot.X, 1),
                        ["ry"] = MathF.Round(Wrap(rot.Y + 180f), 1),
                        ["rz"] = MathF.Round(rot.Z, 1),
                        ["curvature"] = MathF.Round(piece.Placement.Curvature, 1),
                    }, "Turn it round to face out (this mirrors it left to right: if it is the wrong one of a pair, use its partner's place instead). Then check the seams again."),
                    new() { ["facing"] = MathF.Round(Vector3.Dot(normal, outward), 2) }));
            }
            if (inside > 0 && depth > 0.005f)
            {
                var push = outward == Vector3.Zero ? Vector3.UnitZ : outward;
                var to = piece.Placement.Position + push * (depth + 0.03f);
                _issues.Add(Make(InBody, 60f + MathF.Min(depth * 100f, 20f), _g, piece, null, null,
                    $"{piece.Name} is arranged partly inside the body: {inside} of {x.Length} vertices, up to {depth * 100f:0.#} cm deep. "
                    + "The simulation pushes it out roughly and it may catch on the wrong side.",
                    new CritiqueFix("arrange_piece_3d", new()
                    {
                        ["pieceId"] = piece.Id,
                        ["x"] = MathF.Round(to.X, 3),
                        ["y"] = MathF.Round(to.Y, 3),
                        ["z"] = MathF.Round(to.Z, 3),
                        ["rx"] = MathF.Round(piece.Placement.Rotation.X, 1),
                        ["ry"] = MathF.Round(piece.Placement.Rotation.Y, 1),
                        ["rz"] = MathF.Round(piece.Placement.Rotation.Z, 1),
                        ["curvature"] = MathF.Round(piece.Placement.Curvature, 1),
                    }, "Move it out of the body (here along the body's outward direction, 3 cm clear), or give it more curvature to wrap round."),
                    new() { ["insideVertices"] = inside, ["depthCm"] = MathF.Round(depth * 100f, 1) }));
            }
        }

        private static float Wrap(float deg)
        {
            deg %= 360f;
            if (deg > 180f) deg -= 360f;
            if (deg <= -180f) deg += 360f;
            return deg;
        }
    }

    private static (string, int, string, int) Order(EdgeRef a, EdgeRef b)
        => string.CompareOrdinal(a.PieceId, b.PieceId) < 0 || (a.PieceId == b.PieceId && a.Edge <= b.Edge)
            ? (a.PieceId, a.Edge, b.PieceId, b.Edge)
            : (b.PieceId, b.Edge, a.PieceId, a.Edge);

    private static string EdgeLabel(PatternPiece piece, int edge)
        => edge >= 0 && edge < piece.EdgeCount && piece.PointAt(edge).EdgeName is { Length: > 0 } name ? $"{edge} ({name})" : $"{edge}";

    private static float[] Round2(Vector2 v) => new[] { MathF.Round(v.X, 1), MathF.Round(v.Y, 1) };

    private static Issue Make(string type, float score, Garment g, PatternPiece? piece, string? otherPiece, string? seamId,
        string description, CritiqueFix fix, Dictionary<string, object?> details)
        => new(type, score >= 70 ? "critical" : score >= 40 ? "major" : score >= 10 ? "minor" : "info", MathF.Round(score, 1),
            g.Name, g.Id, piece?.Name, piece?.Id, otherPiece, seamId, description, fix, details);

    private static string? Str(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool? Bool(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
    private static int? Int(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
    private static float? Float(JsonElement a, string k)
        => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : null;
}
