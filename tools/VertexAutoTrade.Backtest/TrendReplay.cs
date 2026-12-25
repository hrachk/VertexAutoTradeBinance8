using System.Globalization;
using System.Text;
using System.Text.Json;
using VertexAutoTrade.Core.Trend;

namespace VertexAutoTrade.Backtest;

/// <summary>Replays TrendBook (the class the Web page runs) on daily bars, year by year.</summary>
public static class TrendReplay
{
    /// <summary>Reads the 1d files of a clone of github.com/finom/static-klines (Binance spot, 2017 onwards).</summary>
    public static List<DayBar> LoadArchive(string root, string symbol)
    {
        var list = new SortedDictionary<DateTime, decimal>();
        foreach (var f in Directory.GetFiles(Path.Combine(root, ".klines-cache", symbol, "1d"), "*.json"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            foreach (var r in doc.RootElement.EnumerateArray())
                list[DateTimeOffset.FromUnixTimeMilliseconds(r[0].GetInt64()).UtcDateTime] =
                    decimal.Parse(r[4].GetString()!, CultureInfo.InvariantCulture);
        }
        return list.Select(kv => new DayBar(kv.Key, kv.Value)).ToList();
    }

    public static string Run(Dictionary<string, List<DayBar>> all, DateTime from, DateTime to, TrendOptions o)
    {
        const decimal cap = 10000m;
        var book = TrendBook.Start(cap, o, from);
        var idx = all.ToDictionary(k => k.Key, k => k.Value.ToDictionary(b => b.OpenUtc));
        var daily = new List<(DateTime Day, decimal Eq)>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            var data = new Dictionary<string, List<DayBar>>();
            var px = new Dictionary<string, decimal>();
            foreach (var (s, bars) in all)
            {
                if (!idx[s].TryGetValue(d, out var bar)) continue;
                px[s] = bar.Close;
                int end = bars.BinarySearch(bar, Comparer<DayBar>.Create((a, b) => a.OpenUtc.CompareTo(b.OpenUtc))) + 1;
                data[s] = bars.GetRange(Math.Max(0, end - 500), Math.Min(500, end));
            }
            if (px.Count == 0) continue;
            book.OnDailyClose(data, px, d, d.AddDays(1));
            daily.Add((d, book.Equity(px)));
        }

        var sb = new StringBuilder();
        var r = daily.Skip(1).Select((x, i) => (double)(x.Eq / daily[i].Eq - 1m)).ToArray();
        double mean = r.Average(), sd = Math.Sqrt(r.Sum(x => (x - mean) * (x - mean)) / (r.Length - 1));
        double total = (double)(daily[^1].Eq / cap), years = r.Length / 365.0;
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"{from:yyyy-MM-dd} to {daily[^1].Day:yyyy-MM-dd}: total {total - 1:P1}, per year {Math.Pow(total, 1 / years) - 1:P1}, Sharpe {mean / sd * Math.Sqrt(365):F2}, max drawdown {book.MaxDrawdown:P1}, fees {book.FeesPaid / cap:P1}, halted {book.Halted}"));
        decimal prev = cap;
        foreach (var y in daily.GroupBy(x => x.Day.Year))
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  {y.Key}: {y.Last().Eq / prev - 1m:P1}"));
            prev = y.Last().Eq;
        }
        return sb.ToString();
    }
}
