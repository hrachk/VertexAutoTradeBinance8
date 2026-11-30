using System.Text.Json;
using FluentAssertions;
using VertexAutoTrade.Core.Grid;
using Xunit;

namespace VertexAutoTrade.RiskEngine.Tests;

public class GridTests
{
    private static readonly DateTime T = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static GridOptions Neutral() => new()
    {
        Mode = GridMode.Neutral, AutoBias = false, LevelsPerSide = 6, AtrStepMult = 2m,
        StopBufferSteps = 2m, RiskBudgetPct = 0.10m, Leverage = 5m,
    };

    private static GridPlan Plan(GridOptions o) => GridPlanner.Build(o, 100m, 0.005m, 1000m, out _)!;

    [Fact]
    public void Plan_sizes_orders_so_the_stop_loses_the_risk_budget()
    {
        var p = Plan(Neutral());
        p.StepPct.Should().BeApproximately(0.01m, 0.0001m);       // 2 × ATR 0.5%
        p.WorstCaseLoss.Should().BeApproximately(100m, 0.5m);     // 10% of 1000
        p.Slots.Should().HaveCount(12);
        p.LongStop.Should().BeLessThan(p.Slots.Where(s => s.IsLong).Min(s => s.OpenPrice));
        p.ShortStop.Should().BeGreaterThan(p.Slots.Where(s => !s.IsLong).Max(s => s.OpenPrice));
    }

    [Fact]
    public void Liquidation_sits_beyond_both_stops_at_5x()
    {
        var p = Plan(Neutral());
        p.LiquidationLong.Should().BeLessThan(p.LongStop);
        p.LiquidationShort.Should().BeGreaterThan(p.ShortStop);
        p.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void A_dip_and_recovery_is_one_cycle_worth_step_minus_fees()
    {
        var o = Neutral();
        var p = Plan(o);
        var bot = new GridBot(p);
        bot.OnPath(new[] { 100m, 98.9m }, T, o);
        bot.Plan.Slots.Count(s => s.Filled).Should().Be(1);
        bot.OnPath(new[] { 98.9m, 100.2m }, T, o);
        bot.Cycles.Should().Be(1);
        bot.HasOpenLots.Should().BeFalse();
        bot.RealizedPnl.Should().BeApproximately(p.ProfitPerCycle, 0.01m);
    }

    [Fact]
    public void A_rally_opens_shorts_that_cover_on_the_way_back()
    {
        var o = Neutral();
        var bot = new GridBot(Plan(o));
        bot.OnPath(new[] { 100m, 102.5m, 99.5m }, T, o);
        bot.Cycles.Should().Be(2);
        bot.HasOpenLots.Should().BeFalse();
    }

    [Fact]
    public void A_crash_hits_the_stop_and_never_loses_more_than_planned()
    {
        var o = Neutral();
        var p = Plan(o);
        var bot = new GridBot(p);
        bot.OnPath(new[] { 100m, 80m }, T, o).Should().BeTrue();
        bot.StoppedOut.Should().BeTrue();
        bot.HasOpenLots.Should().BeFalse();
        bot.RealizedPnl.Should().BeLessThan(0m).And.BeGreaterThanOrEqualTo(-p.WorstCaseLoss);
    }

    [Fact]
    public void A_paused_grid_opens_nothing()
    {
        var o = Neutral();
        var bot = new GridBot(Plan(o)) { OpeningEnabled = false };
        bot.OnPath(new[] { 100m, 97m }, T, o);
        bot.HasOpenLots.Should().BeFalse();
    }

    [Fact]
    public void Uptrend_builds_a_long_only_grid()
    {
        var bars = new List<HourBar>();
        decimal px = 100m;
        for (int i = 0; i < 260; i++)
        {
            decimal c = 100m + i * 0.05m + (decimal)Math.Sin(i / 2.0) * 0.8m;
            bars.Add(new HourBar(T.AddHours(i), px, Math.Max(px, c) + 0.2m, Math.Min(px, c) - 0.2m, c));
            px = c;
        }
        var ctl = new GridController { Symbol = "UP", Capital = 1000m, Options = new GridOptions() };
        ctl.OnHourBar(bars, T.AddHours(260));
        ctl.ActiveMode.Should().Be(GridMode.Long);
        ctl.Bot!.Plan.Slots.Should().OnlyContain(s => s.IsLong);
    }

    [Fact]
    public void Controller_state_survives_a_json_round_trip()
    {
        var bars = new List<HourBar>();
        decimal px = 100m;
        for (int i = 0; i < 260; i++)
        {
            decimal c = 100m + (decimal)Math.Sin(i / 3.0) * 1.2m;
            bars.Add(new HourBar(T.AddHours(i), px, Math.Max(px, c) + 0.3m, Math.Min(px, c) - 0.3m, c));
            px = c;
        }
        var ctl = new GridController { Symbol = "X", Capital = 1000m, PeakEquity = 1000m, Options = new GridOptions() };
        ctl.OnHourBar(bars, T.AddHours(260));
        ctl.Status.Should().Be(GridStatus.Running);
        ctl.OnPath(new[] { ctl.LastPrice, ctl.LastPrice * 0.97m, ctl.LastPrice * 1.03m }, T.AddHours(261));

        var back = JsonSerializer.Deserialize<GridController>(JsonSerializer.Serialize(ctl))!;
        back.Status.Should().Be(ctl.Status);
        back.Bot!.Plan.Slots.Count(s => s.Filled).Should().Be(ctl.Bot!.Plan.Slots.Count(s => s.Filled));
        back.Equity(ctl.LastPrice).Should().BeApproximately(ctl.Equity(ctl.LastPrice), 0.0001m);
    }
}
