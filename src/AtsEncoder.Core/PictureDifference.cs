namespace AtsEncoder.Core;

/// <summary>What changed between two pictures of the same size. Differences are strengthened by a
/// fixed amount, not fitted to each picture, so a good copy looks dark and a poor one bright.</summary>
public readonly record struct PictureDifference(double ChangedShare, double Average, int Biggest)
{
    public const int Gain = 20;

    static readonly byte[] Strengthened = [.. Enumerable.Range(0, 256).Select(d => (byte)Math.Min(255, d * Gain))];

    public bool Identical => Biggest == 0;

    /// <summary>Compares two 32-bit BGRX pictures of <paramref name="length"/> bytes and writes the strengthened
    /// differences to <paramref name="result"/>: black where they are the same. The numbers are per colour value
    /// (0–255), before strengthening.</summary>
    public static PictureDifference Compute(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> result)
    {
        if (a.Length != b.Length || result.Length < a.Length || a.Length % 4 != 0) throw new ArgumentException("The pictures must be the same size.");
        Span<int> count = stackalloc int[256];
        count.Clear();
        var light = Strengthened;
        for (int i = 0; i < a.Length; i += 4)
        {
            for (int c = i; c < i + 3; c++)
            {
                int d = Math.Abs(a[c] - b[c]);
                count[d]++;
                result[c] = light[d];
            }
            result[i + 3] = 255;
        }
        long sum = 0;
        int biggest = 0;
        for (int d = 1; d < 256; d++)
            if (count[d] > 0) { sum += (long)d * count[d]; biggest = d; }
        double values = Math.Max(1, a.Length / 4 * 3.0);
        return new(biggest == 0 ? 0 : 1 - count[0] / values, sum / values, biggest);
    }
}
