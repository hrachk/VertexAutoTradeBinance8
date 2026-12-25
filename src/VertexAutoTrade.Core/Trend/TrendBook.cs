namespace VertexAutoTrade.Core.Trend;

/// <summary>
/// The Demo account of the trend portfolio: cash, positions, fees, funding, equity curve and the
/// kill-switch. Every property is serialised, so a restart resumes the same book.
/// </summary>
public sealed class TrendBook
{
    public TrendOptions Options { get; set; } = new();
    public DateTime StartedUtc { get; set; }
    public decimal Capital { get; set; }
    /// <summary>Capital plus realised results minus all costs.</summary>
    public decimal Balance { get; set; }
    public decimal PeakEquity { get; set; }
    public decimal MaxDrawdown { get; set; }
    public decimal FeesPaid { get; set; }
    public decimal FundingPaid { get; set; }
    public bool Halted { get; set; }
    public string Status { get; set; } = "Waiting for the first daily decision";
    /// <summary>Open time of the last daily bar a decision was made on.</summary>
    public DateTime? LastBarUtc { get; set; }
    public List<TrendPosition> Positions { get; set; } = new();
    public List<TrendTarget> Targets { get; set; } = new();
    public List<TrendFill> Fills { get; set; } = new();
    public List<TrendEquityPoint> Curve { get; set; } = new();

    public static TrendBook Start(decimal capital, TrendOptions o, DateTime utc) => new()
    {
        Options = o, Capital = capital, Balance = capital, PeakEquity = capital, StartedUtc = utc,
    };

    public decimal OpenPnl(IReadOnlyDictionary<string, decimal> px)
        => Positions.Sum(p => p.Qty * (Price(p, px) - p.AvgEntry));

    public decimal Equity(IReadOnlyDictionary<string, decimal> px) => Balance + OpenPnl(px);

    public decimal Gross(IReadOnlyDictionary<string, decimal> px)
        => Equity(px) is var e && e > 0 ? Positions.Sum(p => Math.Abs(p.Qty) * Price(p, px)) / e : 0m;

    /// <summary>
    /// One decision per closed daily bar. <paramref name="px"/> is where the orders fill. Returns
    /// false when this bar was already handled or the book is halted.
    /// </summary>
    public bool OnDailyClose(IReadOnlyDictionary<string, List<DayBar>> data, IReadOnlyDictionary<string, decimal> px, DateTime barUtc, DateTime nowUtc)
    {
        if (Halted || LastBarUtc >= barUtc) return false;

        int days = LastBarUtc is DateTime prev ? Math.Max(1, (barUtc - prev).Days) : 0;
        foreach (var p in Positions.Where(p => p.Qty > 0))
        {
            decimal f = p.Qty * Price(p, px) * Options.LongFundingPerDay * days;
            Balance -= f; FundingPaid += f;
        }
        LastBarUtc = barUtc;
        if (CheckKill(px, nowUtc)) return true;

        decimal eq = Equity(px);
        var now = Positions.ToDictionary(p => p.Symbol, p => (double)(p.Qty * Price(p, px) / eq));
        Targets = TrendRules.Targets(data, now, Options);
        foreach (var t in Targets)
        {
            if (!px.TryGetValue(t.Symbol, out var price) || price <= 0) continue;
            double have = now.TryGetValue(t.Symbol, out var h) ? h : 0;
            if (t.Weight == have) continue;
            decimal qty = (decimal)t.Weight * eq / price;
            Trade(t.Symbol, qty - (Find(t.Symbol)?.Qty ?? 0m), price, nowUtc,
                have == 0 ? "Open" : t.Weight == 0 ? "Close" : Math.Sign(t.Weight) != Math.Sign(have) ? "Reverse"
                : Math.Abs(t.Weight) > Math.Abs(have) ? "Add" : "Reduce");
        }
        Status = Positions.Count == 0 ? "No trend: in cash" : $"{Positions.Count(p => p.Qty > 0)} long, {Positions.Count(p => p.Qty < 0)} short";
        Mark(px, nowUtc);
        return true;
    }

    /// <summary>Watches equity between decisions. Closes the book when the drawdown limit is hit.</summary>
    public bool CheckKill(IReadOnlyDictionary<string, decimal> px, DateTime utc)
    {
        if (Halted) return false;
        decimal eq = Equity(px);
        if (eq > PeakEquity) PeakEquity = eq;
        decimal dd = PeakEquity > 0 ? 1m - eq / PeakEquity : 0m;
        if (dd > MaxDrawdown) MaxDrawdown = dd;
        if (dd < Options.KillDrawdown) return false;
        CloseAll(px, utc, $"Drawdown limit of {Options.KillDrawdown * 100m:0}% reached");
        return true;
    }

    /// <summary>Closes every position and stops the book until Resume.</summary>
    public void CloseAll(IReadOnlyDictionary<string, decimal> px, DateTime utc, string why)
    {
        foreach (var p in Positions.ToList()) Trade(p.Symbol, -p.Qty, Price(p, px), utc, "Close");
        Halted = true;
        Status = why;
        Mark(px, utc);
    }

    /// <summary>Continues after a halt. The drawdown limit counts again from today's equity.</summary>
    public void Resume()
    {
        Halted = false; PeakEquity = Balance; LastBarUtc = null;
        Status = "Waiting for the next daily decision";
    }

    private void Trade(string sym, decimal dq, decimal price, DateTime utc, string why)
    {
        if (dq == 0 || price <= 0) return;
        var p = Find(sym);
        decimal realized = 0, fee = Math.Abs(dq) * price * Options.CostRate;
        if (p == null)
        {
            Positions.Add(new TrendPosition { Symbol = sym, Qty = dq, AvgEntry = price, OpenedUtc = utc });
        }
        else if (Math.Sign(dq) == Math.Sign(p.Qty))
        {
            p.AvgEntry = (p.AvgEntry * p.Qty + price * dq) / (p.Qty + dq);
            p.Qty += dq;
        }
        else
        {
            decimal closed = Math.Min(Math.Abs(dq), Math.Abs(p.Qty)) * Math.Sign(p.Qty);
            realized = closed * (price - p.AvgEntry);
            decimal left = p.Qty + dq;
            if (left == 0) Positions.Remove(p);
            else if (Math.Sign(left) == Math.Sign(p.Qty)) p.Qty = left;
            else { p.Qty = left; p.AvgEntry = price; p.OpenedUtc = utc; }
        }
        Balance += realized - fee;
        FeesPaid += fee;
        Fills.Add(new TrendFill { Utc = utc, Symbol = sym, Qty = dq, Price = price, Fee = fee, Realized = realized, Why = why });
        if (Fills.Count > 500) Fills.RemoveRange(0, Fills.Count - 500);
    }

    private void Mark(IReadOnlyDictionary<string, decimal> px, DateTime utc)
    {
        Curve.Add(new TrendEquityPoint { Utc = utc, Equity = Equity(px) });
        if (Curve.Count > 2000) Curve.RemoveRange(0, Curve.Count - 2000);
    }

    private TrendPosition? Find(string s) => Positions.FirstOrDefault(p => p.Symbol == s);

    private static decimal Price(TrendPosition p, IReadOnlyDictionary<string, decimal> px)
        => px.TryGetValue(p.Symbol, out var v) && v > 0 ? v : p.AvgEntry;
}
