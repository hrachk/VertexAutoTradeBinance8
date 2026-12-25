using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using VertexAutoTrade.Core.Analysis;
using VertexAutoTradeBinance8.Web.Models;

namespace VertexAutoTradeBinance8.Web.Services;

public sealed record Quote(decimal Last, decimal ChangePct, decimal High, decimal Low, decimal QuoteVolume);

/// <summary>
/// True 24-hour figures, funding and multi-timeframe candles for the terminal, from Binance public REST.
/// No keys and no orders. Polls only while a page is open, and shares one copy between all pages.
/// </summary>
public sealed class MarketPulseService : BackgroundService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly ILogger<MarketPulseService> _log;
    private readonly HistoricalDataReaderService _files;
    private readonly string _api;
    private volatile Dictionary<string, Quote> _quotes = new();
    private volatile Dictionary<string, (decimal Rate, DateTime Next)> _funding = new();
    private readonly ConcurrentDictionary<string, (DateTime At, IReadOnlyList<Candle> C)> _bars = new();
    private long _lastAsk;
    private DateTime _fundingAt;
    private bool _down;

    public MarketPulseService(IConfiguration cfg, HistoricalDataReaderService files, ILogger<MarketPulseService> log)
    {
        _files = files; _log = log;
        _api = (cfg["Market:ApiBase"] ?? "https://fapi.binance.com").TrimEnd('/');
    }

    public DateTime UpdatedUtc { get; private set; }
    public void Touch() => Interlocked.Exchange(ref _lastAsk, DateTime.UtcNow.Ticks);
    public IEnumerable<string> Symbols() => _quotes.Where(q => q.Key.EndsWith("USDT") && q.Value.QuoteVolume > 0).Select(q => q.Key);
    public Quote? Get(string symbol) => (DateTime.UtcNow - UpdatedUtc).TotalMinutes < 3 && _quotes.TryGetValue(symbol, out var q) ? q : null;
    public (decimal Rate, DateTime Next)? Funding(string symbol) => _funding.TryGetValue(symbol, out var f) && f.Next > DateTime.UtcNow ? f : null;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastAsk) < TimeSpan.FromSeconds(40).Ticks)
            {
                try
                {
                    using var d = JsonDocument.Parse(await Http.GetStringAsync(_api + "/fapi/v1/ticker/24hr", ct));
                    var q = new Dictionary<string, Quote>();
                    foreach (var e in d.RootElement.EnumerateArray())
                        q[e.GetProperty("symbol").GetString()!] = new(D(e, "lastPrice"), D(e, "priceChangePercent"), D(e, "highPrice"), D(e, "lowPrice"), D(e, "quoteVolume"));
                    _quotes = q; UpdatedUtc = DateTime.UtcNow;
                    if ((DateTime.UtcNow - _fundingAt).TotalSeconds > 60)
                    {
                        using var p = JsonDocument.Parse(await Http.GetStringAsync(_api + "/fapi/v1/premiumIndex", ct));
                        _funding = p.RootElement.EnumerateArray().Where(e => e.GetProperty("nextFundingTime").GetInt64() > 0)
                            .ToDictionary(e => e.GetProperty("symbol").GetString()!, e => (D(e, "lastFundingRate"), DateTimeOffset.FromUnixTimeMilliseconds(e.GetProperty("nextFundingTime").GetInt64()).UtcDateTime));
                        _fundingAt = DateTime.UtcNow;
                    }
                    if (_down) { _down = false; _log.LogInformation("[PULSE] Binance market data is back"); }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    if (!_down) _log.LogWarning("[PULSE] No 24h figures from Binance: {msg}. Pages use saved candles.", ex.Message);
                    _down = true;
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(_down ? 30 : 15), ct); } catch (OperationCanceledException) { }
        }
    }

    private static decimal D(JsonElement e, string n) => decimal.Parse(e.GetProperty(n).GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>The Analysis panel's reading of one symbol. Null until enough candles are known.</summary>
    public async Task<Brief?> BriefAsync(string symbol, decimal price, CancellationToken ct = default)
    {
        var names = new[] { ("15m", 120), ("1h", 160), ("4h", 200), ("1d", 120) };
        var got = await Task.WhenAll(names.Select(n => BarsAsync(symbol, n.Item1, n.Item2, ct)));
        var map = names.Select((n, i) => (n.Item1, got[i])).Where(x => x.Item2.Count > 0).ToDictionary(x => x.Item1, x => x.Item2);
        return BriefRules.Build(symbol, price, map, Funding(symbol)?.Rate);
    }

    private async Task<IReadOnlyList<Candle>> BarsAsync(string symbol, string tf, int n, CancellationToken ct)
    {
        var key = symbol + tf;
        if (_bars.TryGetValue(key, out var hit) && (DateTime.UtcNow - hit.At).TotalSeconds < 60) return hit.C;
        IReadOnlyList<Candle> c = [];
        if (!_down)
            try
            {
                using var d = JsonDocument.Parse(await Http.GetStringAsync($"{_api}/fapi/v1/klines?symbol={Uri.EscapeDataString(symbol)}&interval={tf}&limit={n}", ct));
                decimal P(JsonElement e) => decimal.Parse(e.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);
                c = d.RootElement.EnumerateArray().Select(e => new Candle(e[0].GetInt64(), P(e[1]), P(e[2]), P(e[3]), P(e[4]), P(e[5]))).ToList();
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* the archive below is the fallback */ }
        if (c.Count == 0)
            c = (await _files.LoadAsync(symbol, tf, ct)).TakeLast(n).Select(k => new Candle(k.OpenTime, k.Open, k.High, k.Low, k.Close, k.Volume)).ToList();
        if (_bars.Count > 400) _bars.Clear();
        _bars[key] = (DateTime.UtcNow, c);
        return c;
    }
}

/// <summary>24-hour figures of one coin: from Binance when known, otherwise from the candles on hand.</summary>
public sealed record DayStats(decimal Last, decimal? Chg, decimal High, decimal Low, decimal Vol, string Line)
{
    public static readonly DayStats None = new(0, null, 0, 0, 0, "");

    public static DayStats For(string symbol, List<MarketSeries>? list, Quote? q)
    {
        // The finest series that still spans a day gives the best picture; the newest close is the live price.
        MarketSeries? day = null; decimal last = 0; long newest = 0;
        foreach (var s in list ?? [])
        {
            if (s.Klines.Count < 2) continue;
            var k = s.Klines; long step = Math.Max(1, k[^1].OpenTime - k[^2].OpenTime), span = k[^1].OpenTime - k[0].OpenTime;
            if (k[^1].OpenTime > newest || last == 0) { newest = k[^1].OpenTime; last = k[^1].Close; }
            if (span >= 23 * 3_600_000L && step <= 4 * 3_600_000L && (day == null || step < day.Klines[^1].OpenTime - day.Klines[^2].OpenTime)) day = s;
        }
        if (last == 0) last = q?.Last ?? 0;
        if (last == 0) return None;
        string line = ""; decimal hi = q?.High ?? 0, lo = q?.Low ?? 0, vol = q?.QuoteVolume ?? 0; decimal? chg = q?.ChangePct;
        if (day != null)
        {
            var kl = day.Klines; long from = kl[^1].OpenTime - 86_400_000L; int i0 = kl.Count - 1;
            while (i0 > 0 && kl[i0 - 1].OpenTime >= from) i0--;
            int n = kl.Count - i0, stride = Math.Max(1, n / 24);
            decimal a = decimal.MaxValue, b = 0, v = 0;
            for (int i = i0; i < kl.Count; i++) { a = Math.Min(a, kl[i].Low); b = Math.Max(b, kl[i].High); v += kl[i].Volume * kl[i].Close; }
            if (q == null) { hi = b; lo = a; vol = v; chg = kl[i0].Open > 0 ? (last / kl[i0].Open - 1) * 100 : null; }
            var pts = new List<decimal>(); for (int i = i0; i < kl.Count; i += stride) pts.Add(kl[i].Close); pts.Add(last);
            decimal mn = pts.Min(), rg = Math.Max(pts.Max() - mn, 0.00000001m);
            line = string.Join(' ', pts.Select((p, i) => FormattableString.Invariant($"{60.0 * i / (pts.Count - 1):0.#},{(double)(19 - (p - mn) / rg * 18):0.#}")));
        }
        return new DayStats(last, chg, hi, lo, vol, line);
    }
}
