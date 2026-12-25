namespace VertexAutoTrade.Core.Trend;

/// <summary>
/// Pure functions: closed daily bars in, target weights out. No state, no clock, no I/O, so the
/// Demo book, the replay and the tests all run exactly the same rules.
/// </summary>
public static class TrendRules
{
    /// <summary>+1 once the last n-day extreme was a high, −1 once it was a low, 0 with too little history.</summary>
    public static int Breakout(IReadOnlyList<DayBar> bars, int n)
    {
        for (int i = bars.Count - 1; i >= n - 1; i--)
        {
            decimal hi = decimal.MinValue, lo = decimal.MaxValue;
            for (int j = i - n + 1; j <= i; j++)
            {
                if (bars[j].Close > hi) hi = bars[j].Close;
                if (bars[j].Close < lo) lo = bars[j].Close;
            }
            if (bars[i].Close >= hi) return 1;
            if (bars[i].Close <= lo) return -1;
        }
        return 0;
    }

    public static bool HasHistory(IReadOnlyList<DayBar> bars, TrendOptions o)
        => bars.Count > Math.Max(o.Lookbacks.Max(), o.CovarianceDays);

    public static double Signal(IReadOnlyList<DayBar> bars, TrendOptions o)
        => o.Lookbacks.Average(n => (double)Breakout(bars, n));

    /// <summary>Yearly volatility, exponentially weighted, bias-corrected.</summary>
    public static double Volatility(IReadOnlyList<DayBar> bars, int halfLife)
    {
        var r = Returns(bars, bars.Count - 1);
        double decay = Math.Pow(0.5, 1.0 / halfLife), w = 1, sw = 0, sw2 = 0, mean = 0;
        for (int i = r.Length - 1; i >= 0; i--, w *= decay) { sw += w; sw2 += w * w; mean += w * r[i]; }
        if (r.Length < 2) return 0;
        mean /= sw;
        double ss = 0; w = 1;
        for (int i = r.Length - 1; i >= 0; i--, w *= decay) ss += w * (r[i] - mean) * (r[i] - mean);
        return Math.Sqrt(ss / sw * (sw * sw / (sw * sw - sw2)) * 365);
    }

    /// <summary>
    /// Target weights for every coin with enough history. <paramref name="current"/> holds today's
    /// actual weights, so small differences are not traded.
    /// </summary>
    public static List<TrendTarget> Targets(
        IReadOnlyDictionary<string, List<DayBar>> data, IReadOnlyDictionary<string, double> current, TrendOptions o)
    {
        var syms = o.Symbols.Where(s => data.TryGetValue(s, out var b) && HasHistory(b, o)).ToArray();
        var res = syms.Select(s =>
        {
            var b = data[s];
            double sig = Signal(b, o);
            return new TrendTarget
            {
                Symbol = s, Signal = sig, Vol = Volatility(b, o.VolHalfLifeDays),
                FlipPrice = Flip(b, o.Lookbacks.Min()),
            };
        }).ToList();
        int n = res.Count;
        if (n == 0) return res;

        // 1. Equal risk per coin.
        var w = res.Select(t => t.Vol <= 0 ? 0 :
            (t.Signal > 0 ? t.Signal : t.Signal * o.ShortWeight) / t.Vol * o.TargetVol / Math.Sqrt(n)).ToArray();

        // 2. Scale the book to the target volatility using how the coins really move together.
        var ret = syms.Select(s => Returns(data[s], o.CovarianceDays)).ToArray();
        double var = 0;
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                var += w[i] * w[j] * Cov(ret[i], ret[j]) * 365;
        double k = var > 1e-12 ? Math.Min(o.TargetVol / Math.Sqrt(var), 3.0) : 0;

        // 3. Hard caps.
        for (int i = 0; i < n; i++) w[i] = Math.Clamp(w[i] * k, -o.MaxPerCoin, o.MaxPerCoin);
        double gross = w.Sum(Math.Abs);
        if (gross > o.MaxGross) for (int i = 0; i < n; i++) w[i] *= o.MaxGross / gross;

        // 4. Leave small differences alone.
        for (int i = 0; i < n; i++)
        {
            double have = current.TryGetValue(syms[i], out var c) ? c : 0;
            bool trade = Math.Abs(w[i] - have) > o.Buffer * Math.Max(Math.Abs(w[i]), 0.05) || Math.Sign(w[i]) != Math.Sign(have);
            res[i].Weight = trade ? w[i] : have;
        }
        return res;
    }

    /// <summary>The close beyond which the fastest window turns: the lowest recent close in an uptrend, the highest in a downtrend.</summary>
    private static decimal Flip(List<DayBar> b, int n)
    {
        var last = b.Skip(b.Count - (n - 1)).Select(x => x.Close).ToArray();
        return Breakout(b, n) > 0 ? last.Min() : last.Max();
    }

    private static double[] Returns(IReadOnlyList<DayBar> b, int n)
    {
        var r = new double[Math.Min(n, b.Count - 1)];
        for (int i = 0; i < r.Length; i++)
        {
            int j = b.Count - r.Length + i;
            r[i] = (double)(b[j].Close / b[j - 1].Close - 1m);
        }
        return r;
    }

    private static double Cov(double[] a, double[] b)
    {
        double ma = a.Average(), mb = b.Average(), s = 0;
        for (int i = 0; i < a.Length; i++) s += (a[i] - ma) * (b[i] - mb);
        return s / (a.Length - 1);
    }
}
