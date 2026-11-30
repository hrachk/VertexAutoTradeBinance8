namespace VertexAutoTrade.Core.Grid;

/// <summary>Which side the grid trades.</summary>
public enum GridMode
{
    /// <summary>Sells every rise above the centre, buys every dip below it.</summary>
    Neutral = 0,
    /// <summary>Only buys dips (long lots), takes profit one level higher.</summary>
    Long = 1,
    /// <summary>Only sells rallies (short lots), takes profit one level lower.</summary>
    Short = 2,
}

public enum GridStatus
{
    Idle = 0,        // not started / waiting for a range regime
    Running = 1,
    Paused = 2,      // trend detected: no new opening orders, open lots keep their take-profits
    Cooldown = 3,    // stopped out, waiting before re-arming
    Stopped = 4,     // stopped by the user or by the kill-switch — needs a manual restart
}

/// <summary>
/// Settings of one grid. Defaults come from a 2-year replay on Binance 5m data
/// (BTC, ETH, SOL, BNB, XRP, DOGE; Dec 2024 – Nov 2026, maker 0.02%, taker 0.05%):
///   trend-aligned, step 2×ATR(1h), 6 levels, stop 2 steps out → +17% avg over 2 years,
///   +15% over the last year, max drawdown 11–32%; the same grid run neutral lost ~25%,
///   and steps of 0.75×ATR lost ~70% (stops outweigh the small cycle profits).
/// </summary>
public sealed class GridOptions
{
    public GridMode Mode { get; set; } = GridMode.Neutral;

    /// <summary>
    /// Pick the side from the 1h trend at every (re)build: above a rising EMA(200) → Long
    /// grid (buy dips only), below a falling one → Short grid (sell rallies only),
    /// otherwise <see cref="Mode"/>. A plain neutral grid has ~zero expectancy before
    /// fees; trading only with the trend is what gives the grid an edge.
    /// </summary>
    public bool AutoBias { get; set; } = true;

    public int FastEma { get; set; } = 50;
    public int SlowEma { get; set; } = 200;

    /// <summary>Opening levels on each side of the centre (Neutral) or in total (Long/Short).</summary>
    public int LevelsPerSide { get; set; } = 6;

    /// <summary>Step between levels = AtrStepMult × ATR(1h)% of price (geometric grid).</summary>
    public decimal AtrStepMult { get; set; } = 2.0m;

    /// <summary>Floor for the step. Must stay well above a maker round trip (2 × 0.02%).</summary>
    public decimal MinStepPct { get; set; } = 0.0030m;

    public decimal MaxStepPct { get; set; } = 0.0250m;

    /// <summary>Stop sits this many steps beyond the outermost opening level.</summary>
    public decimal StopBufferSteps { get; set; } = 2.0m;

    /// <summary>
    /// Worst case — every level on one side filled, then the stop is hit — loses at most
    /// this share of the grid's capital (fees and slippage included).
    /// </summary>
    public decimal RiskBudgetPct { get; set; } = 0.10m;

    public decimal Leverage { get; set; } = 5m;

    /// <summary>Full inventory may use at most this share of capital × leverage.</summary>
    public decimal MaxMarginUse { get; set; } = 0.80m;

    /// <summary>Binance maintenance margin rate used for the liquidation estimate.</summary>
    public decimal MaintenanceMarginRate { get; set; } = 0.005m;

    public decimal MakerFee { get; set; } = 0.0002m;
    public decimal TakerFee { get; set; } = 0.0005m;
    public decimal StopSlippage { get; set; } = 0.0005m;

    public decimal MinOrderNotional { get; set; } = 5m;

    // ── Regime (1h bars) ──────────────────────────────────────────────
    /// <summary>Kaufman efficiency ratio window, 1h bars.</summary>
    public int ErWindow { get; set; } = 24;

    /// <summary>Start or re-arm only when ER ≤ this (price is oscillating, not trending).</summary>
    public decimal RangeMaxEr { get; set; } = 0.30m;

    /// <summary>While running, pause new opening orders when ER ≥ this.</summary>
    public decimal TrendPauseEr { get; set; } = 0.45m;

    public decimal MinAtrPct { get; set; } = 0.0015m;
    public decimal MaxAtrPct { get; set; } = 0.0250m;

    /// <summary>With no open lots, rebuild around the current price after it drifts this many steps.</summary>
    public decimal RecenterSteps { get; set; } = 2.0m;

    public int CooldownHoursAfterStop { get; set; } = 6;

    /// <summary>Kill-switch: realised loss of the grid ≥ this × RiskBudget → Stopped until a manual restart.</summary>
    public decimal KillSwitchBudgets { get; set; } = 3.0m;
}

/// <summary>One price level. A slot opens a lot at <see cref="OpenPrice"/> and closes it at <see cref="TakeProfitPrice"/>.</summary>
public sealed class GridSlot
{
    public int Index { get; set; }
    public bool IsLong { get; set; }
    public decimal OpenPrice { get; set; }
    public decimal TakeProfitPrice { get; set; }
    public decimal Qty { get; set; }

    /// <summary>True while a lot is open and waiting for its take-profit.</summary>
    public bool Filled { get; set; }
    public DateTime? FilledAtUtc { get; set; }
    public int Cycles { get; set; }
}

public sealed class GridPlan
{
    public decimal Center { get; set; }
    public decimal StepPct { get; set; }
    public decimal NotionalPerLevel { get; set; }
    public decimal LongStop { get; set; }   // 0 when the grid has no long slots
    public decimal ShortStop { get; set; }  // 0 when the grid has no short slots
    public decimal WorstCaseLoss { get; set; }
    public decimal MaxNotional { get; set; }
    public decimal MarginAtFullInventory { get; set; }
    public decimal LiquidationLong { get; set; }
    public decimal LiquidationShort { get; set; }
    public decimal ProfitPerCycle { get; set; }   // net, at the centre
    public List<GridSlot> Slots { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public sealed class GridFill
{
    public DateTime Utc { get; set; }
    public string Kind { get; set; } = "";   // OPEN, TP, STOP, CLOSE
    public bool IsLong { get; set; }
    public decimal Price { get; set; }
    public decimal Qty { get; set; }
    public decimal Pnl { get; set; }          // realised, net of this fill's fee
    public decimal Fee { get; set; }
    public int Slot { get; set; }
}
