namespace VertexAutoTrade.Core.Grid;

/// <summary>
/// Builds a geometric grid sized from a hard worst-case loss, then checks margin,
/// leverage and the liquidation price against the stop.
///
/// Sizing: every opening order has the same USDT notional Q. If price runs through all
/// N levels of one side and then hits the stop, the loss is
///   Q × Σ (1 − stopExec / openₖ)  +  opening fees  +  stop fees  =  Q × a.
/// Q = RiskBudget / a, then capped so the full one-sided inventory fits in
/// capital × leverage × MaxMarginUse. A neutral grid can only be full on one side at
/// a time (the other side's lots have already hit their take-profits), so its worst
/// case is the larger of the two sides, not their sum.
/// </summary>
public static class GridPlanner
{
    public static GridPlan? Build(GridOptions o, decimal center, decimal atrPct, decimal capital, out string? reject)
    {
        reject = null;
        if (center <= 0m || capital <= 0m) { reject = "bad_input"; return null; }
        if (o.LevelsPerSide < 2) { reject = "too_few_levels"; return null; }

        decimal step = Math.Clamp(o.AtrStepMult * atrPct, o.MinStepPct, o.MaxStepPct);
        // A cycle must clear the maker round trip with room to spare.
        if (step < 3m * 2m * o.MakerFee) step = 3m * 2m * o.MakerFee;

        bool hasLong = o.Mode is GridMode.Neutral or GridMode.Long;
        bool hasShort = o.Mode is GridMode.Neutral or GridMode.Short;
        int n = o.LevelsPerSide;
        decimal g = 1m + step;

        var plan = new GridPlan { Center = center, StepPct = step };
        int idx = 0;
        decimal aLong = 0m, aShort = 0m;

        if (hasLong)
        {
            plan.LongStop = center / Pow(g, n + o.StopBufferSteps);
            decimal stopExec = plan.LongStop * (1m - o.StopSlippage);
            for (int k = 1; k <= n; k++)
            {
                decimal open = center / Pow(g, k);
                decimal tp = center / Pow(g, k - 1);
                plan.Slots.Add(new GridSlot { Index = idx++, IsLong = true, OpenPrice = open, TakeProfitPrice = tp });
                aLong += (1m - stopExec / open) + o.MakerFee + (stopExec / open) * o.TakerFee;
            }
        }
        if (hasShort)
        {
            plan.ShortStop = center * Pow(g, n + o.StopBufferSteps);
            decimal stopExec = plan.ShortStop * (1m + o.StopSlippage);
            for (int k = 1; k <= n; k++)
            {
                decimal open = center * Pow(g, k);
                decimal tp = center * Pow(g, k - 1);
                plan.Slots.Add(new GridSlot { Index = idx++, IsLong = false, OpenPrice = open, TakeProfitPrice = tp });
                aShort += (stopExec / open - 1m) + o.MakerFee + (stopExec / open) * o.TakerFee;
            }
        }

        decimal a = Math.Max(aLong, aShort);
        decimal budget = o.RiskBudgetPct * capital;
        decimal q = a > 0m ? budget / a : 0m;

        decimal maxQByMargin = capital * o.Leverage * o.MaxMarginUse / n;
        if (q > maxQByMargin)
        {
            q = maxQByMargin;
            plan.Warnings.Add($"size capped by margin: {o.Leverage:0.#}× leverage holds {n} levels of {q:0.##} USDT");
        }
        if (q < o.MinOrderNotional)
        {
            reject = $"order_below_min:{q:0.##}<{o.MinOrderNotional}";
            return null;
        }

        plan.NotionalPerLevel = q;
        foreach (var s in plan.Slots) s.Qty = q / s.OpenPrice;

        plan.WorstCaseLoss = q * a;
        plan.MaxNotional = q * n;
        plan.MarginAtFullInventory = plan.MaxNotional / o.Leverage;
        plan.ProfitPerCycle = q * (step - 2m * o.MakerFee);

        if (hasLong)
        {
            var longs = plan.Slots.Where(s => s.IsLong).ToList();
            decimal qty = longs.Sum(s => s.Qty), cost = longs.Sum(s => s.Qty * s.OpenPrice);
            // equity(p) = capital − cost + qty·p ; liquidation when equity = MMR·qty·p
            decimal liq = (cost - capital) / (qty * (1m - o.MaintenanceMarginRate));
            plan.LiquidationLong = Math.Max(0m, liq);
            if (plan.LiquidationLong >= plan.LongStop)
                plan.Warnings.Add("long liquidation is above the stop — lower leverage or levels");
        }
        if (hasShort)
        {
            var shorts = plan.Slots.Where(s => !s.IsLong).ToList();
            decimal qty = shorts.Sum(s => s.Qty), proceeds = shorts.Sum(s => s.Qty * s.OpenPrice);
            // equity(p) = capital + proceeds − qty·p ; liquidation when equity = MMR·qty·p
            plan.LiquidationShort = (capital + proceeds) / (qty * (1m + o.MaintenanceMarginRate));
            if (plan.LiquidationShort <= plan.ShortStop)
                plan.Warnings.Add("short liquidation is below the stop — lower leverage or levels");
        }

        return plan;
    }

    internal static decimal Pow(decimal b, decimal e)
        => (decimal)Math.Pow((double)b, (double)e);
}
