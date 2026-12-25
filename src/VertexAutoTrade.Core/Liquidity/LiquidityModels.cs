namespace VertexAutoTrade.Core.Liquidity;

/// <summary>One closed 4-hour candle.</summary>
public readonly record struct Bar4(DateTime OpenUtc, decimal Open, decimal High, decimal Low, decimal Close);

/// <summary>
/// Settings of the liquidity breakout book. Stops of the crowd rest beyond the 20-day high and low.
/// A wick through that level is a stop hunt and is ignored; a 4-hour close beyond it means the
/// market accepted the new price, and only that is traded. Evidence: docs/LIQUIDITY_BREAKOUT.md.
/// </summary>
public sealed class LiquidityOptions
{
    public string[] Symbols { get; set; } =
    {
        "BTCUSDT", "ETHUSDT", "BNBUSDT", "SOLUSDT", "XRPUSDT", "ADAUSDT", "DOGEUSDT", "AVAXUSDT", "LINKUSDT", "DOTUSDT",
    };

    /// <summary>Share of equity lost if a long is stopped at its first stop.</summary>
    public decimal RiskPerTrade { get; set; } = 0.01m;
    /// <summary>Shorts risk this share of a long.</summary>
    public decimal ShortRisk { get; set; } = 0.5m;
    /// <summary>Most equity that can be lost if every first stop is hit at once, in units of RiskPerTrade.</summary>
    public decimal MaxOpenRisks { get; set; } = 4m;
    /// <summary>Largest sum of all positions, in multiples of equity.</summary>
    public decimal MaxGross { get; set; } = 3m;
    public decimal MaxPerCoin { get; set; } = 1.5m;

    public int LevelDays { get; set; } = 20;
    public int AtrDays { get; set; } = 14;
    /// <summary>Longs only with BTC above its mean of this many days, shorts only below.</summary>
    public int RegimeDays { get; set; } = 100;
    /// <summary>First stop, in daily ATR from the entry.</summary>
    public decimal StopAtr { get; set; } = 2m;
    /// <summary>Trailing stop, in daily ATR from the best close. There is no take-profit: the rare big runs pay for everything.</summary>
    public decimal TrailAtr { get; set; } = 3m;

    public decimal FeeRate { get; set; } = 0.0005m;
    public decimal Slippage { get; set; } = 0.0005m;
    /// <summary>Charged to longs. Shorts are credited nothing, on purpose.</summary>
    public decimal LongFundingPerDay { get; set; } = 0.0003m;

    /// <summary>Everything closes and waits for a person when equity is this far below its peak.</summary>
    public decimal KillDrawdown { get; set; } = 0.45m;

    /// <summary>Smallest order in USDT. Binance asks 50 for BTC; 20 is a safe floor for the rest.</summary>
    public static decimal MinNotional(string symbol) => symbol == "BTCUSDT" ? 50m : 20m;
}

public enum LiquidityEvent { None, BreakUp, BreakDown, SweepHigh, SweepLow }

/// <summary>What one coin looks like at a 4-hour close.</summary>
public sealed class CoinRead
{
    public string Symbol { get; set; } = "";
    public decimal Close { get; set; }
    /// <summary>Average true range scaled to one day.</summary>
    public decimal Atr { get; set; }
    /// <summary>20-day high before this candle: resting buy stops sit above it.</summary>
    public decimal PoolHigh { get; set; }
    /// <summary>20-day low before this candle: resting sell stops sit below it.</summary>
    public decimal PoolLow { get; set; }
    public LiquidityEvent Event { get; set; }
    /// <summary>What the book did, or why it did nothing.</summary>
    public string Verdict { get; set; } = "";
}

public sealed class LiquidityPosition
{
    public string Symbol { get; set; } = "";
    public decimal Qty { get; set; }
    public decimal Entry { get; set; }
    public decimal Stop { get; set; }
    public decimal BestClose { get; set; }
    /// <summary>Distance from entry to the first stop: one R.</summary>
    public decimal RiskDistance { get; set; }
    public DateTime OpenedUtc { get; set; }
    public int Side => Qty > 0 ? 1 : -1;
    public decimal R(decimal price) => RiskDistance > 0 ? Side * (price - Entry) / RiskDistance : 0m;
}

public sealed class LiquidityTrade
{
    public string Symbol { get; set; } = "";
    public int Side { get; set; }
    public DateTime OpenedUtc { get; set; }
    public DateTime ClosedUtc { get; set; }
    public decimal Qty { get; set; }
    public decimal Entry { get; set; }
    public decimal Exit { get; set; }
    public decimal R { get; set; }
    /// <summary>Net of both fees.</summary>
    public decimal Pnl { get; set; }
    public string Why { get; set; } = "";
}

public sealed class LiquidityNote
{
    public DateTime Utc { get; set; }
    public string Symbol { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class LiquidityPoint
{
    public DateTime Utc { get; set; }
    public decimal Equity { get; set; }
}
