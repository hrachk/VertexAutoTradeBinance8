using System.Globalization;
using System.Text.Json;
using VertexAutoTrade.Core.Trend;

namespace VertexAutoTradeBinance8.Web.Services;

/// <summary>
/// Runs the trend portfolio on a separate Demo book. Closed 1d klines come from Binance public REST
/// (no keys) once per UTC day; last prices every 5 s keep P&amp;L and the drawdown limit current.
/// State lives in {SharedData:Root}/trend-portfolio.json. No real orders are ever sent from here.
/// </summary>
public sealed class TrendPortfolioService : BackgroundService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly ILogger<TrendPortfolioService> _log;
    private readonly string _path;
    private readonly string _api;
    private readonly object _gate = new();
    private Dictionary<string, decimal> _px = new();
    private TrendBook? _book;
    private DateTime _nextTry, _priceUtc;
    private string? _problem;

    public event Action? Changed;

    public TrendPortfolioService(IConfiguration cfg, ILogger<TrendPortfolioService> log)
    {
        _log = log;
        _api = (cfg["TrendPortfolio:ApiBase"] ?? "https://fapi.binance.com").TrimEnd('/');
        var root = cfg["SharedData:Root"] ?? Path.Combine(AppContext.BaseDirectory, "vertex-data", "client_001");
        _path = Path.Combine(root, "trend-portfolio.json");
        Load();
    }

    /// <summary>A copy for the page, so rendering never races the loop.</summary>
    public (TrendBook? Book, Dictionary<string, decimal> Prices, DateTime PriceUtc, string? Problem) Snapshot()
    {
        lock (_gate)
            return (_book == null ? null : JsonSerializer.Deserialize<TrendBook>(JsonSerializer.Serialize(_book)), new(_px), _priceUtc, _problem);
    }

    public void Start(decimal capital, double targetVol)
    {
        if (capital < 100m) throw new InvalidOperationException("Capital must be at least 100 USDT.");
        // 15% reached the 25% drawdown limit in the 2023 replay, so 10% is the ceiling.
        if (targetVol is < 0.05 or > 0.10) throw new InvalidOperationException("Target volatility must be between 5% and 10%.");
        lock (_gate)
        {
            if (_book is { Halted: false }) throw new InvalidOperationException("The portfolio is already running.");
            _book = TrendBook.Start(capital, new TrendOptions { TargetVol = targetVol }, DateTime.UtcNow);
            _nextTry = default;
            Save();
        }
        _log.LogInformation("[TREND] started capital={cap} targetVol={vol:P0}", capital, targetVol);
        Changed?.Invoke();
    }

    public void CloseAll() => Change(b => b.CloseAll(_px, DateTime.UtcNow, "Closed by hand"));

    public void Resume() => Change(b => { if (b.Halted) b.Resume(); _nextTry = default; });

    private void Change(Action<TrendBook> act)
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
                TrendBook? book;
                lock (_gate) book = _book;
                if (book is { Halted: false })
                {
                    await PricesAsync(book.Options.Symbols, ct);
                    await DecideAsync(book, ct);
                    if (_problem != null) _log.LogInformation("[TREND] market data is back");
                    _problem = null;
                    Changed?.Invoke();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (_problem == null) _log.LogWarning(ex, "[TREND] no market data; retrying");
                _problem = ex.Message;
                Changed?.Invoke();
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task PricesAsync(string[] symbols, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(_api + "/fapi/v1/ticker/price", ct));
        var fresh = new Dictionary<string, decimal>();
        foreach (var e in doc.RootElement.EnumerateArray())
            if (e.GetProperty("symbol").GetString() is { } s && symbols.Contains(s))
                fresh[s] = Dec(e.GetProperty("price"));
        lock (_gate)
        {
            _px = fresh;
            _priceUtc = DateTime.UtcNow;
            if (_book != null && AllPriced(_book) && _book.CheckKill(_px, DateTime.UtcNow))
            {
                Save();
                _log.LogWarning("[TREND] {why}: every position closed", _book.Status);
            }
        }
    }

    private async Task DecideAsync(TrendBook book, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var lastClosed = now.Date.AddDays(-1);
        if (book.LastBarUtc >= lastClosed || now < _nextTry || now.TimeOfDay < TimeSpan.FromMinutes(2)) return;
        _nextTry = now.AddMinutes(1);

        var data = new Dictionary<string, List<DayBar>>();
        foreach (var s in book.Options.Symbols)
        {
            var bars = await DaysAsync(s, now, ct);
            if (bars.Count == 0 || bars[^1].OpenUtc != lastClosed)
                throw new InvalidOperationException($"{s}: yesterday's daily bar is not available yet");
            data[s] = bars;
        }
        lock (_gate)
        {
            if (!ReferenceEquals(book, _book) || !AllPriced(book, data.Keys)) return;
            int before = book.Fills.Count;
            if (!book.OnDailyClose(data, _px, lastClosed, now)) return;
            Save();
            _log.LogInformation("[TREND] decision for {day:yyyy-MM-dd}: {status}, trades={n}, equity={eq:0.00}",
                lastClosed, book.Status, Math.Max(0, book.Fills.Count - before), book.Equity(_px));
        }
    }

    private bool AllPriced(TrendBook b, IEnumerable<string>? also = null)
        => b.Positions.Select(p => p.Symbol).Concat(also ?? Array.Empty<string>()).All(s => _px.TryGetValue(s, out var p) && p > 0);

    private async Task<List<DayBar>> DaysAsync(string symbol, DateTime now, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync($"{_api}/fapi/v1/klines?symbol={symbol}&interval=1d&limit=500", ct));
        return doc.RootElement.EnumerateArray()
            .Select(r => new DayBar(DateTimeOffset.FromUnixTimeMilliseconds(r[0].GetInt64()).UtcDateTime, Dec(r[4])))
            .Where(b => b.OpenUtc.AddDays(1) <= now).ToList();
    }

    private static decimal Dec(JsonElement e) => decimal.Parse(e.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try { _book = JsonSerializer.Deserialize<TrendBook>(File.ReadAllText(_path), JsonOpts); }
        catch (Exception ex)
        {
            _log.LogError(ex, "[TREND] {path} is damaged; kept as .corrupt", _path);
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
        catch (Exception ex) { _log.LogError(ex, "[TREND] could not save {path}", _path); }
    }
}
