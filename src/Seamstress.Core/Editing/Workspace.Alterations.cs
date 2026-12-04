using System.Numerics;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;

namespace Seamstress.Core.Editing;

/// <summary>A seam's two edge lengths, in centimetres.</summary>
public sealed record SeamLengths(string SeamId, string PieceA, int EdgeA, float LengthA, string PieceB, int EdgeB, float LengthB)
{
    public float MismatchCm => MathF.Abs(LengthA - LengthB);
}

/// <summary>What a pattern alteration changed.</summary>
/// <param name="Altered">Pieces whose outline changed, by id.</param>
/// <param name="DrapeCarried">Pieces whose mesh changed and whose draped shape was carried to the new mesh.</param>
/// <param name="DrapeReset">Pieces whose draped shape was thrown away (they lie flat until simulated again).</param>
/// <param name="Seams">Every seam on an altered piece, with its two lengths after the change.</param>
/// <param name="Notes">What was done beyond the piece asked for (pieces followed along seams, twins).</param>
public sealed record AlterationOutcome(IReadOnlyList<string> Altered, IReadOnlyList<string> DrapeCarried,
    IReadOnlyList<string> DrapeReset, IReadOnlyList<SeamLengths> Seams, IReadOnlyList<string> Notes);

/// <summary>A band of a piece made to bunch up or act as elastic.</summary>
/// <param name="Band">The piece that shrinks.</param>
/// <param name="AlongWarp">True when it shrinks along the pattern's Y (warp), false along X (weft).</param>
/// <param name="Shrink">The rest-length multiplier set on the band (0.8 = 20% shorter at rest).</param>
/// <param name="TurnedDegrees">How far the band's pattern was turned so its length runs along a grain (0 when it already did).</param>
/// <param name="Pieces">Every piece the change made or touched, the band included.</param>
public sealed record ShrinkBand(PatternPiece Band, bool AlongWarp, float Shrink, float TurnedDegrees, IReadOnlyList<PatternPiece> Pieces);

// Tailoring alterations as undoable edits: lengthen or shorten and widen or narrow a piece at a line (with the pieces
// sewn to it following, so seams stay equal), take in or let out a seam, and cut bands across a piece that bunch up
// or act as elastic. Draped pieces keep their shape: each changed mesh takes its drape, creases and pins from the old
// one through the alteration itself, so the cloth near the line is where it was and the new fullness is simulated out.
public sealed partial class Workspace
{
    /// <summary>
    /// A straight line across a piece, in its local centimetres, at which it is spread or closed. The side of the line
    /// that <paramref name="Moves"/> points to moves that way; the other side stays. With a <paramref name="Hinge"/>
    /// (a point on the line) the moving side turns about it instead, a slash-and-spread fan that opens most at the far
    /// end of the line.
    /// </summary>
    public sealed record AlterLine(string PieceId, Vector2 A, Vector2 B, Vector2 Moves, Vector2? Hinge = null);

    /// <summary>
    /// Lengthens or shortens (or widens or narrows) pieces at a line, as one undo step: points beyond the line move
    /// <paramref name="amountCm"/> away from it (towards it when negative, closing up the strip in between). With
    /// <paramref name="propagate"/>, a piece sewn to an edge the line crosses is altered too, at the matching point of
    /// its own edge, so the seam stays the same length on both sides; with <paramref name="twins"/>, pieces of the same
    /// shape in the garment (the other sleeve, the other leg, mirrored or not) get the same change. <paramref name="also"/>
    /// alters more pieces at lines of their own. Drapes are carried over unless <paramref name="keepDrape"/> is false,
    /// when the altered pieces are laid flat instead.
    /// </summary>
    public AlterationOutcome AlterAtLine(AlterLine line, float amountCm, bool propagate = true, bool twins = true,
        IReadOnlyList<AlterLine>? also = null, bool keepDrape = true)
    {
        if (!float.IsFinite(amountCm) || MathF.Abs(amountCm) < 1e-3f)
            throw new ArgumentException("The amount must be a number other than 0.");
        var maps = new Dictionary<string, SpreadMap>();
        var notes = new List<string>();
        var queue = new Queue<string>();
        void Add(string pieceId, SpreadMap map, string? note)
        {
            if (maps.ContainsKey(pieceId))
                return;
            maps[pieceId] = map;
            queue.Enqueue(pieceId);
            if (note != null)
                notes.Add(note);
        }

        foreach (var l in new[] { line }.Concat(also ?? Array.Empty<AlterLine>()))
        {
            _ = Document.FindPiece(l.PieceId) ?? throw new ArgumentException($"Piece '{l.PieceId}' not found.");
            Add(l.PieceId, SpreadMap.Create(l, amountCm), null);
        }
        if (twins)
        {
            foreach (var (id, map) in maps.ToList())
            {
                var piece = Document.FindPiece(id)!;
                foreach (var twin in FindTwins(Document.GarmentOfPiece(id)!, piece))
                {
                    if (maps.ContainsKey(twin.Piece.Id))
                        continue;
                    Add(twin.Piece.Id, map.Through(twin.Map, twin.Linear), $"{twin.Piece.Name}: the same change, as it is cut like {piece.Name}{(twin.Mirrored ? " (mirrored)" : "")}.");
                }
            }
        }
        while (propagate && queue.Count > 0)
        {
            string id = queue.Dequeue();
            var garment = Document.GarmentOfPiece(id)!;
            var piece = garment.FindPiece(id)!;
            var map = maps[id];
            foreach (var seam in garment.Seams)
            {
                foreach (bool mine in new[] { true, false })
                {
                    var own = mine ? seam.A : seam.B;
                    var other = mine ? seam.B : seam.A;
                    if (own.PieceId != id || other.PieceId == id || maps.ContainsKey(other.PieceId))
                        continue;
                    var partner = garment.FindPiece(other.PieceId);
                    if (partner == null || PartnerLine(piece, own.Edge, map, partner, other.Edge, seam.Reversed) is not { } follow)
                        continue;
                    Add(partner.Id, follow.Map, $"{partner.Name}: {Describe(follow.Amount)} at ({follow.At.X:0.#}, {follow.At.Y:0.#}) to keep its seam with {piece.Name} the same length.");
                }
            }
        }

        var changes = maps.ToDictionary(kv => kv.Key, kv => (Func<PatternPiece, Func<Vector2, Vector2>>)(piece =>
        {
            var map = kv.Value;
            foreach (var point in piece.AllPoints())
            {
                if (point.Curve is { } c)
                    point.Curve = map.Forward(c);
                point.Position = map.Forward(point.Position);
            }
            PatternFolds.TransformLines(piece, map.Forward);
            return map.Inverse;
        }));
        return ApplyAlterations(changes, Lang.T("Alter pattern"), keepDrape, notes);
    }

    private static string Describe(float amount) => amount >= 0 ? $"spread {amount:0.##} cm" : $"closed {-amount:0.##} cm";

    /// <summary>
    /// Takes in (<paramref name="amountCm"/> above 0) or lets out (below 0) a sewn edge and the edge it is sewn to, as
    /// one undo step: each edge moves that far into its piece (so the garment gets twice as much smaller round there),
    /// the corners sliding along the edges beside them. With <paramref name="taperFromCm"/> and
    /// <paramref name="taperToCm"/> (distances along the edge from its start), the change is nothing at the first and
    /// the full amount at the second and beyond, for a seam taken in at the waist and tapered out to nothing at the hip.
    /// With <paramref name="twins"/>, the matching edge of pieces cut the same is changed too.
    /// </summary>
    public AlterationOutcome AlterSeam(string pieceId, int edge, float amountCm, float? taperFromCm = null, float? taperToCm = null,
        bool twins = true, bool keepDrape = true)
    {
        if (!float.IsFinite(amountCm) || MathF.Abs(amountCm) < 1e-3f)
            throw new ArgumentException("The amount must be a number other than 0.");
        if (taperFromCm.HasValue != taperToCm.HasValue)
            throw new ArgumentException("Give both taperFromCm and taperToCm, or neither.");
        var garment = Document.GarmentOfPiece(pieceId) ?? throw new ArgumentException($"Piece '{pieceId}' not found.");
        var piece = garment.FindPiece(pieceId)!;
        if (edge < 0 || edge >= piece.EdgeCount)
            throw new ArgumentException($"{piece.Name} has no edge {edge}.");
        float length = Outline.EdgeLength(piece, edge);
        float Amount(float fraction)
        {
            if (taperFromCm is not { } from || taperToCm is not { } to || MathF.Abs(to - from) < 1e-3f)
                return amountCm;
            float t = Math.Clamp((fraction * length - from) / (to - from), 0, 1);
            return amountCm * t;
        }

        // Every edge that moves, with the amount along it (as a fraction of its own length).
        var edges = new List<(PatternPiece Piece, int Edge, Func<float, float> Amount)>();
        var notes = new List<string>();
        void AddWithPartner(PatternPiece p, int e, Func<float, float> amount)
        {
            if (edges.Any(x => x.Piece.Id == p.Id && x.Edge == e))
                return;
            edges.Add((p, e, amount));
            foreach (var seam in garment.Seams)
            {
                bool isA = seam.A.Matches(p.Id, e), isB = seam.B.Matches(p.Id, e);
                if (!isA && !isB)
                    continue;
                var other = isA ? seam.B : seam.A;
                var partner = garment.FindPiece(other.PieceId);
                if (partner == null || edges.Any(x => x.Piece.Id == partner.Id && x.Edge == other.Edge))
                    continue;
                // Sewn start-to-end, a fraction f along one edge meets 1 - f along the other; reversed, f meets f.
                bool reversed = seam.Reversed;
                edges.Add((partner, other.Edge, f => amount(reversed ? f : 1 - f)));
            }
        }
        AddWithPartner(piece, edge, Amount);
        if (!garment.Seams.Any(s => s.A.Matches(pieceId, edge) || s.B.Matches(pieceId, edge)))
            notes.Add($"Edge {edge} of {piece.Name} is not sewn: only it moved.");
        if (twins)
        {
            foreach (var twin in FindTwins(garment, piece))
            {
                int twinEdge = twin.EdgeOf(edge);
                if (twinEdge < 0)
                    continue;
                notes.Add($"{twin.Piece.Name}: the same change to its edge {twinEdge}, as it is cut like {piece.Name}{(twin.Mirrored ? " (mirrored)" : "")}.");
                bool flip = twin.Direction < 0;   // the twin's edge runs the other way round
                AddWithPartner(twin.Piece, twinEdge, f => Amount(flip ? 1 - f : f));
            }
        }

        var changes = new Dictionary<string, Func<PatternPiece, Func<Vector2, Vector2>>>();
        foreach (var group in edges.GroupBy(x => x.Piece.Id))
        {
            var list = group.Select(x => (x.Edge, x.Amount)).ToList();
            changes[group.Key] = p =>
            {
                var old = p.Clone();
                MoveEdges(p, list);
                var field = new FieldMap(old, p);
                PatternFolds.TransformLines(p, field.Forward);
                return field.Inverse;
            };
        }
        return ApplyAlterations(changes, Lang.T("Alter seam"), keepDrape, notes);
    }

    /// <summary>
    /// Cuts the part of a piece between two lines across it (pattern Y values when <paramref name="alongY"/>, X values
    /// otherwise, in local centimetres) into a band of its own, sewn back where it was cut and to everything its edges
    /// were sewn to, and makes it <paramref name="percent"/> shorter at rest along that direction, so it bunches up
    /// when simulated (a ruched sleeve, a pushed-up cuff). Lines past the piece's ends need no cut. One undo step.
    /// With <paramref name="channelCm"/>, the band keeps its length and two strips that wide along its sides are made
    /// shorter instead (elastic in a channel), so it ruches into folds rather than just getting shorter.
    /// </summary>
    public ShrinkBand BunchBetween(string pieceId, bool alongY, float from, float to, float percent, float channelCm = 0)
    {
        if (!float.IsFinite(from) || !float.IsFinite(to) || !float.IsFinite(percent))
            throw new ArgumentException("from, to and percent must be numbers.");
        if (from > to)
            (from, to) = (to, from);
        if (to - from < 0.5f)
            throw new ArgumentException("The two lines must be at least 0.5 cm apart.");
        if (percent <= 0 || percent > (1 - MinShrink) * 100)
            throw new ArgumentException($"percent must be above 0 and at most {(1 - MinShrink) * 100:0}.");
        if (!float.IsFinite(channelCm) || channelCm < 0)
            throw new ArgumentException("channelCm must be 0 or more.");
        var piece = Document.FindPiece(pieceId) ?? throw new ArgumentException($"Piece '{pieceId}' not found.");
        float Along(Vector2 p) => alongY ? p.Y : p.X;
        (float Lo, float Hi) Range(PatternPiece p)
        {
            var (min, max) = Outline.Bounds(p);
            return (Along(min), Along(max));
        }
        var (lo, hi) = Range(piece);
        if (from >= hi - 0.3f || to <= lo + 0.3f)
            throw new ArgumentException($"The lines miss {piece.Name}: it runs from {lo:0.#} to {hi:0.#} cm along {(alongY ? "Y" : "X")}.");

        float shrink = Math.Clamp(1 - percent / 100f, MinShrink, 1f);
        PatternPiece band = piece;
        var touched = new List<PatternPiece> { piece };
        InOneStep(Lang.T("Bunch cloth"), () =>
        {
            (Vector2, Vector2) Across(PatternPiece p, float at)
            {
                var (min, max) = Outline.Bounds(p);
                return alongY
                    ? (new Vector2(min.X - 5, at), new Vector2(max.X + 5, at))
                    : (new Vector2(at, max.Y + 5), new Vector2(at, min.Y - 5));
            }
            if (from > lo + 0.3f)
            {
                var (a, b) = Across(band, from);
                var parts = CutAcross(band.Id, a, b);
                touched.AddRange(parts.Where(p => !touched.Contains(p)));
                // The part beyond the first line (the largest, should the cut have left more than one there).
                band = parts.Where(p => Range(p).Lo >= from - 0.05f).OrderByDescending(Outline.Area).FirstOrDefault()
                    ?? throw new ArgumentException("The cut did not leave a part between the lines.");
            }
            if (to < Range(band).Hi - 0.3f)
            {
                var (a, b) = Across(band, to);
                var parts = CutAcross(band.Id, a, b);
                touched.AddRange(parts.Where(p => !touched.Contains(p)));
                band = parts.Where(p => Range(p).Hi <= to + 0.05f).OrderByDescending(Outline.Area).FirstOrDefault()
                    ?? throw new ArgumentException("The cut did not leave a part between the lines.");
            }
            // With channels, the band keeps its length and only a strip along each of its two sides is made shorter
            // (as elastic run through a channel along a seam), so the cloth between has more length than room and
            // buckles into folds. Made shorter itself, the whole band only gets shorter.
            var shortened = new List<PatternPiece> { band };
            if (channelCm > 0)
            {
                shortened.Clear();
                foreach (bool low in new[] { true, false })
                {
                    var (a, b) = ChannelLine(band, alongY, low, channelCm);
                    var parts = CutAcross(band.Id, a, b);
                    touched.AddRange(parts.Where(p => !touched.Contains(p)));
                    float Side(PatternPiece p)
                    {
                        var (min, max) = Outline.Bounds(p);
                        return alongY ? (min.X + max.X) / 2 : (min.Y + max.Y) / 2;
                    }
                    var ordered = parts.OrderBy(Side).ToList();
                    shortened.Add(low ? ordered[0] : ordered[^1]);
                    band = low ? ordered[^1] : ordered[0];
                }
            }
            var chosen = band;
            var strips = shortened;
            History.Execute(Lang.T("Bunch cloth"), doc =>
            {
                if (chosen != piece)
                    chosen.Name = doc.UniqueName($"{piece.Name} bunch");
                foreach (var strip in strips)
                {
                    if (strip != chosen)
                        strip.Name = doc.UniqueName($"{piece.Name} channel");
                    if (alongY)
                        strip.Physics.ShrinkWarp = shrink;
                    else
                        strip.Physics.ShrinkWeft = shrink;
                }
            });
        });
        return new ShrinkBand(band, alongY, shrink, 0, touched);
    }

    /// <summary>
    /// A line <paramref name="channelCm"/> in from one side of a band (the low or the high side across the bunching
    /// direction), parallel to that side as it runs from one end of the band to the other, long enough to cut across.
    /// </summary>
    private static (Vector2 A, Vector2 B) ChannelLine(PatternPiece band, bool alongY, bool low, float channelCm)
    {
        // Work in (along, across) coordinates: along is the bunching direction.
        Vector2 ToAc(Vector2 p) => alongY ? new Vector2(p.Y, p.X) : p;
        var outline = Outline.Flatten(band).Select(ToAc).ToList();
        float lo = outline.Min(p => p.X), hi = outline.Max(p => p.X);
        Vector2 Corner(float at)
        {
            var near = outline.Where(p => MathF.Abs(p.X - at) < 0.3f).ToList();
            return low ? near.MinBy(p => p.Y) : near.MaxBy(p => p.Y);
        }
        var start = Corner(lo);
        var end = Corner(hi);
        var dir = Vector2.Normalize(end - start);
        var inward = new Vector2(-dir.Y, dir.X) * (low ? 1 : -1);
        if (inward.Y * (low ? 1 : -1) < 0)
            inward = -inward;
        var a = start + inward * channelCm - dir * 5;
        var b = end + inward * channelCm + dir * 5;
        Vector2 FromAc(Vector2 p) => alongY ? new Vector2(p.Y, p.X) : p;
        return (FromAc(a), FromAc(b));
    }

    /// <summary>
    /// Cuts a band <paramref name="widthCm"/> wide along a piece's edge (as Inset Band does) and makes it elastic:
    /// <paramref name="shrink"/> times its length at rest along the edge, so it pulls the edge in when simulated (a
    /// waistband, a cuff). Shrinking works along the pattern's grain, so a band whose edge runs at a slant is turned in
    /// the pattern (keeping its place in 3D) until it runs along one. One undo step.
    /// </summary>
    public ShrinkBand ElasticBand(string pieceId, int edge, float widthCm, float shrink)
    {
        var piece = Document.FindPiece(pieceId) ?? throw new ArgumentException($"Piece '{pieceId}' not found.");
        if (edge < 0 || edge >= piece.EdgeCount)
            throw new ArgumentException($"{piece.Name} has no edge {edge}.");
        if (!float.IsFinite(shrink) || shrink < MinShrink || shrink >= 1)
            throw new ArgumentException($"shrink must be at least {MinShrink} and below 1 (0.8 = 20% shorter at rest).");
        var edges = new[] { new EdgeRef(pieceId, edge) };
        PlanInsetBand(edges, widthCm, out var problem);
        if (problem != null)
            throw new ArgumentException(problem);

        PatternPiece? band = null;
        float turned = 0;
        bool alongWarp = false;
        var touched = new List<PatternPiece> { piece };
        InOneStep(Lang.T("Elastic band"), () =>
        {
            var made = InsetBand(edges, widthCm);
            band = made.FirstOrDefault() ?? throw new ArgumentException("No band could be cut along that edge.");
            touched.AddRange(made);
            float angle = PrincipalAngle(band);
            if (MathF.Abs(angle) <= 15)
                alongWarp = false;
            else if (MathF.Abs(angle) >= 75)
                alongWarp = true;
            else
                turned = -angle;
            var chosen = band;
            History.Execute(Lang.T("Elastic band"), doc =>
            {
                if (MathF.Abs(turned) > 1e-3f)
                    TurnKeepingShape(doc, chosen, turned);
                if (alongWarp)
                    chosen.Physics.ShrinkWarp = shrink;
                else
                    chosen.Physics.ShrinkWeft = shrink;
            });
        });
        return new ShrinkBand(band!, alongWarp, shrink, turned, touched);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Applying alterations

    /// <summary>
    /// Changes pieces as one undo step: each change edits its piece in place and returns the map from the piece's new
    /// local points back to its old ones, through which its drape, creases and pins are carried to its new mesh. Pieces
    /// whose mesh changed only because a seam's length did (the mesher matches sewn edges) keep theirs point for point.
    /// </summary>
    private AlterationOutcome ApplyAlterations(Dictionary<string, Func<PatternPiece, Func<Vector2, Vector2>>> changes, string undoName,
        bool keepDrape, List<string> notes)
    {
        var garments = changes.Keys.Select(id => Document.GarmentOfPiece(id)!).Distinct().ToList();
        var before = MeshStates(garments);
        var carried = new List<string>();
        var reset = new List<string>();
        History.Execute(undoName, doc =>
        {
            var inverses = new Dictionary<string, Func<Vector2, Vector2>>();
            foreach (var (id, change) in changes)
            {
                var piece = doc.FindPiece(id)!;
                var old = piece.Clone();
                inverses[id] = change(piece);
                CheckOutline(piece);
                Place(old, piece);
            }
            CarryMeshes(garments.Select(g => doc.FindGarment(g.Id)!), before, inverses, keepDrape ? null : inverses.Keys.ToHashSet(), carried, reset);
        });
        return new AlterationOutcome(changes.Keys.ToList(), carried, reset, SeamLengthsOf(changes.Keys.ToHashSet()), notes);
    }

    /// <summary>Lengths of every seam with a side on one of the pieces.</summary>
    public List<SeamLengths> SeamLengthsOf(IReadOnlySet<string> pieceIds)
    {
        var result = new List<SeamLengths>();
        foreach (var garment in Document.Garments)
        {
            foreach (var seam in garment.Seams)
            {
                if (!pieceIds.Contains(seam.A.PieceId) && !pieceIds.Contains(seam.B.PieceId))
                    continue;
                var a = garment.FindPiece(seam.A.PieceId);
                var b = garment.FindPiece(seam.B.PieceId);
                if (a == null || b == null || seam.A.Edge >= a.EdgeCount || seam.B.Edge >= b.EdgeCount)
                    continue;
                result.Add(new SeamLengths(seam.Id, a.Name, seam.A.Edge, Outline.EdgeLength(a, seam.A.Edge), b.Name, seam.B.Edge,
                    Outline.EdgeLength(b, seam.B.Edge)));
            }
        }
        return result;
    }

    private static void CheckOutline(PatternPiece piece)
    {
        var outline = Outline.Flatten(piece);
        if (!Outline.IsSimple(outline) || Outline.SignedArea(outline) <= 0)
            throw new ArgumentException($"That would fold {piece.Name}'s outline over itself; use a smaller amount or another line.");
        for (int e = 0; e < piece.EdgeCount; e++)
        {
            if (Outline.EdgeLength(piece, e) < 0.05f)
                throw new ArgumentException($"That would close up edge {e} of {piece.Name}; use a smaller amount or another line.");
        }
    }

    /// <summary>Runs <paramref name="body"/> as one undo step, or as part of the step already open (an agent's call).</summary>
    private void InOneStep(string name, Action body)
    {
        if (History.InTransaction)
        {
            body();
            return;
        }
        History.BeginGroup(name);
        try
        {
            body();
            History.EndGroup(keep: true);
        }
        catch
        {
            History.EndGroup(keep: false);
            throw;
        }
    }

    /// <summary>Every piece's mesh-bound state (drape, creases, pins) on the meshes in use now.</summary>
    private Dictionary<string, PieceState> MeshStates(IEnumerable<Garment> garments)
    {
        var states = new Dictionary<string, PieceState>();
        foreach (var garment in garments)
        {
            foreach (var pieceMesh in MeshFor(garment).Pieces)
            {
                if (garment.FindPiece(pieceMesh.PieceId) is { } piece)
                    states[piece.Id] = PieceState.Of(piece, pieceMesh);
            }
        }
        return states;
    }

    /// <summary>
    /// Carries the drape, creases and pins of every piece whose mesh changed from its old mesh to its new one: each new
    /// vertex takes the old surface at the point its pattern point came from (through <paramref name="inverses"/>, or
    /// the same point for a piece not in it). Pieces in <paramref name="flatten"/> lose their drape instead.
    /// </summary>
    private void CarryMeshes(IEnumerable<Garment> garments, Dictionary<string, PieceState> before,
        IReadOnlyDictionary<string, Func<Vector2, Vector2>> inverses, IReadOnlySet<string>? flatten, List<string> carried, List<string> reset)
    {
        foreach (var garment in garments)
        {
            foreach (var pieceMesh in MeshFor(garment).Pieces)
            {
                if (garment.FindPiece(pieceMesh.PieceId) is not { } piece || !before.TryGetValue(piece.Id, out var old) || old.Mesh.Key == pieceMesh.Key)
                    continue;
                if (flatten?.Contains(piece.Id) == true)
                {
                    if (old.Drape != null && !reset.Contains(piece.Id))
                        reset.Add(piece.Id);
                    piece.ClearDrape();
                    piece.ClearPins();
                    continue;
                }
                var inverse = inverses.GetValueOrDefault(piece.Id) ?? (p => p);
                var from = pieceMesh.Points.Select(inverse).ToArray();
                if (old.Drape != null)
                {
                    piece.Drape = TransferFrom(old.Mesh, old.Drape, from);
                    piece.DrapeKey = pieceMesh.Key;
                    if (!carried.Contains(piece.Id))
                        carried.Add(piece.Id);
                }
                if (old.Crease != null)
                {
                    piece.Crease = TransferFrom(old.Mesh, old.Crease, from);
                    piece.CreaseKey = pieceMesh.Key;
                    piece.CreaseStrength = old.CreaseStrength;
                }
                if (old.Pins.Length > 0)
                {
                    var grid = new NearestPoint(old.Mesh.Points);
                    var pinned = old.Pins.ToHashSet();
                    var pins = new HashSet<int>();
                    for (int i = 0; i < from.Length; i++)
                    {
                        if (pinned.Contains(grid.Find(from[i])))
                            pins.Add(i);
                    }
                    var back = new NearestPoint(from);
                    foreach (int pin in pinned)
                        pins.Add(back.Find(old.Mesh.Points[pin]));
                    pins.Remove(-1);
                    piece.Pins = pins;
                    piece.PinKey = pieceMesh.Key;
                }
            }
        }
    }

    /// <summary>The old surface sampled at the given old pattern points (one per new vertex).</summary>
    private static float[] TransferFrom(PieceMesh mesh, Vector3[] positions, Vector2[] at)
    {
        var sampler = new SurfaceSampler(mesh, positions, Mesher.ComputeNormals(positions, mesh.Triangles));
        var result = new float[at.Length * 3];
        for (int i = 0; i < at.Length; i++)
        {
            var (p, _) = sampler.At(at[i]);
            result[3 * i] = p.X;
            result[3 * i + 1] = p.Y;
            result[3 * i + 2] = p.Z;
        }
        return result;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Spreading at a line

    /// <summary>Spreads (or closes) a piece at a line: the forward map of its points and the way back.</summary>
    private sealed class SpreadMap
    {
        private Vector2 _a, _u, _m;   // a point on the line, along it, across it towards the side that moves
        private Vector2? _hinge;
        private float _amount, _theta;

        public Vector2 Direction => _u;
        public float Amount => _amount;

        public static SpreadMap Create(AlterLine line, float amount)
        {
            var along = line.B - line.A;
            if (along.LengthSquared() < 1e-6f)
                throw new ArgumentException("The line's two points must be apart.");
            var u = Vector2.Normalize(along);
            var m = new Vector2(u.Y, -u.X);
            if (Vector2.Dot(m, line.Moves) < 0)
                m = -m;
            var map = new SpreadMap { _a = line.A, _u = u, _m = m, _amount = amount };
            if (line.Hinge is { } hinge)
            {
                var h = line.A + u * Vector2.Dot(hinge - line.A, u);   // on the line
                float reach = MathF.Max(Vector2.Distance(h, line.A), Vector2.Distance(h, line.B));
                if (reach < 1f)
                    throw new ArgumentException("The hinge must be at one end of the line, at least 1 cm from the other.");
                var far = Vector2.Distance(h, line.A) > Vector2.Distance(h, line.B) ? line.A : line.B;
                map._hinge = h;
                map._u = Vector2.Normalize(far - h);
                map._theta = MathF.Abs(amount) / reach;
                if (map._theta > 1.2f)
                    throw new ArgumentException("That fan opens too far; use a longer line or a smaller amount.");
            }
            return map;
        }

        /// <summary>How far a point is beyond the line, on the moving side (0 or less: it stays).</summary>
        public float Beyond(Vector2 p) => Vector2.Dot(p - (_hinge ?? _a), _m);

        /// <summary>How far the line opens at a point on it.</summary>
        public float OpeningAt(Vector2 p) => _hinge is { } h ? MathF.Sign(_amount) * _theta * Vector2.Distance(p, h) : _amount;

        public Vector2 Forward(Vector2 p)
        {
            if (_hinge is not { } h)
            {
                float s = Vector2.Dot(p - _a, _m);
                if (s <= 0)
                    return p;
                if (_amount >= 0)
                    return p + _amount * _m;
                float k = -_amount;
                return s > k ? p - k * _m : p - s * _m;
            }
            var v = p - h;
            float side = Vector2.Dot(v, _m);
            if (side <= 0)
                return p;
            float alpha = MathF.Atan2(side, Vector2.Dot(v, _u));
            float turned = _amount >= 0 ? alpha + _theta : MathF.Max(alpha - _theta, 0);
            return h + v.Length() * (MathF.Cos(turned) * _u + MathF.Sin(turned) * _m);
        }

        public Vector2 Inverse(Vector2 q)
        {
            if (_hinge is not { } h)
            {
                float s = Vector2.Dot(q - _a, _m);
                if (s <= 0)
                    return q;
                if (_amount >= 0)
                    return s < _amount ? q - s * _m : q - _amount * _m;
                return q - _amount * _m;
            }
            var v = q - h;
            float side = Vector2.Dot(v, _m);
            if (side <= 0)
                return q;
            float alpha = MathF.Atan2(side, Vector2.Dot(v, _u));
            float was = _amount >= 0 ? MathF.Max(alpha - _theta, 0) : alpha + _theta;
            return h + v.Length() * (MathF.Cos(was) * _u + MathF.Sin(was) * _m);
        }

        /// <summary>The same change on a piece cut like this one, whose points are <paramref name="map"/> of these.</summary>
        public SpreadMap Through(Func<Vector2, Vector2> map, Matrix3x2 linear)
        {
            Vector2 Dir(Vector2 d) => Vector2.Normalize(Vector2.TransformNormal(d, linear));
            var u = Dir(_u);
            var m = Dir(_m);
            m = Vector2.Normalize(m - Vector2.Dot(m, u) * u);
            return new SpreadMap { _a = map(_a), _u = u, _m = m, _amount = _amount, _theta = _theta, _hinge = _hinge is { } h ? map(h) : null };
        }
    }

    /// <summary>
    /// The change a piece sewn to <paramref name="edge"/> of <paramref name="piece"/> needs to keep the seam equal:
    /// where the line crosses the edge, the matching point of the partner's edge, a line through it (the same way
    /// across as on this piece, or square to the edge where that would run along it) and the side holding the end of
    /// the partner's edge that meets the moving end of this one. Null when the line does not cross the edge.
    /// </summary>
    private static (SpreadMap Map, float Amount, Vector2 At)? PartnerLine(PatternPiece piece, int edge, SpreadMap map,
        PatternPiece partner, int partnerEdge, bool reversed)
    {
        var poly = Outline.FlattenEdge(piece, edge);
        float total = PolylineLength(poly);
        if (total < 1e-3f)
            return null;
        float run = 0;
        Vector2? crossing = null;
        for (int i = 1; i < poly.Count && crossing == null; i++)
        {
            float s0 = map.Beyond(poly[i - 1]), s1 = map.Beyond(poly[i]);
            float step = Vector2.Distance(poly[i - 1], poly[i]);
            if ((s0 > 1e-4f) != (s1 > 1e-4f))
            {
                float t = MathF.Abs(s1 - s0) < 1e-6f ? 0 : Math.Clamp(s0 / (s0 - s1), 0, 1);
                crossing = Vector2.Lerp(poly[i - 1], poly[i], t);
                run += step * t;
                break;
            }
            run += step;
        }
        if (crossing is not { } c)
            return null;
        float f = run / total;
        bool endMoves = map.Beyond(poly[^1]) > 1e-4f;
        // Sewn start-to-end, a fraction f along one edge meets 1 - f along the other; reversed, f meets f.
        float partnerF = reversed ? f : 1 - f;
        float partnerMovingEnd = reversed == endMoves ? 1 : 0;
        var partnerPoly = Outline.FlattenEdge(partner, partnerEdge);
        var at = PointAtFraction(partnerPoly, partnerF);
        var z = PointAtFraction(partnerPoly, partnerMovingEnd);
        var tangent = PointAtFraction(partnerPoly, MathF.Min(partnerF + 0.02f, 1)) - PointAtFraction(partnerPoly, MathF.Max(partnerF - 0.02f, 0));
        var u = map.Direction;
        if (tangent.LengthSquared() > 1e-8f)
        {
            var t = Vector2.Normalize(tangent);
            if (MathF.Abs(Vector2.Dot(u, t)) > 0.95f)
                u = new Vector2(-t.Y, t.X);
        }
        var m = new Vector2(u.Y, -u.X);
        if (Vector2.Dot(z - at, m) < 0)
            m = -m;
        float amount = map.OpeningAt(c);
        if (MathF.Abs(amount) < 1e-3f)
            return null;
        return (SpreadMap.Create(new AlterLine(partner.Id, at - u * 5, at + u * 5, m), amount), amount, at);
    }

    private static float PolylineLength(IReadOnlyList<Vector2> poly)
    {
        float length = 0;
        for (int i = 1; i < poly.Count; i++)
            length += Vector2.Distance(poly[i - 1], poly[i]);
        return length;
    }

    /// <summary>The point a fraction of the way along a polyline, by length.</summary>
    private static Vector2 PointAtFraction(IReadOnlyList<Vector2> poly, float fraction)
    {
        float target = Math.Clamp(fraction, 0, 1) * PolylineLength(poly);
        for (int i = 1; i < poly.Count; i++)
        {
            float step = Vector2.Distance(poly[i - 1], poly[i]);
            if (target <= step || i == poly.Count - 1)
                return Vector2.Lerp(poly[i - 1], poly[i], step < 1e-6f ? 0 : Math.Clamp(target / step, 0, 1));
            target -= step;
        }
        return poly[^1];
    }

    /// <summary>Where on a polyline a point is nearest: the fraction along it by length, and how far off it is.</summary>
    private static (float Fraction, float Distance) FractionOn(IReadOnlyList<Vector2> poly, Vector2 p)
    {
        float total = PolylineLength(poly), run = 0, best = float.MaxValue, at = 0;
        for (int i = 1; i < poly.Count; i++)
        {
            float d = Outline.DistanceToSegment(p, poly[i - 1], poly[i], out float t);
            float step = Vector2.Distance(poly[i - 1], poly[i]);
            if (d < best)
            {
                best = d;
                at = run + step * t;
            }
            run += step;
        }
        return (total > 1e-6f ? at / total : 0, best);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Moving sewn edges

    /// <summary>
    /// Moves edges into their piece by an amount that may change along them (a fraction of the edge's length → cm).
    /// An end slides along the edge beside it, so that edge stays on its line; the edge's curve keeps the change at
    /// its middle right, so a taper that starts part way along bends a straight edge.
    /// </summary>
    private static void MoveEdges(PatternPiece piece, List<(int Edge, Func<float, float> Amount)> edges)
    {
        var shift = new Dictionary<PatternPoint, Vector2>(ReferenceEqualityComparer.Instance);
        var curves = new Dictionary<PatternPoint, Vector2?>(ReferenceEqualityComparer.Instance);
        float orientation = MathF.Sign(Outline.SignedArea(Outline.Flatten(piece)));
        foreach (var (edge, amount) in edges)
        {
            var start = piece.PointAt(edge);
            var end = piece.PointAt(piece.NextPoint(edge));
            var a = start.Position;
            var b = end.Position;
            if (Vector2.DistanceSquared(a, b) < 1e-8f)
                continue;
            Vector2 Inward(Vector2 d)
            {
                var n = Vector2.Normalize(new Vector2(-d.Y, d.X)) * (orientation < 0 ? -1 : 1);
                return piece.InHole(edge) ? -n : n;
            }
            var startTangent = (start.Curve ?? b) - a;
            var endTangent = b - (start.Curve ?? a);
            var nStart = Inward(startTangent.LengthSquared() > 1e-8f ? startTangent : b - a);
            var nEnd = Inward(endTangent.LengthSquared() > 1e-8f ? endTangent : b - a);
            var nMid = Inward(b - a);

            // The neighbours: the edge ending at the start point, and the one starting at the end point.
            var (loop, loopStart) = piece.LoopOf(edge);
            int k = edge - loopStart;
            var before = loop[(k - 1 + loop.Count) % loop.Count];
            var after = loop[(k + 2) % loop.Count];
            var towardsBefore = (before.Curve ?? before.Position) - a;
            var towardsAfter = (end.Curve ?? after.Position) - b;

            Vector2 Slide(Vector2 along, Vector2 inward, float by)
            {
                if (along.LengthSquared() < 1e-8f)
                    return inward * by;
                var dir = Vector2.Normalize(along);
                float cos = Vector2.Dot(dir, inward);
                return MathF.Abs(cos) > 0.35f ? dir * (by / cos) : inward * by;
            }
            float a0 = amount(0), a1 = amount(1), aMid = amount(0.5f);
            var d0 = Slide(towardsBefore, nStart, a0);
            var d1 = Slide(towardsAfter, nEnd, a1);
            shift[start] = shift.GetValueOrDefault(start) + d0;
            shift[end] = shift.GetValueOrDefault(end) + d1;

            // The edge's middle should move aMid inwards; the control point makes up what the ends leave.
            var sum = d0 + d1;
            float missing = 2 * aMid - Vector2.Dot(sum, nMid);
            if (start.Curve is { } control)
                curves[start] = control + sum / 2 + nMid * missing;
            else if (MathF.Abs(missing) > 0.02f)
                curves[start] = (a + b) / 2 + sum / 2 + nMid * missing;
        }
        foreach (var (point, by) in shift)
            point.Position += by;
        foreach (var (point, curve) in curves)
            point.Curve = curve;
    }

    /// <summary>
    /// A smooth map of a piece's inside that follows how its outline moved (each point moves as the outline near it
    /// did, weighted by distance), and its approximate inverse; for carrying a drape across a taken-in seam.
    /// </summary>
    private sealed class FieldMap
    {
        private readonly List<(Vector2 At, Vector2 By)> _samples = new();

        public FieldMap(PatternPiece old, PatternPiece now)
        {
            for (int e = 0; e < old.EdgeCount && e < now.EdgeCount; e++)
            {
                for (int i = 0; i < 8; i++)
                {
                    float t = i / 8f;
                    var from = Outline.EdgePoint(old, e, t);
                    _samples.Add((from, Outline.EdgePoint(now, e, t) - from));
                }
            }
        }

        private Vector2 Shift(Vector2 p)
        {
            Vector2 sum = Vector2.Zero;
            float weights = 0;
            foreach (var (at, by) in _samples)
            {
                float d2 = Vector2.DistanceSquared(at, p);
                float w = 1f / (d2 * d2 + 1e-6f);
                sum += by * w;
                weights += w;
            }
            return weights > 0 ? sum / weights : Vector2.Zero;
        }

        public Vector2 Forward(Vector2 p) => p + Shift(p);

        public Vector2 Inverse(Vector2 q)
        {
            var p = q - Shift(q);
            return q - Shift(p);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Twins: pieces cut the same

    private sealed record Twin(PatternPiece Piece, Func<Vector2, Vector2> Map, Matrix3x2 Linear, bool Mirrored, int[] PointOf, int Direction)
    {
        /// <summary>The twin's edge that matches an edge of the original (or -1 for a hole edge).</summary>
        public int EdgeOf(int edge)
        {
            int n = PointOf.Length;
            if (edge < 0 || edge >= n)
                return -1;
            return Direction > 0 ? PointOf[edge] : PointOf[(edge + 1) % n];
        }
    }

    /// <summary>
    /// Other pieces of the garment with the same outline (the same number of points, matching after a move, a turn or
    /// a mirror, to half a centimetre), each with the map from this piece's local points to its own.
    /// </summary>
    private static List<Twin> FindTwins(Garment garment, PatternPiece piece)
    {
        var twins = new List<Twin>();
        int n = piece.Points.Count;
        var source = piece.Points.Select(p => p.Position).ToArray();
        foreach (var other in garment.Pieces)
        {
            if (other.Id == piece.Id || other.Points.Count != n || n < 3)
                continue;
            var target = other.Points.Select(p => p.Position).ToArray();
            Twin? best = null;
            float bestError = 0.5f;
            foreach (int direction in new[] { 1, -1 })
            {
                for (int offset = 0; offset < n; offset++)
                {
                    var pointOf = Enumerable.Range(0, n).Select(i => ((offset + direction * i) % n + n) % n).ToArray();
                    if (FitAffine(source, pointOf.Select(j => target[j]).ToArray()) is not { } fit)
                        continue;
                    float det = fit.M11 * fit.M22 - fit.M12 * fit.M21;
                    if (MathF.Abs(MathF.Abs(det) - 1) > 0.05f)
                        continue;
                    float error = MathF.Sqrt(source.Select((p, i) => Vector2.DistanceSquared(Vector2.Transform(p, fit), target[pointOf[i]])).Average());
                    if (error >= bestError || !CurvesMatch(piece, other, fit, pointOf, direction))
                        continue;
                    bestError = error;
                    var m = fit;
                    best = new Twin(other, p => Vector2.Transform(p, m), m, det < 0, pointOf, direction);
                }
            }
            if (best != null)
                twins.Add(best);
        }
        return twins;
    }

    /// <summary>True when every edge of the twin is curved where the original's is, its control point where the map puts it.</summary>
    private static bool CurvesMatch(PatternPiece piece, PatternPiece other, Matrix3x2 map, int[] pointOf, int direction)
    {
        int n = pointOf.Length;
        for (int i = 0; i < n; i++)
        {
            var control = piece.Points[i].Curve;
            var twinControl = other.Points[direction > 0 ? pointOf[i] : pointOf[(i + 1) % n]].Curve;
            if (control.HasValue != twinControl.HasValue)
                return false;
            if (control is { } c && twinControl is { } t && Vector2.Distance(Vector2.Transform(c, map), t) > 1f)
                return false;
        }
        return true;
    }

    /// <summary>The affine map that best takes each point to its match (least squares), or null when it is degenerate.</summary>
    private static Matrix3x2? FitAffine(Vector2[] from, Vector2[] to)
    {
        // Normal equations: (Σ q qᵀ) X = Σ q pᵀ with q = (x, y, 1).
        double sxx = 0, sxy = 0, sx = 0, syy = 0, sy = 0, s1 = from.Length;
        double bxX = 0, byX = 0, b1X = 0, bxY = 0, byY = 0, b1Y = 0;
        for (int i = 0; i < from.Length; i++)
        {
            double x = from[i].X, y = from[i].Y;
            sxx += x * x; sxy += x * y; sx += x; syy += y * y; sy += y;
            bxX += x * to[i].X; byX += y * to[i].X; b1X += to[i].X;
            bxY += x * to[i].Y; byY += y * to[i].Y; b1Y += to[i].Y;
        }
        double[,] a = { { sxx, sxy, sx }, { sxy, syy, sy }, { sx, sy, s1 } };
        if (Solve3(a, new[] { bxX, byX, b1X }) is not { } cx || Solve3(a, new[] { bxY, byY, b1Y }) is not { } cy)
            return null;
        // Vector2.Transform(p, m) = (x·M11 + y·M21 + M31, x·M12 + y·M22 + M32).
        return new Matrix3x2((float)cx[0], (float)cy[0], (float)cx[1], (float)cy[1], (float)cx[2], (float)cy[2]);
    }

    private static double[]? Solve3(double[,] m, double[] b)
    {
        double Det(double[,] a) =>
            a[0, 0] * (a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1])
            - a[0, 1] * (a[1, 0] * a[2, 2] - a[1, 2] * a[2, 0])
            + a[0, 2] * (a[1, 0] * a[2, 1] - a[1, 1] * a[2, 0]);
        double det = Det(m);
        if (Math.Abs(det) < 1e-9)
            return null;
        var result = new double[3];
        for (int c = 0; c < 3; c++)
        {
            var copy = (double[,])m.Clone();
            for (int r = 0; r < 3; r++)
                copy[r, c] = b[r];
            result[c] = Det(copy) / det;
        }
        return result;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Cutting across a piece, keeping it sewn

    /// <summary>
    /// Cuts one piece along the straight line through <paramref name="a"/> and <paramref name="b"/> (local cm), as
    /// part of the open undo step, and keeps everything sewn: the parts are sewn to each other along the cut, and a
    /// seam on an edge the cut divided is sewn again part by part (dividing the edge it was sewn to at the matching
    /// place). Draped pieces stay draped. Returns the parts, the original piece first.
    /// </summary>
    private List<PatternPiece> CutAcross(string pieceId, Vector2 a, Vector2 b)
    {
        var garment = Document.GarmentOfPiece(pieceId) ?? throw new ArgumentException($"Piece '{pieceId}' not found.");
        var piece = garment.FindPiece(pieceId)!;
        var plan = Cut.Plan(piece, a, b, out var why) ?? throw new ArgumentException(why ?? $"The line does not cut across {piece.Name}.");
        var old = piece.Clone();
        var oldSeams = garment.Seams.Where(s => s.A.PieceId == pieceId || s.B.PieceId == pieceId)
            .Select(s => new Seam { Id = s.Id, A = new EdgeRef(s.A.PieceId, s.A.Edge), B = new EdgeRef(s.B.PieceId, s.B.Edge), Reversed = s.Reversed })
            .ToList();
        var parts = ApplyCuts(new Dictionary<string, (PatternPiece Piece, Garment Garment, Cut.Result Result)>
        {
            [pieceId] = (piece, garment, plan),
        }, Lang.T("Cut band across")).Pieces;

        var before = MeshStates(new[] { garment });
        History.Execute(Lang.T("Cut band across"), doc =>
        {
            var g = doc.FindGarment(garment.Id)!;
            // Every dropped seam's two sides as parts, by their start points (edge numbers shift as edges are divided).
            var dropped = oldSeams.Where(s => !g.Seams.Any(x => x.Id == s.Id))
                .Select(s => (Seam: s, A: SideParts(g, old, parts, s.A), B: SideParts(g, old, parts, s.B)))
                .ToList();
            foreach (var (seam, sideA, sideB) in dropped)
                Resew(g, seam, sideA, sideB);
            SewAlongCut(g, parts, old, a, b);
            CarryMeshes(new[] { g }, before, new Dictionary<string, Func<Vector2, Vector2>>(), null, new List<string>(), new List<string>());
        });
        return parts;
    }

    /// <summary>Part of an edge that was one edge before a cut: the edge now starting at <see cref="Start"/>, covering F0 to F1 of the old one.</summary>
    private sealed class SidePart
    {
        public required PatternPiece Piece { get; init; }
        public required PatternPoint Start { get; init; }
        public float F0 { get; set; }
        public float F1 { get; set; }
        public bool Flipped { get; init; }
    }

    private static List<SidePart> SideParts(Garment garment, PatternPiece old, List<PatternPiece> parts, EdgeRef side)
    {
        if (side.PieceId != old.Id || parts.All(p => p.Id != old.Id))
        {
            var piece = garment.FindPiece(side.PieceId)!;
            return new List<SidePart> { new() { Piece = piece, Start = piece.PointAt(side.Edge), F0 = 0, F1 = 1 } };
        }
        var poly = Outline.FlattenEdge(old, side.Edge);
        var found = new List<SidePart>();
        foreach (var part in parts)
        {
            for (int e = 0; e < part.EdgeCount; e++)
            {
                var (f0, d0) = FractionOn(poly, Outline.EdgeStart(part, e));
                var (f1, d1) = FractionOn(poly, Outline.EdgeEnd(part, e));
                var (_, dm) = FractionOn(poly, Outline.EdgePoint(part, e, 0.5f));
                if (d0 > 0.05f || d1 > 0.05f || dm > 0.2f || MathF.Abs(f1 - f0) < 1e-3f)
                    continue;
                found.Add(new SidePart { Piece = part, Start = part.PointAt(e), F0 = MathF.Min(f0, f1), F1 = MathF.Max(f0, f1), Flipped = f1 < f0 });
            }
        }
        return found.OrderBy(p => p.F0).ToList();
    }

    private static int EdgeNumber(PatternPiece piece, PatternPoint start)
    {
        int i = 0;
        foreach (var point in piece.AllPoints())
        {
            if (ReferenceEquals(point, start))
                return i;
            i++;
        }
        return -1;
    }

    /// <summary>Sews the parts of a seam's two sides to each other, dividing either side where only the other one is.</summary>
    private static void Resew(Garment garment, Seam seam, List<SidePart> sideA, List<SidePart> sideB)
    {
        if (sideA.Count == 0 || sideB.Count == 0)
            return;
        // Sewn start-to-end, a fraction f along A meets 1 - f along B; reversed, f meets f.
        float Across(float f) => seam.Reversed ? f : 1 - f;
        float lengthA = sideA.Sum(p => Outline.EdgeLength(p.Piece, EdgeNumber(p.Piece, p.Start)));
        float tolerance = 0.5f / MathF.Max(lengthA, 1e-3f);
        var breaksA = sideA.Skip(1).Select(p => p.F0).ToList();
        var breaksB = sideB.Skip(1).Select(p => Across(p.F0)).ToList();
        foreach (float f in breaksA.Where(f => !breaksB.Any(g => MathF.Abs(f - g) <= tolerance)).ToList())
            Divide(garment, sideB, Across(f));
        foreach (float g in breaksB.Where(g => !breaksA.Any(f => MathF.Abs(f - g) <= tolerance)).ToList())
            Divide(garment, sideA, g);

        bool first = true;
        foreach (var partA in sideA)
        {
            SidePart? match = null;
            float best = 0;
            foreach (var partB in sideB)
            {
                float lo = MathF.Min(Across(partB.F0), Across(partB.F1)), hi = MathF.Max(Across(partB.F0), Across(partB.F1));
                float overlap = MathF.Min(hi, partA.F1) - MathF.Max(lo, partA.F0);
                if (overlap > best)
                    (match, best) = (partB, overlap);
            }
            if (match == null)
                continue;
            int edgeA = EdgeNumber(partA.Piece, partA.Start), edgeB = EdgeNumber(match.Piece, match.Start);
            if (edgeA < 0 || edgeB < 0)
                continue;
            garment.Seams.Add(new Seam
            {
                Id = first ? seam.Id : Document.NewId(),
                A = new EdgeRef(partA.Piece.Id, edgeA),
                B = new EdgeRef(match.Piece.Id, edgeB),
                Reversed = seam.Reversed ^ partA.Flipped ^ match.Flipped,
            });
            first = false;
        }
    }

    /// <summary>Divides the part of a side that fraction <paramref name="f"/> (of the old edge) falls in.</summary>
    private static void Divide(Garment garment, List<SidePart> side, float f)
    {
        int i = side.FindIndex(p => f > p.F0 + 1e-4f && f < p.F1 - 1e-4f);
        if (i < 0)
            return;
        var part = side[i];
        int edge = EdgeNumber(part.Piece, part.Start);
        if (edge < 0)
            return;
        float relative = (f - part.F0) / (part.F1 - part.F0);
        if (part.Flipped)
            relative = 1 - relative;
        var made = PatternFolds.SplitEdge(garment, part.Piece, edge, new[] { relative }, out _);
        if (made.Length == 0)
            return;
        var middle = part.Piece.PointAt(made[0]);
        // The first edge (from the old start) covers the part nearest the edge's start: the low end unless flipped.
        var (low, high) = part.Flipped
            ? (new SidePart { Piece = part.Piece, Start = middle, F0 = part.F0, F1 = f, Flipped = true },
               new SidePart { Piece = part.Piece, Start = part.Start, F0 = f, F1 = part.F1, Flipped = true })
            : (new SidePart { Piece = part.Piece, Start = part.Start, F0 = part.F0, F1 = f },
               new SidePart { Piece = part.Piece, Start = middle, F0 = f, F1 = part.F1 });
        side[i] = low;
        side.Insert(i + 1, high);
    }

    /// <summary>Sews the parts of a cut piece to each other along the cut line.</summary>
    private static void SewAlongCut(Garment garment, List<PatternPiece> parts, PatternPiece old, Vector2 a, Vector2 b)
    {
        var u = Vector2.Normalize(b - a);
        var n = new Vector2(-u.Y, u.X);
        float Off(Vector2 p) => MathF.Abs(Vector2.Dot(p - a, n));
        var oldEdges = Enumerable.Range(0, old.EdgeCount).Select(e => Outline.FlattenEdge(old, e)).ToList();
        var cutEdges = new List<(PatternPiece Piece, int Edge, float Lo, float Hi)>();
        foreach (var part in parts)
        {
            for (int e = 0; e < part.EdgeCount; e++)
            {
                if (Outline.IsCurved(part, e))
                    continue;
                var s = Outline.EdgeStart(part, e);
                var t = Outline.EdgeEnd(part, e);
                if (Off(s) > 0.02f || Off(t) > 0.02f)
                    continue;
                var mid = (s + t) / 2;
                if (oldEdges.Any(poly => FractionOn(poly, mid).Distance < 0.02f))
                    continue;   // an old edge that happened to lie on the line
                float ps = Vector2.Dot(s - a, u), pt = Vector2.Dot(t - a, u);
                cutEdges.Add((part, e, MathF.Min(ps, pt), MathF.Max(ps, pt)));
            }
        }
        for (int i = 0; i < cutEdges.Count; i++)
        {
            for (int j = i + 1; j < cutEdges.Count; j++)
            {
                var (p, e, lo, hi) = cutEdges[i];
                var (q, f, lo2, hi2) = cutEdges[j];
                if (p.Id == q.Id || MathF.Min(hi, hi2) - MathF.Max(lo, lo2) < 0.1f)
                    continue;
                if (garment.Seams.Any(s => s.A.Matches(p.Id, e) || s.B.Matches(p.Id, e) || s.A.Matches(q.Id, f) || s.B.Matches(q.Id, f)))
                    continue;
                // Both outlines run the same way round, so along the cut they walk opposite ways: start meets end.
                garment.Seams.Add(new Seam { A = new EdgeRef(p.Id, e), B = new EdgeRef(q.Id, f), Reversed = false });
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Turning a piece in the pattern

    /// <summary>The direction a piece is longest in (its outline's principal axis), in degrees from +X, -90 to 90.</summary>
    private static float PrincipalAngle(PatternPiece piece)
    {
        var points = Outline.Flatten(piece);
        var c = points.Aggregate(Vector2.Zero, (s, p) => s + p) / points.Count;
        float xx = 0, xy = 0, yy = 0;
        foreach (var p in points)
        {
            var d = p - c;
            xx += d.X * d.X;
            xy += d.X * d.Y;
            yy += d.Y * d.Y;
        }
        float angle = 0.5f * MathF.Atan2(2 * xy, xx - yy) * 180f / MathF.PI;
        return angle > 90 ? angle - 180 : angle <= -90 ? angle + 180 : angle;
    }

    /// <summary>
    /// Turns a piece's pattern about its centre (degrees, anticlockwise) without moving its cloth in 3D: its current
    /// shape (draped, or as arranged) becomes its drape on the turned mesh, and creases and pins go with it.
    /// </summary>
    private void TurnKeepingShape(Document doc, PatternPiece piece, float degrees)
    {
        var garment = doc.GarmentOfPiece(piece.Id)!;
        var mesh = MeshFor(garment).Find(piece.Id) ?? throw new ArgumentException($"{piece.Name} has no mesh.");
        var positions = Mesher.CurrentPositions(piece, mesh);
        var state = PieceState.Of(piece, mesh) with { Drape = positions };
        var (min, max) = Outline.Bounds(piece);
        var centre = (min + max) / 2;
        float r = degrees * MathF.PI / 180f;
        var forward = Matrix3x2.CreateRotation(r, centre);
        var back = Matrix3x2.CreateRotation(-r, centre);
        foreach (var point in piece.AllPoints())
        {
            point.Position = Vector2.Transform(point.Position, forward);
            if (point.Curve is { } c)
                point.Curve = Vector2.Transform(c, forward);
        }
        PatternFolds.TransformLines(piece, p => Vector2.Transform(p, forward));
        piece.Uv.Rotation += degrees;
        CarryMeshes(new[] { garment }, new Dictionary<string, PieceState> { [piece.Id] = state },
            new Dictionary<string, Func<Vector2, Vector2>> { [piece.Id] = p => Vector2.Transform(p, back) }, null, new List<string>(), new List<string>());
    }
}
