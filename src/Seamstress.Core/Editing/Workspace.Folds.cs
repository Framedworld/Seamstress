using System.Numerics;
using Seamstress.Core.Model;

namespace Seamstress.Core.Editing;

// Internal lines, fold lines, darts and pleats as undoable edits (the geometry is in PatternFolds).
public sealed partial class Workspace
{
    /// <summary>
    /// Draws an internal line inside a piece (local centimetres); a fold angle above 0 makes it a fold line. Throws
    /// <see cref="ArgumentException"/> with a message for the user when it cannot be drawn there.
    /// </summary>
    public InternalLine AddInternalLine(string pieceId, IReadOnlyList<PatternPoint> points, float foldAngle = 0, bool valley = false,
        float strength = InternalLine.DefaultFoldStrength)
    {
        InternalLine? made = null;
        History.Execute(foldAngle > 0.5f ? Lang.T("Add fold line") : Lang.T("Add internal line"), doc =>
        {
            var piece = doc.FindPiece(pieceId) ?? throw new ArgumentException(Lang.T("No such piece."));
            made = PatternFolds.AddLine(piece, points, foldAngle, valley, strength);
            piece.ClearDrape();
        });
        return made!;
    }

    /// <summary>A fold line to add with <see cref="AddFoldLinesKeepingShape"/>.</summary>
    public sealed record FoldLineSpec(string PieceId, IReadOnlyList<PatternPoint> Points, float FoldAngle, bool Valley, float Strength, string? Name);

    /// <summary>
    /// Adds fold lines to draped pieces as one undo step, keeping their shape: each piece is meshed again to follow its
    /// new lines and its drape, creases and pins are carried to the new mesh through the 2D pattern (as switching quality
    /// does), so the garment folds along them when simulated on from where it is. Lines named with
    /// <paramref name="replacePrefix"/> already on those pieces are taken off first. Lines that cannot be drawn (off the
    /// piece) are skipped; returns the lines added.
    /// </summary>
    public List<InternalLine> AddFoldLinesKeepingShape(IReadOnlyList<FoldLineSpec> lines, string? replacePrefix = null, string? undoName = null)
    {
        var added = new List<InternalLine>();
        if (lines.Count == 0 && replacePrefix == null)
            return added;
        var pieceIds = lines.Select(l => l.PieceId).ToHashSet();
        ChangeMeshes(undoName ?? Lang.T("Add fold lines"), doc =>
        {
            if (replacePrefix != null)
            {
                foreach (var id in pieceIds)
                    doc.FindPiece(id)?.InternalLines.RemoveAll(l => l.Name?.StartsWith(replacePrefix, StringComparison.Ordinal) == true);
            }
            foreach (var spec in lines)
            {
                var piece = doc.FindPiece(spec.PieceId);
                if (piece == null)
                    continue;
                try
                {
                    var line = PatternFolds.AddLine(piece, spec.Points, spec.FoldAngle, spec.Valley, spec.Strength);
                    line.Name = spec.Name;
                    added.Add(line);
                }
                catch (ArgumentException)
                {
                    // Off the piece, or too short once clipped to it: left out.
                }
            }
        });
        return added;
    }

    /// <summary>Changes an internal line's fold; values left null stay as they are.</summary>
    public bool SetInternalLineFold(string pieceId, string lineId, float? foldAngle, bool? valley, float? strength)
    {
        if (Document.FindPiece(pieceId)?.InternalLines.FirstOrDefault(l => l.Id == lineId) == null)
            return false;
        History.Execute(Lang.T("Change fold line"), doc =>
        {
            var line = doc.FindPiece(pieceId)!.InternalLines.First(l => l.Id == lineId);
            if (foldAngle is { } angle && float.IsFinite(angle))
                line.FoldAngle = Math.Clamp(angle, 0, InternalLine.MaxFoldAngle);
            if (valley is { } v)
                line.Valley = v;
            if (strength is { } s && float.IsFinite(s))
                line.FoldStrength = Math.Clamp(s, 0, 1);
        }, $"fold:{pieceId}:{lineId}");
        return true;
    }

    public bool DeleteInternalLine(string pieceId, string lineId)
    {
        if (Document.FindPiece(pieceId)?.InternalLines.Any(l => l.Id == lineId) != true)
            return false;
        History.Execute(Lang.T("Delete internal line"), doc =>
        {
            var piece = doc.FindPiece(pieceId)!;
            piece.InternalLines.RemoveAll(l => l.Id == lineId);
            piece.ClearDrape();
        });
        return true;
    }

    /// <summary>Adds a dart to a piece (see <see cref="PatternFolds.AddDart"/>); throws <see cref="ArgumentException"/> when it cannot.</summary>
    public PatternFolds.DartResult AddDart(string pieceId, int edge, Vector2 legA, Vector2 legB, Vector2 apex)
    {
        PatternFolds.DartResult? result = null;
        History.Execute(Lang.T("Add dart"), doc =>
        {
            var garment = doc.GarmentOfPiece(pieceId) ?? throw new ArgumentException(Lang.T("No such piece."));
            result = PatternFolds.AddDart(garment, garment.FindPiece(pieceId)!, edge, legA, legB, apex);
        });
        return result!;
    }

    /// <summary>Adds knife pleats along an edge (see <see cref="PatternFolds.AddPleats"/>); throws <see cref="ArgumentException"/> when they do not fit.</summary>
    public PatternFolds.PleatResult AddPleats(string pieceId, int edge, float from, float to, int count, float depth,
        float foldAngle = PatternFolds.DefaultPleatFoldAngle, float strength = PatternFolds.DefaultPleatStrength, bool tack = true,
        float stitchDown = PatternFolds.DefaultPleatStitchDown)
    {
        PatternFolds.PleatResult? result = null;
        History.Execute(count == 1 ? Lang.T("Add pleat") : Lang.T("Add pleats"), doc =>
        {
            var garment = doc.GarmentOfPiece(pieceId) ?? throw new ArgumentException(Lang.T("No such piece."));
            result = PatternFolds.AddPleats(garment, garment.FindPiece(pieceId)!, edge, from, to, count, depth, foldAngle, strength, tack, stitchDown);
        });
        return result!;
    }
}
