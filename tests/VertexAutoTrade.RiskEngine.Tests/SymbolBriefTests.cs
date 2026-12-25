using VertexAutoTrade.Core.Analysis;
using VertexAutoTrade.Core.Liquidity;
using Xunit;

namespace VertexAutoTrade.RiskEngine.Tests;

public class SymbolBriefTests
{
    /// <summary>Candles that walk by <paramref name="step"/>; half-width 1, volume 100.</summary>
    private static List<Candle> Walk(int n, decimal start, decimal step)
        => Enumerable.Range(0, n).Select(i => { var c = start + step * i; return new Candle(i * 3_600_000L, c - step, c + 1, c - 1, c, 100); }).ToList();

    private static Dictionary<string, IReadOnlyList<Candle>> All(IReadOnlyList<Candle> c) => new() { ["15m"] = c, ["1h"] = c, ["4h"] = c, ["1d"] = c };

    [Fact]
    public void Rising_market_reads_as_buyers_on_every_timeframe()
    {
        var c = Walk(200, 100, 0.5m);
        var b = BriefRules.Build("X", c[^1].Close, All(c), null)!;
        Assert.Equal(100, b.Bias);
        Assert.Equal("Buyers are in control, up on 4 of 4 timeframes.", b.Headline);
    }

    [Fact]
    public void A_break_counts_only_when_the_four_hour_candle_has_closed()
    {
        var c = Walk(200, 100, 0m);
        c.Add(new Candle(200 * 3_600_000L, 100, 110, 100, 109, 100)); // still forming
        var b = BriefRules.Build("X", 109, All(c), null)!;
        Assert.Equal(LiquidityEvent.None, b.Pools!.Event);
        Assert.Contains(b.Notes, n => n.Text.Contains("Wait for the 4-hour candle to close"));
        c.Add(new Candle(201 * 3_600_000L, 109, 110, 108, 109, 100));
        Assert.Equal(LiquidityEvent.BreakUp, BriefRules.Build("X", 109, All(c), null)!.Pools!.Event);
    }

    [Fact]
    public void Too_little_history_gives_no_reading() => Assert.Null(BriefRules.Build("X", 100, All(Walk(30, 100, 0)), null));

    [Fact]
    public void Check_flags_a_counter_trend_late_and_expired_idea()
    {
        var c = Walk(200, 100, 0.5m);
        var b = BriefRules.Build("X", c[^1].Close, All(c), null)!;
        decimal p = b.Price;
        var good = BriefRules.Check(b, true, p, p - 5, p + 10, false);
        Assert.Contains(good, n => n.Tone == Tone.Good && n.Text == "Goes with the trend.");
        Assert.Contains(good, n => n.Text == "Can win 2.0 for every 1 risked.");
        var bad = BriefRules.Check(b, false, p, p + 5, p - 10, true);
        Assert.Contains(bad, n => n.Text == "Goes against the trend.");
        Assert.Contains(bad, n => n.Text.StartsWith("The signal has expired"));
        Assert.Contains(BriefRules.Check(b, true, p - 6, p - 11, p + 4, false), n => n.Text.Contains("Entering now is late"));
        Assert.Contains(BriefRules.Check(b, true, p, p + 5, p + 10, false), n => n.Text.Contains("wrong side"));
    }
}
