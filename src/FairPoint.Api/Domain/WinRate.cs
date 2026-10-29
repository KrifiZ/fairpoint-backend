namespace FairPoint.Api.Domain;

public static class WinRate
{
    // Four equally weighted criteria (on topic, listening, consistency, respect), each 0-10.
    // Win rate = each person's share of the combined score; a gap under 5 points is a draw.
    public static (int APct, int BPct, bool Draw) Compute(int[] a, int[] b)
    {
        if (a.Length != 4 || b.Length != 4) throw new ArgumentException("Expected 4 criteria scores per person.");
        if (a.Concat(b).Any(s => s is < 0 or > 10)) throw new ArgumentOutOfRangeException(nameof(a), "Scores must be 0-10.");

        int sa = a.Sum(), sb = b.Sum(), total = sa + sb;
        if (total == 0) return (50, 50, true);

        var aPct = (int)Math.Round(100.0 * sa / total);
        return (aPct, 100 - aPct, Math.Abs(sa - sb) < 5);
    }
}
