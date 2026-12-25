using System.Globalization;
using System.Text;
using System.Text.Json;
using VertexAutoTrade.Core.Liquidity;

namespace VertexAutoTrade.Backtest;

/// <summary>Replays LiquidityBook (the class the Web page runs) on 4-hour candles. Orders fill at the next open.</summary>
public static class LiquidityReplay
{
    /// <summary>Reads the 4h files of a clone of github.com/finom/static-klines (Binance spot).</summary>
    public static List<Bar4> LoadArchive(string root, string symbol)
    {
        var d = new SortedDictionary<DateTime, Bar4>();
        foreach (var f in Directory.GetFiles(Path.Combine(root, ".klines-cache", symbol, "4h"), "*.json"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            foreach (var r in doc.RootElement.EnumerateArray())
            {
                var t = DateTimeOffset.FromUnixTimeMilliseconds(r[0].GetInt64()).UtcDateTime;
                decimal V(int k) => decimal.Parse(r[k].GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);
                d[t] = new Bar4(t, V(1), V(2), V(3), V(4));
            }
        }
        return d.Values.ToList();
    }

    public static string Run(Dictionary<string, List<Bar4>> all, DateTime from, DateTime to, decimal capital, LiquidityOptions o, string? csv = null)
    {
        var book = LiquidityBook.Start(capital, o, from);
        var pos = all.ToDictionary(k => k.Key, _ => -1);
        var eq = new SortedDictionary<DateTime, decimal>();
        var log = new List<LiquidityTrade>();
        int skipped = 0;
        foreach (var t in all.Values.SelectMany(b => b.Select(x => x.OpenUtc)).Distinct().Order())
        {
            var data = new Dictionary<string, (IReadOnlyList<Bar4>, int)>();
            var fill = new Dictionary<string, decimal>();
            foreach (var (s, b) in all)
            {
                if (pos[s] + 1 < b.Count && b[pos[s] + 1].OpenUtc == t) pos[s]++;
                if (pos[s] < 0 || b[pos[s]].OpenUtc != t) continue;
                data[s] = (b, pos[s]);
                if (pos[s] + 1 < b.Count) fill[s] = b[pos[s] + 1].Open;
            }
            if (t < from || t >= to) continue;
            int n = book.Trades.Count == 1000 ? -1 : book.Trades.Count;
            book.OnBar(data, t, fill);
            if (n >= 0) log.AddRange(book.Trades.Skip(n));
            skipped += book.Reads.Count(r => r.Verdict.StartsWith("Order below"));
            eq[t.Date] = book.Equity(data.ToDictionary(k => k.Key, k => k.Value.Item1[k.Value.Item2].Close));
        }
        var v = eq.Values.ToArray();
        var ret = v.Skip(1).Select((x, i) => (double)(x / v[i] - 1m)).ToArray();
        double mean = ret.Average(), sd = Math.Sqrt(ret.Sum(x => (x - mean) * (x - mean)) / (ret.Length - 1));
        double total = (double)(v[^1] / capital);
        var sb = new StringBuilder();
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"{from:yyyy-MM-dd} to {eq.Keys.Last():yyyy-MM-dd}, risk {o.RiskPerTrade:P1}: {capital:0} -> {v[^1]:0} USDT, per year {Math.Pow(total, 365.0 / v.Length) - 1:P1}, Sharpe {mean / sd * Math.Sqrt(365):F2}, max drawdown {book.MaxDrawdown:P1}"));
        if (log.Count > 0)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  {log.Count} trades, {log.Count(x => x.Pnl > 0) * 100.0 / log.Count:F0}% winners, average {log.Average(x => x.R):F2}R, costs {book.CostsPaid:0}, orders below the minimum {skipped}, halted {book.Halted}"));
        decimal prev = capital;
        foreach (var y in eq.GroupBy(x => x.Key.Year))
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  {y.Key}: {y.Last().Value / prev - 1m:P1}"));
            prev = y.Last().Value;
        }
        if (csv != null)
            File.WriteAllLines(csv, log.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Symbol},{x.Side},{x.OpenedUtc:O},{x.ClosedUtc:O},{x.Entry},{x.Exit},{x.R:F4}")));
        return sb.ToString();
    }
}
