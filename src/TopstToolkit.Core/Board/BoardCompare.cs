namespace TopstToolkit.Core.Board;

/// <summary>One line of a comparison: a box of each side that are the same thing, or a box only one side found.</summary>
/// <param name="Overlap">How much the two overlap (intersection over union); 0 when one is missing.</param>
public sealed record BoardBoxPair(BoardBox? Mine, BoardBox? Other, double Overlap)
{
    /// <summary>Both sides found it, with scores no further apart than <see cref="BoardCompare.MaxScorePoints"/>.</summary>
    public bool Same => Mine is not null && Other is not null && Math.Abs(Mine.Score - Other.Score) * 100 <= BoardCompare.MaxScorePoints;
}

/// <summary>The boxes of two runs of one picture, paired: mine best first, then what only the other side found.</summary>
public sealed record BoardBoxComparison(IReadOnlyList<BoardBoxPair> Pairs)
{
    /// <summary>Every box has its partner, and the partners' scores agree. Two runs that found nothing are the same too.</summary>
    public bool Same => Pairs.All(p => p.Same);
}

/// <summary>
/// What two runs of one picture on the board found, side by side (보드 › 실행, "기본 실행과 비교": ONNX Runtime against
/// the app's runner). Boxes pair up by class and place, the best first: each takes the box of the other side that it
/// overlaps most, when that is at least <see cref="MinOverlap"/> and nobody took it before. The same numbers decide
/// "PC 결과와 비교".
/// </summary>
public static class BoardCompare
{
    /// <summary>Two boxes of one class are the same thing when they overlap at least this much (intersection over union).</summary>
    public const double MinOverlap = 0.45;

    /// <summary>Two results say the same when their scores are no further apart than this, in percent points.</summary>
    public const double MaxScorePoints = 1.0;

    public static BoardBoxComparison Boxes(IReadOnlyList<BoardBox> mine, IReadOnlyList<BoardBox> other)
    {
        var taken = new HashSet<BoardBox>(ReferenceEqualityComparer.Instance);
        var pairs = new List<BoardBoxPair>();
        foreach (var box in mine.OrderByDescending(b => b.Score))
        {
            BoardBox? match = null;
            var best = 0.0;
            foreach (var candidate in other)
            {
                if (candidate.ClassNumber != box.ClassNumber || taken.Contains(candidate))
                    continue;
                var overlap = Overlap(box, candidate);
                if (overlap >= MinOverlap && overlap > best)
                    (match, best) = (candidate, overlap);
            }
            if (match is not null)
                taken.Add(match);
            pairs.Add(new BoardBoxPair(box, match, best));
        }
        pairs.AddRange(other.Where(b => !taken.Contains(b)).Select(b => new BoardBoxPair(null, b, 0)));
        return new BoardBoxComparison(pairs);
    }

    /// <summary>Intersection over union of two boxes; 0 when they do not touch.</summary>
    public static double Overlap(BoardBox a, BoardBox b)
    {
        var w = Math.Min(a.X2, b.X2) - Math.Max(a.X1, b.X1);
        var h = Math.Min(a.Y2, b.Y2) - Math.Max(a.Y1, b.Y1);
        if (w <= 0 || h <= 0)
            return 0;
        var inter = w * h;
        return inter / ((a.X2 - a.X1) * (a.Y2 - a.Y1) + (b.X2 - b.X1) * (b.Y2 - b.Y1) - inter);
    }
}
