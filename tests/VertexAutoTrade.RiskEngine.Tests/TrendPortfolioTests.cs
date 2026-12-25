using System.Text.Json;
using FluentAssertions;
using VertexAutoTrade.Core.Trend;
using VertexAutoTrade.NewsMacro;
using Xunit;

namespace VertexAutoTrade.RiskEngine.Tests;

public class TrendPortfolioTests
{
    private static readonly DateTime T = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A path with a steady drift and a fixed zig-zag, so volatility is never zero.</summary>
    private static List<DayBar> Path(double drift, int n = 200, double phase = 0)
    {
        var l = new List<DayBar>();
        double p = 100;
        for (int i = 0; i < n; i++)
        {
            p *= 1 + drift + 0.02 * Math.Sin(i * 1.7 + phase);
            l.Add(new DayBar(T.AddDays(i), (decimal)p));
        }
        return l;
    }

    private static TrendOptions Opt(params string[] s) => new() { Symbols = s };
    private static Dictionary<string, decimal> Px(Dictionary<string, List<DayBar>> d) => d.ToDictionary(k => k.Key, k => k.Value[^1].Close);

    [Fact]
    public void Uptrend_is_bought_and_downtrend_is_sold_at_half_size()
    {
        var o = Opt("UP", "DN");
        var t = TrendRules.Targets(new Dictionary<string, List<DayBar>> { ["UP"] = Path(0.01), ["DN"] = Path(-0.01, phase: 1) }, new Dictionary<string, double>(), o);
        t.Single(x => x.Symbol == "UP").Weight.Should().BePositive();
        t.Single(x => x.Symbol == "DN").Weight.Should().BeNegative();
        t[0].Weight.Should().BeGreaterThan(-t[1].Weight);
    }

    [Fact]
    public void Caps_hold_however_calm_the_market_is()
    {
        var o = Opt("A", "B"); o.TargetVol = 5;
        var t = TrendRules.Targets(new Dictionary<string, List<DayBar>> { ["A"] = Path(0.01), ["B"] = Path(0.01, phase: 2) }, new Dictionary<string, double>(), o);
        t.Should().OnlyContain(x => Math.Abs(x.Weight) <= o.MaxPerCoin + 1e-9);
        t.Sum(x => Math.Abs(x.Weight)).Should().BeLessThanOrEqualTo(o.MaxGross + 1e-9);
    }

    [Fact]
    public void Too_little_history_means_no_position()
        => TrendRules.Targets(new Dictionary<string, List<DayBar>> { ["A"] = Path(0.01, 60) }, new Dictionary<string, double>(), Opt("A")).Should().BeEmpty();

    [Fact]
    public void A_daily_bar_is_acted_on_once()
    {
        var d = new Dictionary<string, List<DayBar>> { ["A"] = Path(0.01) };
        var b = TrendBook.Start(1000m, Opt("A"), T);
        b.OnDailyClose(d, Px(d), T, T).Should().BeTrue();
        int n = b.Fills.Count;
        b.OnDailyClose(d, Px(d), T, T).Should().BeFalse();
        b.Fills.Should().HaveCount(n).And.NotBeEmpty();
    }

    [Fact]
    public void Money_adds_up_after_a_round_trip()
    {
        var d = new Dictionary<string, List<DayBar>> { ["A"] = Path(0.01) };
        var px = Px(d);
        var b = TrendBook.Start(1000m, Opt("A"), T);
        b.OnDailyClose(d, px, T, T);
        decimal qty = b.Positions[0].Qty, entry = px["A"], exit = entry * 1.1m;
        b.CloseAll(new Dictionary<string, decimal> { ["A"] = exit }, T, "test");
        b.Positions.Should().BeEmpty();
        b.Balance.Should().BeApproximately(1000m + qty * (exit - entry) - qty * (entry + exit) * 0.001m, 0.000001m);
    }

    [Fact]
    public void Drawdown_limit_closes_everything_and_stays_closed()
    {
        var d = new Dictionary<string, List<DayBar>> { ["A"] = Path(0.01) };
        var b = TrendBook.Start(1000m, Opt("A"), T);
        b.OnDailyClose(d, Px(d), T, T);
        b.Options.KillDrawdown = 0.05m;
        b.CheckKill(new Dictionary<string, decimal> { ["A"] = Px(d)["A"] * 0.3m }, T).Should().BeTrue();
        b.Halted.Should().BeTrue();
        b.Positions.Should().BeEmpty();
        b.OnDailyClose(d, Px(d), T.AddDays(1), T).Should().BeFalse();
    }

    [Fact]
    public void Book_survives_a_restart()
    {
        var d = new Dictionary<string, List<DayBar>> { ["A"] = Path(0.01) };
        var b = TrendBook.Start(1000m, Opt("A"), T);
        b.OnDailyClose(d, Px(d), T, T);
        var c = JsonSerializer.Deserialize<TrendBook>(JsonSerializer.Serialize(b))!;
        c.Equity(Px(d)).Should().Be(b.Equity(Px(d)));
        c.Options.Symbols.Should().Equal("A");
        c.Options.Lookbacks.Should().Equal(20, 40, 80);
    }

    [Fact]
    public void Macro_times_follow_US_daylight_saving()
    {
        DateTime At(string n, int m) => MacroSchedule.All.Single(e => e.Name == n && e.Utc.Year == 2027 && e.Utc.Month == m).Utc;
        At("FOMC", 1).Should().Be(new DateTime(2027, 1, 27, 19, 0, 0));
        At("FOMC", 3).Should().Be(new DateTime(2027, 3, 17, 18, 0, 0));
        At("CPI", 3).Should().Be(new DateTime(2027, 3, 10, 13, 30, 0));
        At("NFP", 11).Should().Be(new DateTime(2027, 11, 5, 12, 30, 0));
        At("FOMC", 11).Should().Be(new DateTime(2027, 11, 17, 19, 0, 0));
        MacroSchedule.All.Count(e => e.Name == "FOMC" && e.Utc.Year == 2027).Should().Be(7);
        new CalendarMacroGuard().Evaluate(At("CPI", 1)).Allowed.Should().BeFalse();
    }
}
