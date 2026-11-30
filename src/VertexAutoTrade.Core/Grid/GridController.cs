namespace VertexAutoTrade.Core.Grid;

public readonly record struct HourBar(DateTime OpenUtc, decimal Open, decimal High, decimal Low, decimal Close);

public static class GridRegime
{
    /// <summary>Kaufman efficiency ratio: |net move| / path length. 0 = pure chop, 1 = straight line.</summary>
    public static decimal EfficiencyRatio(IReadOnlyList<HourBar> bars, int window)
    {
        if (bars.Count < window + 1) return 1m;
        int end = bars.Count - 1, start = end - window;
        decimal net = Math.Abs(bars[end].Close - bars[start].Close);
        decimal path = 0m;
        for (int i = start + 1; i <= end; i++) path += Math.Abs(bars[i].Close - bars[i - 1].Close);
        return path <= 0m ? 0m : net / path;
    }

    /// <summary>Wilder-style ATR over <paramref name="period"/> bars, as a fraction of the last close.</summary>
    public static decimal AtrPct(IReadOnlyList<HourBar> bars, int period = 14)
    {
        if (bars.Count < period + 1) return 0m;
        decimal sum = 0m;
        for (int i = bars.Count - period; i < bars.Count; i++)
        {
            var b = bars[i];
            decimal prevClose = bars[i - 1].Close;
            decimal tr = Math.Max(b.High - b.Low, Math.Max(Math.Abs(b.High - prevClose), Math.Abs(b.Low - prevClose)));
            sum += tr;
        }
        decimal last = bars[^1].Close;
        return last <= 0m ? 0m : sum / period / last;
    }

    public static decimal Ema(IReadOnlyList<HourBar> bars, int period)
    {
        if (bars.Count == 0) return 0m;
        decimal k = 2m / (period + 1), e = bars[0].Close;
        for (int i = 1; i < bars.Count; i++) e += (bars[i].Close - e) * k;
        return e;
    }

    /// <summary>+1 uptrend, −1 downtrend, 0 no clear trend (EMA fast vs slow and price vs slow).</summary>
    public static int TrendSign(IReadOnlyList<HourBar> bars, int fast, int slow)
    {
        if (bars.Count < slow) return 0;
        decimal f = Ema(bars, fast), sl = Ema(bars, slow), c = bars[^1].Close;
        if (f > sl && c > sl) return 1;
        if (f < sl && c < sl) return -1;
        return 0;
    }
}

/// <summary>
/// Lifecycle of one grid on one symbol, shared by the backtest and the Demo grid service:
///   Idle ──(range: ER low, ATR in band)──► Running
///   Running ──(trend: ER high)──► Paused (no new opens; open lots keep their take-profits)
///   Paused ──(range again)──► Running;  Paused + flat ──► Idle
///   Running + flat + price drifted ≥ RecenterSteps ──► rebuilt around the current price
///   any stop hit ──► Cooldown (CooldownHoursAfterStop) ──► Idle
///   realised loss ≥ KillSwitchBudgets × budget ──► Stopped (manual restart)
/// Capital compounds: each rebuild is sized from capital + realised P&amp;L.
/// </summary>
public sealed class GridController
{
    public string Symbol { get; set; } = "";
    public GridOptions Options { get; set; } = new();
    public decimal Capital { get; set; }
    public GridStatus Status { get; set; } = GridStatus.Idle;
    public string StatusReason { get; set; } = "waiting for a range";
    public DateTime? CooldownUntilUtc { get; set; }
    public GridBot? Bot { get; set; }

    // Totals across every rebuild of this grid.
    public decimal RealizedTotal { get; set; }
    public decimal FeesTotal { get; set; }
    public int CyclesTotal { get; set; }
    public int Stops { get; set; }
    public int Rebuilds { get; set; }
    public decimal LastEr { get; set; }
    public decimal LastAtrPct { get; set; }
    public decimal LastPrice { get; set; }
    public int LastTrend { get; set; }
    public GridMode ActiveMode { get; set; } = GridMode.Neutral;
    public decimal PeakEquity { get; set; }
    public decimal MaxDrawdown { get; set; }

    public decimal Equity(decimal price) => Capital + RealizedTotal + (Bot?.RealizedPnl ?? 0m) + (Bot?.Unrealized(price) ?? 0m);

    /// <summary>Call on every closed 1h bar with enough history (≥ ErWindow + 15 bars).</summary>
    public void OnHourBar(IReadOnlyList<HourBar> bars, DateTime utc)
    {
        if (bars.Count == 0) return;
        var o = Options;
        decimal price = bars[^1].Close;
        LastPrice = price;
        LastEr = GridRegime.EfficiencyRatio(bars, o.ErWindow);
        LastAtrPct = GridRegime.AtrPct(bars);

        bool atrOk = LastAtrPct >= o.MinAtrPct && LastAtrPct <= o.MaxAtrPct;
        bool rangeOk = LastEr <= o.RangeMaxEr && atrOk;
        bool trend = LastEr >= o.TrendPauseEr || LastAtrPct > o.MaxAtrPct;
        LastTrend = GridRegime.TrendSign(bars, o.FastEma, o.SlowEma);

        // A directional grid whose trend has flipped is now trading against the market:
        // stop adding and let open lots reach their take-profits (or the stop).
        if (o.AutoBias && Bot != null && Status is GridStatus.Running
            && ((ActiveMode == GridMode.Long && LastTrend < 0) || (ActiveMode == GridMode.Short && LastTrend > 0)))
        {
            Status = GridStatus.Paused;
            StatusReason = "trend flipped against the grid — no new entries";
            Bot.OpeningEnabled = false;
            if (!Bot.HasOpenLots) Disarm("trend flipped, flat");
            return;
        }

        switch (Status)
        {
            case GridStatus.Stopped:
                return;

            case GridStatus.Cooldown:
                if (CooldownUntilUtc is { } until && utc < until) return;
                Status = GridStatus.Idle;
                StatusReason = "cooldown over";
                goto case GridStatus.Idle;

            case GridStatus.Idle:
                if (rangeOk) Arm(price, utc, "range");
                else StatusReason = atrOk ? $"trending (ER {LastEr:0.00})" : $"volatility out of band (ATR {LastAtrPct:P2})";
                return;

            case GridStatus.Running:
                if (trend)
                {
                    Status = GridStatus.Paused;
                    StatusReason = $"trend (ER {LastEr:0.00}) — no new entries";
                    if (Bot != null) Bot.OpeningEnabled = false;
                    if (Bot is { HasOpenLots: false }) Disarm("trend, flat");
                    return;
                }
                if (Bot is { HasOpenLots: false })
                {
                    decimal drift = Math.Abs(price / Bot.Plan.Center - 1m);
                    if (drift >= o.RecenterSteps * Bot.Plan.StepPct && rangeOk)
                    {
                        Disarm("recentre");
                        Arm(price, utc, "recentred");
                    }
                }
                return;

            case GridStatus.Paused:
                bool against = o.AutoBias && ((ActiveMode == GridMode.Long && LastTrend < 0) || (ActiveMode == GridMode.Short && LastTrend > 0));
                if (rangeOk && Bot != null && !against)
                {
                    Status = GridStatus.Running;
                    StatusReason = "range again";
                    Bot.OpeningEnabled = true;
                }
                else if (Bot is null or { HasOpenLots: false })
                {
                    Disarm("trend, flat");
                }
                return;
        }
    }

    /// <summary>Call with every price path (bar O→L→H→C, or ticks).</summary>
    public void OnPath(IReadOnlyList<decimal> path, DateTime utc)
    {
        if (path.Count > 0) LastPrice = path[^1];
        if (Bot != null && Status is GridStatus.Running or GridStatus.Paused)
        {
            if (Bot.OnPath(path, utc, Options))
            {
                Stops++;
                Disarm("stop");
                Status = GridStatus.Cooldown;
                CooldownUntilUtc = utc.AddHours(Options.CooldownHoursAfterStop);
                StatusReason = $"stopped out — cooldown until {CooldownUntilUtc:HH:mm} UTC";

                decimal budget = Options.RiskBudgetPct * Capital;
                if (RealizedTotal <= -Options.KillSwitchBudgets * budget)
                {
                    Status = GridStatus.Stopped;
                    StatusReason = $"kill-switch: realised {RealizedTotal:0.##} ≤ −{Options.KillSwitchBudgets}× budget";
                }
            }
        }
        TrackDrawdown(LastPrice);
    }

    /// <summary>User stop: market-close everything and stay stopped.</summary>
    public void StopAndClose(decimal price, DateTime utc, string reason = "stopped by user")
    {
        if (Bot != null)
        {
            Bot.CloseAll(price, utc, Options);
            Disarm(reason);
        }
        Status = GridStatus.Stopped;
        StatusReason = reason;
    }

    public void Restart()
    {
        if (Status == GridStatus.Stopped || Status == GridStatus.Cooldown)
        {
            Status = GridStatus.Idle;
            StatusReason = "restarted";
            CooldownUntilUtc = null;
        }
    }

    private void Arm(decimal price, DateTime utc, string why)
    {
        decimal cap = Capital + RealizedTotal;
        var mode = Options.Mode;
        if (Options.AutoBias)
            mode = LastTrend > 0 ? GridMode.Long : LastTrend < 0 ? GridMode.Short : Options.Mode;
        var opts = Clone(Options);
        opts.Mode = mode;
        var plan = GridPlanner.Build(opts, price, LastAtrPct, cap, out var reject);
        if (plan == null)
        {
            StatusReason = "cannot build: " + reject;
            return;
        }
        Bot = new GridBot(plan);
        ActiveMode = mode;
        Status = GridStatus.Running;
        StatusReason = $"{why} · {mode}";
        Rebuilds++;
    }

    private static GridOptions Clone(GridOptions o)
        => (GridOptions)typeof(GridOptions).GetMethod("MemberwiseClone",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(o, null)!;

    private void Disarm(string why)
    {
        if (Bot != null)
        {
            RealizedTotal += Bot.RealizedPnl;
            FeesTotal += Bot.FeesPaid;
            CyclesTotal += Bot.Cycles;
        }
        Bot = null;
        if (Status != GridStatus.Stopped)
        {
            Status = GridStatus.Idle;
            StatusReason = why;
        }
    }

    private void TrackDrawdown(decimal price)
    {
        if (price <= 0m) return;
        decimal eq = Equity(price);
        if (eq > PeakEquity) PeakEquity = eq;
        if (PeakEquity > 0m) MaxDrawdown = Math.Max(MaxDrawdown, (PeakEquity - eq) / PeakEquity);
    }
}
