namespace VertexAutoTrade.Core.Liquidity;

/// <summary>Pure functions over closed 4-hour candles. Demo, replay and tests share them.</summary>
public static class LiquidityRules
{
    public const int BarsPerDay = 6;

    /// <summary>Reads the candle at index <paramref name="i"/>. Null while history is too short.</summary>
    public static CoinRead? Read(string symbol, IReadOnlyList<Bar4> b, int i, LiquidityOptions o)
    {
        int look = o.LevelDays * BarsPerDay, atrN = o.AtrDays * BarsPerDay;
        if (i < Math.Max(look, atrN)) return null;
        decimal hi = decimal.MinValue, lo = decimal.MaxValue, tr = 0;
        for (int k = i - look; k < i; k++) { hi = Math.Max(hi, b[k].High); lo = Math.Min(lo, b[k].Low); }
        for (int k = i - atrN + 1; k <= i; k++)
            tr += Math.Max(b[k].High - b[k].Low, Math.Max(Math.Abs(b[k].High - b[k - 1].Close), Math.Abs(b[k].Low - b[k - 1].Close)));
        var c = b[i];
        return new CoinRead
        {
            Symbol = symbol, Close = c.Close, PoolHigh = hi, PoolLow = lo,
            Atr = tr / atrN * (decimal)Math.Sqrt(BarsPerDay),
            Event = c.Close > hi ? LiquidityEvent.BreakUp : c.Close < lo ? LiquidityEvent.BreakDown
                  : c.High > hi ? LiquidityEvent.SweepHigh : c.Low < lo ? LiquidityEvent.SweepLow : LiquidityEvent.None,
        };
    }

    /// <summary>+1 while BTC closes above its long mean, −1 below, 0 without enough history.</summary>
    public static int Regime(IReadOnlyList<Bar4> btc, int i, LiquidityOptions o)
    {
        int n = Math.Min(o.RegimeDays * BarsPerDay, i + 1);
        if (n < o.RegimeDays * BarsPerDay / 2) return 0;
        decimal s = 0;
        for (int k = i - n + 1; k <= i; k++) s += btc[k].Close;
        return btc[i].Close > s / n ? 1 : -1;
    }
}
