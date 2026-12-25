using System.Text.Json;
using FluentAssertions;
using VertexAutoTrade.Core.Liquidity;
using Xunit;

namespace VertexAutoTrade.RiskEngine.Tests;

public class LiquidityBookTests
{
    private static readonly DateTime T = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const string S = "BTCUSDT";

    /// <summary>A quiet range 99 to 101 whose closes creep up (or down), so the BTC regime is known.</summary>
    private static List<Bar4> Range(int n = 400, decimal creep = 0.001m)
        => Enumerable.Range(0, n).Select(i => { var c = 100m + creep * i; return new Bar4(T.AddHours(4 * i), c, c + 1m, c - 1m, c); }).ToList();

    private static List<Bar4> With(List<Bar4> b, decimal high, decimal low, decimal close)
    {
        b.Add(new Bar4(b[^1].OpenUtc.AddHours(4), b[^1].Close, high, low, close));
        return b;
    }

    private static LiquidityBook Book(decimal capital = 10000m) => LiquidityBook.Start(capital, new LiquidityOptions { Symbols = new[] { S } }, T);

    private static void Step(LiquidityBook k, List<Bar4> b, decimal? fill = null, bool late = false)
        => k.OnBar(new Dictionary<string, (IReadOnlyList<Bar4>, int)> { [S] = (b, b.Count - 1) }, b[^1].OpenUtc,
            late ? null : new Dictionary<string, decimal> { [S] = fill ?? b[^1].Close });

    [Fact]
    public void Wick_through_the_level_is_a_stop_hunt_and_is_not_traded()
    {
        var k = Book();
        Step(k, With(Range(), 104m, 99.5m, 100.5m));
        k.Positions.Should().BeEmpty();
        k.Reads[0].Verdict.Should().Be("Stop hunt, no entry");
    }

    [Fact]
    public void Close_beyond_the_level_opens_a_long_that_risks_one_percent()
    {
        var k = Book();
        Step(k, With(Range(), 103m, 100m, 102.5m));
        var p = k.Positions.Single();
        p.Side.Should().Be(1);
        (p.Qty * p.RiskDistance).Should().BeApproximately(100m, 0.01m);
    }

    [Fact]
    public void Short_needs_a_weak_BTC_and_risks_half()
    {
        var up = Book();
        Step(up, With(Range(creep: 0.02m), 107m, 60m, 104m));      // below the pool, but BTC mean is lower still
        up.Positions.Should().BeEmpty();
        var k = Book();
        Step(k, With(Range(creep: -0.001m), 100m, 96m, 97m));
        var p = k.Positions.Single();
        p.Side.Should().Be(-1);
        (-p.Qty * p.RiskDistance).Should().BeApproximately(50m, 0.01m);
    }

    [Fact]
    public void Old_or_runaway_breaks_are_skipped()
    {
        var late = Book();
        Step(late, With(Range(), 103m, 100m, 102.5m), late: true);
        late.Positions.Should().BeEmpty();
        var far = Book();
        Step(far, With(Range(), 103m, 100m, 102.5m), fill: 110m);
        far.Positions.Should().BeEmpty();
        far.Reads[0].Verdict.Should().Be("Price ran away, skipped");
    }

    [Fact]
    public void Stop_only_moves_in_favour_and_a_missed_stop_fills_at_the_stop()
    {
        var k = Book();
        var b = With(Range(), 103m, 100m, 102.5m);
        Step(k, b);
        decimal s0 = k.Positions[0].Stop;
        Step(k, With(b, 131m, 102m, 130m));
        decimal s1 = k.Positions[0].Stop;
        s1.Should().BeGreaterThan(s0);
        Step(k, With(b, 130m, 125m, 126m));
        k.Positions[0].Stop.Should().Be(s1);
        Step(k, With(b, 127m, 60m, 70m), late: true);              // PC was off: the candle settles the stop
        k.Positions.Should().BeEmpty();
        k.Trades[0].Exit.Should().BeApproximately(s1 * 0.9995m, 0.0001m);
        k.Trades[0].Why.Should().Be("Trailing stop");
        (k.Capital - k.CostsPaid + k.Trades[0].Qty * (k.Trades[0].Exit - k.Trades[0].Entry)).Should().BeApproximately(k.Balance, 0.0001m);
    }

    [Fact]
    public void Orders_under_the_exchange_minimum_are_not_faked()
    {
        var k = Book(20m);
        Step(k, With(Range(), 103m, 100m, 102.5m));
        k.Positions.Should().BeEmpty();
        k.Reads[0].Verdict.Should().Be("Order below the Binance minimum");
    }

    [Fact]
    public void Drawdown_limit_closes_everything()
    {
        var k = Book();
        Step(k, With(Range(), 103m, 100m, 102.5m));
        k.Options.KillDrawdown = 0.005m;
        k.OnPrice(new Dictionary<string, decimal> { [S] = 80m }, T.AddDays(90)).Should().BeTrue();
        k.Halted.Should().BeTrue();
        k.Positions.Should().BeEmpty();
    }

    [Fact]
    public void Book_survives_a_restart()
    {
        var k = Book();
        Step(k, With(Range(), 103m, 100m, 102.5m));
        var c = JsonSerializer.Deserialize<LiquidityBook>(JsonSerializer.Serialize(k))!;
        var px = new Dictionary<string, decimal> { [S] = 105m };
        c.Equity(px).Should().Be(k.Equity(px));
        c.Positions[0].Stop.Should().Be(k.Positions[0].Stop);
    }
}
