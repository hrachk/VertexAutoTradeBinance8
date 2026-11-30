using System.Globalization;
using System.Text;
using System.Text.Json;
using Binance.Net.Objects.Models.Futures;
using VertexAutoTrade.Core.Grid;

namespace VertexAutoTrade.Backtest;

/// <summary>Reads the Engine's own kline cache ({SharedData:Root}\datadb\SYMBOL\5m.json …).</summary>
public static class DatadbStore
{
    private static readonly Dictionary<string, string> FileNames = new()
    {
        ["5m"] = "5m.json", ["15m"] = "15m.json", ["1h"] = "1H.json", ["4h"] = "4H.json", ["1d"] = "1D.json",
    };

    public static List<BinanceFuturesUsdtKline> Load(string root, string symbol, string interval)
    {
        var path = Path.Combine(root, symbol, FileNames[interval]);
        var dur = KlineStore.Duration(interval);
        using var fs = File.OpenRead(path);
        using var doc = JsonDocument.Parse(fs);
        var list = new List<BinanceFuturesUsdtKline>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            var t = DateTimeOffset.FromUnixTimeMilliseconds(e.GetProperty("OpenTime").GetInt64()).UtcDateTime;
            decimal close = e.GetProperty("Close").GetDecimal(), vol = e.GetProperty("Volume").GetDecimal();
            list.Add(new BinanceFuturesUsdtKline
            {
                OpenTime = t, CloseTime = t + dur,
                OpenPrice = e.GetProperty("Open").GetDecimal(), HighPrice = e.GetProperty("High").GetDecimal(),
                LowPrice = e.GetProperty("Low").GetDecimal(), ClosePrice = close, Volume = vol, QuoteVolume = vol * close,
            });
        }
        return list.GroupBy(k => k.OpenTime).Select(g => g.First()).OrderBy(k => k.OpenTime).ToList();
    }
}

/// <summary>
/// Replays GridController (the same class the Web Grid Lab runs) on 5m bars with the
/// 1h regime fed as each hour closes. One grid per symbol, 1000 USDT each.
/// </summary>
public static class GridReplay
{
    public static string Run(IEnumerable<(string Symbol, List<BinanceFuturesUsdtKline> M5, List<BinanceFuturesUsdtKline> H1)> data,
        DateTime fromUtc, GridOptions opts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| Symbol | Return | Buy & hold | Max drawdown | Cycles | Stops | Fees |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        decimal sum = 0; int n = 0;
        foreach (var (sym, m5, h1) in data)
        {
            const decimal cap = 1000m;
            var c = new GridController { Symbol = sym, Options = opts, Capital = cap, PeakEquity = cap };
            var hb = new List<HourBar>();
            int hi = 0;
            decimal first = 0, last = 0;
            foreach (var k in m5)
            {
                while (hi < h1.Count && h1[hi].OpenTime.AddHours(1) <= k.OpenTime)
                {
                    var b = h1[hi++];
                    hb.Add(new HourBar(b.OpenTime, b.OpenPrice, b.HighPrice, b.LowPrice, b.ClosePrice));
                    if (b.OpenTime.AddHours(1) >= fromUtc && hb.Count > opts.SlowEma)
                        c.OnHourBar(hb.Count > 500 ? hb.GetRange(hb.Count - 500, 500) : hb, b.OpenTime.AddHours(1));
                }
                if (k.OpenTime < fromUtc) continue;
                if (first == 0) first = k.OpenPrice;
                last = k.ClosePrice;
                c.OnPath(GridBot.BarPath(k.OpenPrice, k.HighPrice, k.LowPrice, k.ClosePrice), k.OpenTime);
            }
            if (first == 0) continue;
            if (c.Bot != null) c.StopAndClose(last, DateTime.UtcNow, "end of test");
            decimal ret = (c.Equity(last) - cap) / cap;
            sum += ret; n++;
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {sym} | {ret:P1} | {last / first - 1m:P1} | {c.MaxDrawdown:P1} | {c.CyclesTotal} | {c.Stops} | {c.FeesTotal:F0} |"));
        }
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"\nAverage return: {(n == 0 ? 0 : sum / n):P1} over {n} symbols"));
        return sb.ToString();
    }
}
