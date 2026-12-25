namespace VertexAutoTrade.Core.Liquidity;

/// <summary>
/// Demo account of the liquidity breakout: positions, stops, sizing from risk, compounding and the
/// drawdown limit. Every property is serialised, so a restart resumes the same book.
/// </summary>
public sealed class LiquidityBook
{
    public LiquidityOptions Options { get; set; } = new();
    public DateTime StartedUtc { get; set; }
    public decimal Capital { get; set; }
    /// <summary>Capital plus closed results minus all costs.</summary>
    public decimal Balance { get; set; }
    public decimal PeakEquity { get; set; }
    public decimal MaxDrawdown { get; set; }
    public decimal CostsPaid { get; set; }
    public bool Halted { get; set; }
    public string Status { get; set; } = "Waiting for the first 4-hour close";
    public int Regime { get; set; }
    /// <summary>Open time of the last candle that was processed.</summary>
    public DateTime? LastBarUtc { get; set; }
    public List<LiquidityPosition> Positions { get; set; } = new();
    public List<CoinRead> Reads { get; set; } = new();
    public List<LiquidityTrade> Trades { get; set; } = new();
    public List<LiquidityNote> Notes { get; set; } = new();
    public List<LiquidityPoint> Curve { get; set; } = new();

    public static LiquidityBook Start(decimal capital, LiquidityOptions o, DateTime utc) => new()
    {
        Options = o, Capital = capital, Balance = capital, PeakEquity = capital, StartedUtc = utc,
    };

    public decimal OpenPnl(IReadOnlyDictionary<string, decimal> px) => Positions.Sum(p => p.Qty * (Px(p, px) - p.Entry));
    public decimal Equity(IReadOnlyDictionary<string, decimal> px) => Balance + OpenPnl(px);
    public decimal Gross(IReadOnlyDictionary<string, decimal> px)
        => Equity(px) is var e && e > 0 ? Positions.Sum(p => Math.Abs(p.Qty) * Px(p, px)) / e : 0m;

    /// <summary>Money lost from here if every stop were hit now. Negative means profit is locked in.</summary>
    public decimal AtStops(IReadOnlyDictionary<string, decimal> px) => Positions.Sum(p => p.Qty * (Px(p, px) - p.Stop));

    /// <summary>
    /// Processes one closed candle. Call it for every candle in order, including those missed while
    /// the PC was off: stops are then settled at the prices of that time. <paramref name="fill"/>
    /// holds the prices new orders get; pass null for old candles, so nothing is opened late.
    /// </summary>
    public bool OnBar(IReadOnlyDictionary<string, (IReadOnlyList<Bar4> Bars, int Index)> data, DateTime barUtc,
        IReadOnlyDictionary<string, decimal>? fill)
    {
        if (Halted || LastBarUtc >= barUtc) return false;
        LastBarUtc = barUtc;
        var closeUtc = barUtc.AddHours(24 / LiquidityRules.BarsPerDay);
        var px = data.ToDictionary(k => k.Key, k => k.Value.Bars[k.Value.Index].Close);

        // 1. Stops that this candle reached.
        foreach (var p in Positions.ToList())
        {
            if (!data.TryGetValue(p.Symbol, out var d) || p.OpenedUtc >= closeUtc) continue;
            var b = d.Bars[d.Index];
            if (p.Side > 0 ? b.Low <= p.Stop : b.High >= p.Stop)
                Close(p, p.Side > 0 ? Math.Min(p.Stop, b.Open) : Math.Max(p.Stop, b.Open), closeUtc, StopWhy(p));
            else if (p.Side > 0)
                Pay(p.Qty * b.Close * Options.LongFundingPerDay / LiquidityRules.BarsPerDay);
        }

        // 2. Equity at the close, drawdown limit.
        if (Watch(px, closeUtc)) return true;
        decimal eq = Equity(px);

        // 3. Read the market.
        Regime = data.TryGetValue("BTCUSDT", out var btc) ? LiquidityRules.Regime(btc.Bars, btc.Index, Options) : 0;
        Reads = Options.Symbols.Where(data.ContainsKey)
            .Select(s => LiquidityRules.Read(s, data[s].Bars, data[s].Index, Options)).OfType<CoinRead>().ToList();

        // 4. Move stops behind the best close. They never move back.
        foreach (var p in Positions)
        {
            if (Reads.FirstOrDefault(r => r.Symbol == p.Symbol) is not { } r) continue;
            p.BestClose = p.Side > 0 ? Math.Max(p.BestClose, r.Close) : Math.Min(p.BestClose, r.Close);
            decimal s = p.BestClose - p.Side * Options.TrailAtr * r.Atr;
            p.Stop = p.Side > 0 ? Math.Max(p.Stop, s) : Math.Min(p.Stop, s);
        }

        // 5. New positions.
        decimal heat = Positions.Sum(p => Math.Max(0m, p.Side * (p.Entry - p.Stop) * Math.Abs(p.Qty))) / eq;
        decimal gross = Positions.Sum(p => Math.Abs(p.Qty) * Px(p, px)) / eq;
        foreach (var r in Reads) r.Verdict = Act(r, eq, ref heat, ref gross, fill, closeUtc);

        Describe();
        Mark(eq, closeUtc);
        return true;
    }

    private string Act(CoinRead r, decimal eq, ref decimal heat, ref decimal gross, IReadOnlyDictionary<string, decimal>? fill, DateTime utc)
    {
        if (r.Event is LiquidityEvent.SweepHigh or LiquidityEvent.SweepLow)
        {
            Note(utc, r.Symbol, r.Event == LiquidityEvent.SweepHigh
                ? "Stops above the 20-day high were taken, but the candle closed back below. No entry."
                : "Stops below the 20-day low were taken, but the candle closed back above. No entry.");
            return "Stop hunt, no entry";
        }
        int side = r.Event == LiquidityEvent.BreakUp ? 1 : r.Event == LiquidityEvent.BreakDown ? -1 : 0;
        var held = Positions.FirstOrDefault(p => p.Symbol == r.Symbol);
        if (side == 0) return held != null ? "Holding, stop trails" : "Between levels";
        if (Regime != side) return held != null ? "Holding, stop trails" : side > 0 ? "Break up, but BTC is weak" : "Break down, but BTC is strong";
        if (held?.Side == side) return "Holding, stop trails";
        if (fill == null || !fill.TryGetValue(r.Symbol, out var raw) || raw <= 0) return "Break seen too late, skipped";

        if (held != null) Close(held, raw, utc, "Opposite break");
        // A price that already ran half a day's range past the close is chasing, not entering.
        if (side * (raw - r.Close) > 0.5m * r.Atr) return "Price ran away, skipped";

        decimal price = raw * (1 + side * Options.Slippage), dist = Options.StopAtr * r.Atr;
        decimal risk = Options.RiskPerTrade * (side > 0 ? 1m : Options.ShortRisk);
        if (dist <= 0 || dist >= price) return "Too volatile, skipped";
        if (heat + risk > Options.RiskPerTrade * Options.MaxOpenRisks) return "Risk limit is full";
        decimal n = Math.Min(risk / dist * price, Math.Min(Options.MaxGross - gross, Options.MaxPerCoin));
        if (n * eq < LiquidityOptions.MinNotional(r.Symbol))
        {
            Note(utc, r.Symbol, $"Confirmed break, but the order of {Math.Max(0, n * eq):0} USDT is below the Binance minimum.");
            return "Order below the Binance minimum";
        }
        var pos = new LiquidityPosition
        {
            Symbol = r.Symbol, Qty = side * n * eq / price, Entry = price, Stop = price - side * dist,
            BestClose = price, RiskDistance = dist, OpenedUtc = utc,
        };
        Positions.Add(pos);
        Pay(n * eq * Options.FeeRate);
        heat += n * dist / price; gross += n;
        Note(utc, r.Symbol, side > 0 ? "Closed above the 20-day high: the break is accepted. Long opened." : "Closed below the 20-day low: the break is accepted. Short opened.");
        return side > 0 ? "Long opened" : "Short opened";
    }

    /// <summary>Between candles: closes positions whose stop the last price has crossed, then checks the drawdown limit.</summary>
    public bool OnPrice(IReadOnlyDictionary<string, decimal> px, DateTime utc)
    {
        if (Halted) return false;
        bool changed = false;
        foreach (var p in Positions.ToList())
            if (px.TryGetValue(p.Symbol, out var v) && v > 0 && (p.Side > 0 ? v <= p.Stop : v >= p.Stop))
            {
                Close(p, v, utc, StopWhy(p));
                changed = true;
            }
        if (changed) Describe();
        return Watch(px, utc) || changed;
    }

    /// <summary>Closes every position and stops the book until Resume.</summary>
    public void CloseAll(IReadOnlyDictionary<string, decimal> px, DateTime utc, string why)
    {
        foreach (var p in Positions.ToList()) Close(p, Px(p, px), utc, why);
        Halted = true;
        Status = why;
        Mark(Balance, utc);
    }

    /// <summary>Continues after a halt. The drawdown limit counts again from today's balance.</summary>
    public void Resume()
    {
        Halted = false; PeakEquity = Balance; LastBarUtc = null;
        Status = "Waiting for the next 4-hour close";
    }

    private void Describe() => Status = Positions.Count == 0 ? "In cash, waiting for a confirmed break"
        : $"{Positions.Count(p => p.Side > 0)} long, {Positions.Count(p => p.Side < 0)} short";

    private bool Watch(IReadOnlyDictionary<string, decimal> px, DateTime utc)
    {
        decimal eq = Equity(px);
        PeakEquity = Math.Max(PeakEquity, eq);
        decimal dd = PeakEquity > 0 ? 1m - eq / PeakEquity : 0m;
        MaxDrawdown = Math.Max(MaxDrawdown, dd);
        if (dd < Options.KillDrawdown) return false;
        CloseAll(px, utc, $"Drawdown limit of {Options.KillDrawdown * 100m:0}% reached");
        return true;
    }

    private void Close(LiquidityPosition p, decimal raw, DateTime utc, string why)
    {
        decimal price = raw * (1 - p.Side * Options.Slippage), size = Math.Abs(p.Qty), fee = size * price * Options.FeeRate;
        decimal pnl = p.Qty * (price - p.Entry);
        Balance += pnl;
        Pay(fee);
        Positions.Remove(p);
        Trades.Add(new LiquidityTrade
        {
            Symbol = p.Symbol, Side = p.Side, OpenedUtc = p.OpenedUtc, ClosedUtc = utc, Qty = size, Entry = p.Entry, Exit = price,
            R = p.R(price), Pnl = pnl - fee - size * p.Entry * Options.FeeRate, Why = why,
        });
        if (Trades.Count > 1000) Trades.RemoveRange(0, Trades.Count - 1000);
    }

    private static string StopWhy(LiquidityPosition p) => p.Side * (p.Stop - p.Entry) > 0 ? "Trailing stop" : "Stop";
    private void Pay(decimal v) { Balance -= v; CostsPaid += v; }

    private void Note(DateTime utc, string symbol, string text)
    {
        Notes.Add(new LiquidityNote { Utc = utc, Symbol = symbol, Text = text });
        if (Notes.Count > 200) Notes.RemoveRange(0, Notes.Count - 200);
    }

    private void Mark(decimal eq, DateTime utc)
    {
        Curve.Add(new LiquidityPoint { Utc = utc, Equity = eq });
        if (Curve.Count > 3000) Curve.RemoveRange(0, Curve.Count - 3000);
    }

    private static decimal Px(LiquidityPosition p, IReadOnlyDictionary<string, decimal> px)
        => px.TryGetValue(p.Symbol, out var v) && v > 0 ? v : p.Entry;
}
