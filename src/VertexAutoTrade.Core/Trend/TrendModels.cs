namespace VertexAutoTrade.Core.Trend;

/// <summary>One closed daily bar. Only the close drives the rules.</summary>
public readonly record struct DayBar(DateTime OpenUtc, decimal Close);

/// <summary>
/// Settings of the trend portfolio. The rules were written down before the first test and are the
/// same for every coin; docs/TREND_PORTFOLIO.md has the results, good and bad.
/// </summary>
public sealed class TrendOptions
{
    public string[] Symbols { get; set; } =
    {
        "BTCUSDT", "ETHUSDT", "BNBUSDT", "SOLUSDT", "XRPUSDT", "ADAUSDT", "DOGEUSDT", "AVAXUSDT", "LINKUSDT", "DOTUSDT",
    };

    /// <summary>Breakout windows in days. Each votes +1 after a new high, −1 after a new low; the signal is their average.</summary>
    public int[] Lookbacks { get; set; } = { 20, 40, 80 };

    /// <summary>Yearly volatility the whole book aims at. 0.10 means a normal year swings about ±10%.</summary>
    public double TargetVol { get; set; } = 0.10;

    /// <summary>Shorts get this share of a long's size: crypto drifts up and short squeezes are violent.</summary>
    public double ShortWeight { get; set; } = 0.5;

    /// <summary>Largest sum of all positions, in multiples of equity.</summary>
    public double MaxGross { get; set; } = 2.0;

    /// <summary>Largest single position, in multiples of equity.</summary>
    public double MaxPerCoin { get; set; } = 0.5;

    /// <summary>A position is left alone until its target differs by more than this share.</summary>
    public double Buffer { get; set; } = 0.10;

    public int VolHalfLifeDays { get; set; } = 15;
    public int CovarianceDays { get; set; } = 60;

    /// <summary>Taker fee 0.05% + slippage 0.05% on traded notional.</summary>
    public decimal CostRate { get; set; } = 0.0010m;

    /// <summary>Funding charged to longs per day. Shorts are credited nothing, on purpose.</summary>
    public decimal LongFundingPerDay { get; set; } = 0.0003m;

    /// <summary>The book closes everything and waits for a person when equity falls this far from its peak.</summary>
    public decimal KillDrawdown { get; set; } = 0.25m;
}

public sealed class TrendPosition
{
    public string Symbol { get; set; } = "";
    /// <summary>Signed: above zero is long, below zero is short.</summary>
    public decimal Qty { get; set; }
    public decimal AvgEntry { get; set; }
    public DateTime OpenedUtc { get; set; }
}

public sealed class TrendFill
{
    public DateTime Utc { get; set; }
    public string Symbol { get; set; } = "";
    public decimal Qty { get; set; }
    public decimal Price { get; set; }
    public decimal Fee { get; set; }
    public decimal Realized { get; set; }
    public string Why { get; set; } = "";
}

public sealed class TrendEquityPoint
{
    public DateTime Utc { get; set; }
    public decimal Equity { get; set; }
}

/// <summary>What the rules want for one coin, with the numbers behind it.</summary>
public sealed class TrendTarget
{
    public string Symbol { get; set; } = "";
    public double Signal { get; set; }
    public double Vol { get; set; }
    /// <summary>Target position as a signed multiple of equity.</summary>
    public double Weight { get; set; }
    /// <summary>Close at which the fastest window flips against the current direction.</summary>
    public decimal FlipPrice { get; set; }
}
