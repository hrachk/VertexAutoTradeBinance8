namespace VertexAutoTrade.Core.Grid;

/// <summary>
/// Executes one <see cref="GridPlan"/>: every slot opens a lot when price crosses its
/// level and closes it one level back (take-profit). Fills are limit fills at the level
/// price with the maker fee. If price reaches a stop, every open lot is closed at the
/// stop with slippage and the taker fee. Pure state, serialisable, no I/O.
/// </summary>
public sealed class GridBot
{
    public GridPlan Plan { get; set; } = new();
    public bool OpeningEnabled { get; set; } = true;
    public bool StoppedOut { get; set; }
    public decimal RealizedPnl { get; set; }     // net of all fees
    public decimal FeesPaid { get; set; }
    public int Cycles { get; set; }
    public List<GridFill> RecentFills { get; set; } = new();

    public const int MaxFillsKept = 300;

    public GridBot() { }

    public GridBot(GridPlan plan) { Plan = plan; }

    public bool HasOpenLots => Plan.Slots.Any(s => s.Filled);

    public decimal NetQty => Plan.Slots.Where(s => s.Filled).Sum(s => s.IsLong ? s.Qty : -s.Qty);

    public decimal Unrealized(decimal price)
        => Plan.Slots.Where(s => s.Filled)
            .Sum(s => s.IsLong ? s.Qty * (price - s.OpenPrice) : s.Qty * (s.OpenPrice - price));

    public decimal OpenNotional(decimal price) => Plan.Slots.Where(s => s.Filled).Sum(s => s.Qty * price);

    /// <summary>
    /// Feeds a price path (e.g. a bar as O → L → H → C, or consecutive ticks).
    /// Returns true when a stop was hit (the bot is then flat and <see cref="StoppedOut"/>).
    /// </summary>
    public bool OnPath(IReadOnlyList<decimal> path, DateTime utc, GridOptions o)
    {
        if (StoppedOut || path.Count < 2) return StoppedOut;
        for (int i = 1; i < path.Count; i++)
        {
            if (Segment(path[i - 1], path[i], utc, o)) return true;
        }
        return false;
    }

    /// <summary>Standard intrabar path: a green bar goes O→L→H→C, a red bar O→H→L→C.</summary>
    public static decimal[] BarPath(decimal open, decimal high, decimal low, decimal close)
        => close >= open ? new[] { open, low, high, close } : new[] { open, high, low, close };

    private bool Segment(decimal a, decimal b, DateTime utc, GridOptions o)
    {
        if (a == b) return false;
        bool down = b < a;
        decimal lo = Math.Min(a, b), hi = Math.Max(a, b);

        // Collect every order this move crosses, in the order price meets it.
        var events = new List<(decimal price, int kind, GridSlot? slot)>(); // kind: 0 open, 1 tp, 2 stop
        foreach (var s in Plan.Slots)
        {
            if (!s.Filled)
            {
                if (!OpeningEnabled) continue;
                // Longs open on the way down, shorts on the way up.
                if (s.IsLong == down && s.OpenPrice >= lo && s.OpenPrice <= hi
                    && (down ? s.OpenPrice < a : s.OpenPrice > a))
                    events.Add((s.OpenPrice, 0, s));
            }
            else
            {
                // Long take-profits fill on the way up, short take-profits on the way down.
                if (s.IsLong != down && s.TakeProfitPrice >= lo && s.TakeProfitPrice <= hi)
                    events.Add((s.TakeProfitPrice, 1, s));
            }
        }
        if (down && Plan.LongStop > 0m && b <= Plan.LongStop && a > Plan.LongStop)
            events.Add((Plan.LongStop, 2, null));
        if (!down && Plan.ShortStop > 0m && b >= Plan.ShortStop && a < Plan.ShortStop)
            events.Add((Plan.ShortStop, 2, null));

        if (events.Count == 0) return false;
        events.Sort((x, y) => down ? y.price.CompareTo(x.price) : x.price.CompareTo(y.price));

        foreach (var (price, kind, slot) in events)
        {
            switch (kind)
            {
                case 0:
                {
                    decimal fee = slot!.Qty * price * o.MakerFee;
                    slot.Filled = true;
                    slot.FilledAtUtc = utc;
                    RealizedPnl -= fee;
                    FeesPaid += fee;
                    Log(utc, "OPEN", slot.IsLong, price, slot.Qty, -fee, fee, slot.Index);
                    break;
                }
                case 1:
                {
                    decimal gross = slot!.IsLong ? slot.Qty * (price - slot.OpenPrice) : slot.Qty * (slot.OpenPrice - price);
                    decimal fee = slot.Qty * price * o.MakerFee;
                    slot.Filled = false;
                    slot.FilledAtUtc = null;
                    slot.Cycles++;
                    Cycles++;
                    RealizedPnl += gross - fee;
                    FeesPaid += fee;
                    Log(utc, "TP", slot.IsLong, price, slot.Qty, gross - fee, fee, slot.Index);
                    break;
                }
                case 2:
                    CloseAll(price, utc, o, "STOP", slipSign: down ? -1 : 1);
                    StoppedOut = true;
                    return true;
            }
        }
        return false;
    }

    /// <summary>Market-closes every open lot (taker fee + slippage against us).</summary>
    public void CloseAll(decimal price, DateTime utc, GridOptions o, string kind = "CLOSE", int slipSign = 0)
    {
        foreach (var s in Plan.Slots.Where(x => x.Filled))
        {
            // Slippage always works against the lot being closed.
            decimal exec = s.IsLong ? price * (1m - o.StopSlippage) : price * (1m + o.StopSlippage);
            if (slipSign == 0 && kind == "CLOSE") exec = s.IsLong ? price * (1m - o.StopSlippage / 2) : price * (1m + o.StopSlippage / 2);
            decimal gross = s.IsLong ? s.Qty * (exec - s.OpenPrice) : s.Qty * (s.OpenPrice - exec);
            decimal fee = s.Qty * exec * o.TakerFee;
            RealizedPnl += gross - fee;
            FeesPaid += fee;
            s.Filled = false;
            s.FilledAtUtc = null;
            Log(utc, kind, s.IsLong, exec, s.Qty, gross - fee, fee, s.Index);
        }
    }

    private void Log(DateTime utc, string kind, bool isLong, decimal price, decimal qty, decimal pnl, decimal fee, int slot)
    {
        RecentFills.Add(new GridFill { Utc = utc, Kind = kind, IsLong = isLong, Price = price, Qty = qty, Pnl = pnl, Fee = fee, Slot = slot });
        if (RecentFills.Count > MaxFillsKept) RecentFills.RemoveRange(0, RecentFills.Count - MaxFillsKept);
    }
}
