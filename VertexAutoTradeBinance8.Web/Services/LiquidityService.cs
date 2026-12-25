using System.Globalization;
using System.Text.Json;
using VertexAutoTrade.Core.Liquidity;

namespace VertexAutoTradeBinance8.Web.Services;

/// <summary>
/// Runs the liquidity breakout on a separate Demo book. Closed 4h klines come from Binance public REST
/// (no keys) after every 4-hour close; last prices every 5 s watch the stops and the drawdown limit.
/// Candles missed while the PC was off are replayed in order, so stops settle at the prices of that time.
/// State lives in {SharedData:Root}/liquidity-book.json. No real orders are ever sent from here.
/// </summary>
public sealed class LiquidityService : BackgroundService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly TimeSpan Bar = TimeSpan.FromHours(4);

    private readonly ILogger<LiquidityService> _log;
    private readonly string _path, _api;
    private readonly object _gate = new();
    private Dictionary<string, decimal> _px = new();
    private LiquidityBook? _book;
    private DateTime _nextTry;
    private string? _problem;

    public event Action? Changed;

    public LiquidityService(IConfiguration cfg, ILogger<LiquidityService> log)
    {
        _log = log;
        _api = (cfg["Liquidity:ApiBase"] ?? "https://fapi.binance.com").TrimEnd('/');
        var root = cfg["SharedData:Root"] ?? Path.Combine(AppContext.BaseDirectory, "vertex-data", "client_001");
        _path = Path.Combine(root, "liquidity-book.json");
        Load();
    }

    /// <summary>A copy for the page, so rendering never races the loop.</summary>
    public (LiquidityBook? Book, Dictionary<string, decimal> Prices, string? Problem) Snapshot()
    {
        lock (_gate)
            return (_book == null ? null : JsonSerializer.Deserialize<LiquidityBook>(JsonSerializer.Serialize(_book)), new(_px), _problem);
    }

    public void Start(decimal capital, decimal risk)
    {
        if (capital < 500m) throw new InvalidOperationException("Start with at least 500 USDT: below that most orders are under the Binance minimum.");
        if (risk is < 0.005m or > 0.01m) throw new InvalidOperationException("Risk per trade must be between 0.5% and 1%.");
        lock (_gate)
        {
            if (_book is { Halted: false }) throw new InvalidOperationException("The book is already running.");
            _book = LiquidityBook.Start(capital, new LiquidityOptions { RiskPerTrade = risk }, DateTime.UtcNow);
            _nextTry = default;
            Save();
        }
        _log.LogInformation("[LIQ] started capital={cap} risk={risk:P1}", capital, risk);
        Changed?.Invoke();
    }

    public void CloseAll() => Change(b => b.CloseAll(_px, DateTime.UtcNow, "Closed by hand"));

    public void Resume() => Change(b => { if (b.Halted) b.Resume(); _nextTry = default; });

    private void Change(Action<LiquidityBook> act)
    {
        lock (_gate)
        {
            if (_book == null) return;
            act(_book);
            Save();
        }
        Changed?.Invoke();
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                LiquidityBook? book;
                lock (_gate) book = _book;
                if (book is { Halted: false })
                {
                    var px = await PricesAsync(book.Options.Symbols, ct);
                    // Candles first: after an outage the stops must settle at the prices of that time, not at today's.
                    if (await CandlesAsync(book, px, ct)) Watch(book, px);
                    if (_problem != null) _log.LogInformation("[LIQ] market data is back");
                    _problem = null;
                    Changed?.Invoke();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (_problem == null) _log.LogWarning(ex, "[LIQ] no market data; retrying");
                _problem = ex.Message;
                Changed?.Invoke();
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
        }
    }

    private void Watch(LiquidityBook book, Dictionary<string, decimal> px)
    {
        lock (_gate)
        {
            _px = px;
            int before = book.Trades.Count;
            // Positions without a fresh price are valued at entry, so skip the check until all are priced.
            if (!ReferenceEquals(book, _book) || book.Positions.Any(p => !px.ContainsKey(p.Symbol))) return;
            if (!book.OnPrice(px, DateTime.UtcNow)) return;
            Save();
            foreach (var t in book.Trades.Skip(before))
                _log.LogInformation("[LIQ] {why} {sym} at {px}: {r:+0.00;-0.00}R, {pnl:+0.00;-0.00} USDT", t.Why, t.Symbol, t.Exit, t.R, t.Pnl);
        }
    }

    /// <summary>True when the book is up to date with the last closed candle.</summary>
    private async Task<bool> CandlesAsync(LiquidityBook book, Dictionary<string, decimal> px, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var last = new DateTime(now.Ticks - now.Ticks % Bar.Ticks, DateTimeKind.Utc) - Bar;
        if (book.LastBarUtc >= last) return true;
        if (now < _nextTry) return false;
        // Give Binance a few seconds to finalise the candle; stops keep being watched meanwhile.
        if (now - (last + Bar) < TimeSpan.FromSeconds(5)) return book.LastBarUtc == last - Bar;
        _nextTry = now.AddSeconds(30);

        var all = new Dictionary<string, List<Bar4>>();
        foreach (var s in book.Options.Symbols)
        {
            var b = await BarsAsync(s, now, ct);
            if (b.Count == 0 || b[^1].OpenUtc != last) throw new InvalidOperationException($"{s}: the last 4h candle is not available yet");
            all[s] = b;
        }
        lock (_gate)
        {
            if (!ReferenceEquals(book, _book)) return false;
            for (var t = book.LastBarUtc + Bar ?? last; t <= last; t += Bar)
            {
                var data = new Dictionary<string, (IReadOnlyList<Bar4>, int)>();
                foreach (var (s, b) in all)
                {
                    int i = b.FindIndex(x => x.OpenUtc == t);
                    if (i >= 0) data[s] = (b, i);
                }
                book.OnBar(data, t, t == last ? px : null);
            }
            Save();
            _log.LogInformation("[LIQ][BAR] {t:yyyy-MM-dd HH:mm} {status}, BTC regime={reg}, equity={eq:0.00} | {reads}", last, book.Status,
                book.Regime, book.Equity(px), string.Join("; ", book.Reads.Where(r => r.Event != LiquidityEvent.None).Select(r => $"{r.Symbol} {r.Event}: {r.Verdict}")));
        }
        return true;
    }

    private async Task<Dictionary<string, decimal>> PricesAsync(string[] symbols, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(_api + "/fapi/v1/ticker/price", ct));
        var d = new Dictionary<string, decimal>();
        foreach (var e in doc.RootElement.EnumerateArray())
            if (e.GetProperty("symbol").GetString() is { } s && symbols.Contains(s) && Dec(e.GetProperty("price")) is > 0 and var p)
                d[s] = p;
        return d;
    }

    private async Task<List<Bar4>> BarsAsync(string symbol, DateTime now, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync($"{_api}/fapi/v1/klines?symbol={symbol}&interval=4h&limit=1000", ct));
        return doc.RootElement.EnumerateArray()
            .Select(r => new Bar4(DateTimeOffset.FromUnixTimeMilliseconds(r[0].GetInt64()).UtcDateTime, Dec(r[1]), Dec(r[2]), Dec(r[3]), Dec(r[4])))
            .Where(b => b.OpenUtc + Bar <= now).ToList();
    }

    private static decimal Dec(JsonElement e) => decimal.Parse(e.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try { _book = JsonSerializer.Deserialize<LiquidityBook>(File.ReadAllText(_path)); }
        catch (Exception ex)
        {
            _log.LogError(ex, "[LIQ] {path} is damaged; kept as .corrupt", _path);
            try { File.Copy(_path, _path + ".corrupt", overwrite: true); } catch { /* the log line above is enough */ }
        }
    }

    /// <summary>Call inside the lock.</summary>
    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_book));
            File.Move(_path + ".tmp", _path, overwrite: true);
        }
        catch (Exception ex) { _log.LogError(ex, "[LIQ] could not save {path}", _path); }
    }
}
