using VertexAutoTrade.Core.Liquidity;

namespace VertexAutoTrade.Core.Analysis;

public readonly record struct Candle(long OpenTime, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume);

/// <summary>Direction of one timeframe: +1 up, −1 down, 0 mixed.</summary>
public sealed record FrameRead(string Name, int Trend, double Rsi);

public enum Tone { Neutral, Good, Bad, Warn }

public sealed record Note(Tone Tone, string Text);

/// <summary>Everything the Analysis panel shows for one symbol, in words a beginner can act on.</summary>
public sealed record Brief
{
    public string Symbol { get; init; } = "";
    public decimal Price { get; init; }
    public IReadOnlyList<FrameRead> Frames { get; init; } = [];
    /// <summary>−100 all sellers … +100 all buyers, longer timeframes weigh more.</summary>
    public int Bias { get; init; }
    public string Headline { get; init; } = "";
    public CoinRead? Pools { get; init; }
    /// <summary>Average daily range in percent of price.</summary>
    public decimal DayRangePct { get; init; }
    /// <summary>Volatility now against its own recent average, 1 = usual.</summary>
    public decimal Heat { get; init; }
    /// <summary>Volume of the last closed hour against the previous 20, 1 = usual.</summary>
    public decimal VolumeRatio { get; init; }
    public IReadOnlyList<Note> Notes { get; init; } = [];
}

public static class BriefRules
{
    private static readonly Dictionary<string, int> Weight = new() { ["15m"] = 1, ["1h"] = 2, ["4h"] = 3, ["1d"] = 3 };

    public static double Ema(IReadOnlyList<Candle> c, int n)
    {
        double k = 2.0 / (n + 1), v = (double)c[0].Close;
        for (int i = 1; i < c.Count; i++) v = (double)c[i].Close * k + v * (1 - k);
        return v;
    }

    public static double Rsi(IReadOnlyList<Candle> c, int n = 14)
    {
        if (c.Count <= n) return 50;
        double g = 0, l = 0;
        for (int i = 1; i < c.Count; i++)
        {
            double d = (double)(c[i].Close - c[i - 1].Close), up = Math.Max(d, 0), dn = Math.Max(-d, 0);
            if (i <= n) { g += up / n; l += dn / n; } else { g = (g * (n - 1) + up) / n; l = (l * (n - 1) + dn) / n; }
        }
        return g + l == 0 ? 50 : 100 * g / (g + l);
    }

    /// <summary>Up when price &gt; EMA21 &gt; EMA55, down when the order is reversed, otherwise mixed.</summary>
    public static FrameRead? Frame(string name, IReadOnlyList<Candle> c)
    {
        if (c.Count < 56) return null;
        double e21 = Ema(c, 21), e55 = Ema(c, 55), p = (double)c[^1].Close;
        return new FrameRead(name, p > e21 && e21 > e55 ? 1 : p < e21 && e21 < e55 ? -1 : 0, Rsi(c));
    }

    private static decimal Range(IReadOnlyList<Candle> c, int from, int to)
    {
        decimal s = 0;
        for (int i = from; i < to; i++) s += Math.Max(c[i].High - c[i].Low, Math.Max(Math.Abs(c[i].High - c[i - 1].Close), Math.Abs(c[i].Low - c[i - 1].Close)));
        return s / (to - from);
    }

    /// <param name="frames">Candles by timeframe name; the last candle of each may still be forming.</param>
    /// <param name="funding">Current funding rate, 0.0001 = 0.01% per interval. Null when unknown.</param>
    public static Brief? Build(string symbol, decimal price, IReadOnlyDictionary<string, IReadOnlyList<Candle>> frames, decimal? funding)
    {
        if (price <= 0) return null;
        var reads = new[] { "15m", "1h", "4h", "1d" }.Select(n => frames.TryGetValue(n, out var c) ? Frame(n, c) : null).OfType<FrameRead>().ToList();
        if (reads.Count == 0) return null;
        int total = reads.Sum(r => Weight[r.Name]), bias = (int)Math.Round(100.0 * reads.Sum(r => r.Trend * Weight[r.Name]) / total);

        CoinRead? pools = null;
        if (frames.TryGetValue("4h", out var h4) && h4.Count > 2)
        {
            // The forming candle has not closed: a break counts only on a close.
            var bars = h4.Select(x => new Bar4(DateTimeOffset.FromUnixTimeMilliseconds(x.OpenTime).UtcDateTime, x.Open, x.High, x.Low, x.Close)).ToList();
            pools = LiquidityRules.Read(symbol, bars, bars.Count - 2, new LiquidityOptions());
        }

        decimal heat = 1, vol = 1;
        if (frames.TryGetValue("1h", out var h1) && h1.Count > 60)
        {
            int e = h1.Count - 1;
            decimal usual = Range(h1, Math.Max(1, e - 120), e), usualVol = h1.Skip(e - 21).Take(20).Average(x => x.Volume);
            if (usual > 0) heat = Range(h1, e - 8, e) / usual;
            if (usualVol > 0) vol = h1[e - 1].Volume / usualVol;
        }

        int up = reads.Count(r => r.Trend > 0), dn = reads.Count(r => r.Trend < 0);
        string who = bias >= 60 ? "Buyers are in control" : bias >= 20 ? "Buyers have the edge"
                   : bias <= -60 ? "Sellers are in control" : bias <= -20 ? "Sellers have the edge" : "No side is in control";
        string count = up == dn ? "timeframes disagree" : up > dn ? $"up on {up} of {reads.Count} timeframes" : $"down on {dn} of {reads.Count} timeframes";

        var notes = new List<Note>();
        if (pools != null)
        {
            decimal toHigh = (pools.PoolHigh / price - 1) * 100, toLow = (1 - pools.PoolLow / price) * 100;
            notes.Add(pools.Event switch
            {
                LiquidityEvent.BreakUp => new(Tone.Good, "The last 4-hour candle closed above the 20-day high. That is a confirmed breakout up."),
                LiquidityEvent.BreakDown => new(Tone.Bad, "The last 4-hour candle closed below the 20-day low. That is a confirmed breakdown."),
                LiquidityEvent.SweepHigh => new(Tone.Warn, "Price went above the 20-day high and closed back under it. Stops were taken, the breakout is not confirmed."),
                LiquidityEvent.SweepLow => new(Tone.Warn, "Price went below the 20-day low and closed back above it. Stops were taken, the breakdown is not confirmed."),
                _ when toHigh <= 0 => new(Tone.Warn, "Price is above the 20-day high now. Wait for the 4-hour candle to close there."),
                _ when toLow <= 0 => new(Tone.Warn, "Price is below the 20-day low now. Wait for the 4-hour candle to close there."),
                _ when Math.Min(toHigh, toLow) < 2 => new(Tone.Warn, toHigh < toLow
                    ? $"Only {toHigh:0.0}% to the 20-day high. A long here buys straight into the level."
                    : $"Only {toLow:0.0}% to the 20-day low. A short here sells straight into the level."),
                _ => new(Tone.Neutral, $"Inside the 20-day range: {toHigh:0.0}% to the high, {toLow:0.0}% to the low."),
            });
        }
        var rsi = reads.FirstOrDefault(r => r.Name == "4h") ?? reads[^1];
        if (rsi.Rsi >= 70) notes.Add(new(Tone.Warn, $"RSI on {rsi.Name} is {rsi.Rsi:0}: the rise is overheated, a pullback is common here."));
        else if (rsi.Rsi <= 30) notes.Add(new(Tone.Warn, $"RSI on {rsi.Name} is {rsi.Rsi:0}: the fall is stretched, a bounce is common here."));
        if (heat >= 1.5m) notes.Add(new(Tone.Warn, $"Candles are {heat:0.0} times bigger than usual. Use a smaller size or a wider stop."));
        else if (heat <= 0.6m) notes.Add(new(Tone.Neutral, "Quiet market: candles are much smaller than usual. A big move often follows such calm."));
        if (vol >= 2m) notes.Add(new(Tone.Good, $"Volume of the last hour was {vol:0.0} times the usual: the move has real money behind it."));
        else if (vol <= 0.5m) notes.Add(new(Tone.Neutral, "Volume is thin. Moves on thin volume reverse more often."));
        if (funding is { } f && Math.Abs(f) >= 0.0005m)
            notes.Add(new(Tone.Warn, f > 0 ? $"Longs pay {f * 100:0.000}% funding: too many people are already long." : $"Shorts pay {-f * 100:0.000}% funding: too many people are already short."));

        return new Brief
        {
            Symbol = symbol, Price = price, Frames = reads, Bias = bias, Headline = $"{who}, {count}.", Pools = pools,
            DayRangePct = pools != null ? pools.Atr / price * 100 : 0, Heat = heat, VolumeRatio = vol, Notes = notes,
        };
    }

    /// <summary>Checks one trade idea against the market. Every line says what was checked and how it came out.</summary>
    public static IReadOnlyList<Note> Check(Brief b, bool isLong, decimal entry, decimal stop, decimal target, bool expired)
    {
        var r = new List<Note>();
        if (expired) r.Add(new(Tone.Bad, "The signal has expired. Its prices belong to an older market."));
        int side = isLong ? 1 : -1;
        r.Add(b.Bias * side >= 20 ? new(Tone.Good, "Goes with the trend.") : b.Bias * side <= -20 ? new(Tone.Bad, "Goes against the trend.") : new(Tone.Neutral, "The trend is mixed and gives no support."));
        decimal risk = isLong ? entry - stop : stop - entry, gain = isLong ? target - entry : entry - target;
        if (stop <= 0) r.Add(new(Tone.Bad, "No stop loss is set."));
        else if (risk <= 0) r.Add(new(Tone.Bad, "The stop is on the wrong side of the entry."));
        else
        {
            if (target > 0 && gain > 0)
            {
                decimal rr = gain / risk;
                r.Add(new(rr >= 1.5m ? Tone.Good : rr >= 1 ? Tone.Neutral : Tone.Bad, $"Can win {rr:0.0} for every 1 risked."));
            }
            decimal drift = (b.Price - entry) * side / risk;
            if (drift >= 0.5m) r.Add(new(Tone.Bad, $"Price has already moved {drift:0.0} risks in this direction. Entering now is late."));
            else if (drift <= -1) r.Add(new(Tone.Bad, "Price is already past the stop."));
            if (b.DayRangePct > 0 && risk / entry * 100 < b.DayRangePct * 0.15m) r.Add(new(Tone.Warn, "The stop is very tight for this coin. Ordinary noise can hit it."));
        }
        if (b.Pools is { } p)
        {
            decimal room = isLong ? (p.PoolHigh / b.Price - 1) * 100 : (1 - p.PoolLow / b.Price) * 100;
            if (room is > 0 and < 1.5m) r.Add(new(Tone.Warn, $"Only {room:0.0}% of room to the 20-day {(isLong ? "high" : "low")}."));
        }
        return r;
    }
}
