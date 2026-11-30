using System.Globalization;
using System.Text.Json;
using VertexAutoTrade.Core.Grid;

namespace VertexAutoTradeBinance8.Web.Services;

/// <summary>One grid as stored in grid-lab.json.</summary>
public sealed class GridLabEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public GridController Grid { get; set; } = new();
    public DateTime? LastHourBarUtc { get; set; }
}

public sealed class GridLabState
{
    public List<GridLabEntry> Grids { get; set; } = new();
}

/// <summary>
/// Grid Lab: trend-aligned grids on a separate Demo book. Prices come from Binance public
/// REST (no keys): last price every 2 s for the path, closed 1h klines once an hour for
/// the regime (ER, ATR, EMA trend). Fills are simulated as limit fills at the level
/// (maker fee) and stops as market fills (taker fee + slippage), exactly as in the
/// backtest (GridController/GridBot from VertexAutoTrade.Core). State is kept in
/// {SharedData:Root}/grid-lab.json so a restart resumes every grid where it was.
/// No real orders are ever sent from here.
/// </summary>
public sealed class GridLabService : BackgroundService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false, PropertyNameCaseInsensitive = true };

    private readonly ILogger<GridLabService> _log;
    private readonly string _path;
    private readonly object _gate = new();
    private GridLabState _state = new();
    private readonly Dictionary<string, decimal> _lastPrice = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;

    public event Action? Changed;

    public GridLabService(IConfiguration cfg, ILogger<GridLabService> log)
    {
        _log = log;
        var root = cfg["SharedData:Root"] ?? Path.Combine(AppContext.BaseDirectory, "vertex-data", "client_001");
        _path = Path.Combine(root, "grid-lab.json");
        Load();
    }

    // ── Read API for the page ─────────────────────────────────────────
    public IReadOnlyList<GridLabEntry> Snapshot()
    {
        lock (_gate)
            return JsonSerializer.Deserialize<List<GridLabEntry>>(JsonSerializer.Serialize(_state.Grids, JsonOpts), JsonOpts) ?? new();
    }

    public decimal PriceOf(string symbol)
    {
        lock (_gate) return _lastPrice.TryGetValue(symbol, out var p) ? p : 0m;
    }

    /// <summary>Plan preview for the create form (nothing is started).</summary>
    public async Task<(GridPlan? plan, string? reject, decimal price, decimal atrPct, decimal er, int trend)> PreviewAsync(
        string symbol, decimal capital, GridOptions o, CancellationToken ct = default)
    {
        var bars = await LoadHourBarsAsync(symbol, ct);
        if (bars.Count < o.SlowEma) return (null, "not enough 1h history", 0m, 0m, 0m, 0);
        decimal price = bars[^1].Close;
        decimal atr = GridRegime.AtrPct(bars);
        decimal er = GridRegime.EfficiencyRatio(bars, o.ErWindow);
        int trend = GridRegime.TrendSign(bars, o.FastEma, o.SlowEma);
        var opts = Clone(o);
        if (o.AutoBias) opts.Mode = trend > 0 ? GridMode.Long : trend < 0 ? GridMode.Short : o.Mode;
        var plan = GridPlanner.Build(opts, price, atr, capital, out var reject);
        return (plan, reject, price, atr, er, trend);
    }

    // ── Commands ──────────────────────────────────────────────────────
    public string Create(string symbol, decimal capital, GridOptions o)
    {
        symbol = symbol.Trim().ToUpperInvariant();
        if (!symbol.EndsWith("USDT")) symbol += "USDT";
        var e = new GridLabEntry
        {
            Grid = new GridController { Symbol = symbol, Options = o, Capital = capital, PeakEquity = capital },
        };
        lock (_gate)
        {
            if (_state.Grids.Any(g => g.Grid.Symbol == symbol && g.Grid.Status != GridStatus.Stopped))
                throw new InvalidOperationException($"{symbol} already has an active grid");
            _state.Grids.Add(e);
            _dirty = true;
        }
        _log.LogInformation("[GRID] created {sym} capital={cap} step={step}×ATR levels={n} autoBias={ab}",
            symbol, capital, o.AtrStepMult, o.LevelsPerSide, o.AutoBias);
        Changed?.Invoke();
        return e.Id;
    }

    public void StopAndClose(string id)
    {
        lock (_gate)
        {
            var e = _state.Grids.FirstOrDefault(g => g.Id == id);
            if (e == null) return;
            var px = _lastPrice.TryGetValue(e.Grid.Symbol, out var p) ? p : e.Grid.LastPrice;
            e.Grid.StopAndClose(px, DateTime.UtcNow);
            _dirty = true;
        }
        Changed?.Invoke();
    }

    public void Restart(string id)
    {
        lock (_gate)
        {
            var e = _state.Grids.FirstOrDefault(g => g.Id == id);
            if (e == null) return;
            e.Grid.Restart();
            e.LastHourBarUtc = null; // re-evaluate the regime right away
            _dirty = true;
        }
        Changed?.Invoke();
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            var e = _state.Grids.FirstOrDefault(g => g.Id == id);
            if (e == null || e.Grid.Bot is { HasOpenLots: true }) return; // close first
            _state.Grids.Remove(e);
            _dirty = true;
        }
        Changed?.Invoke();
    }

    // ── Loop ──────────────────────────────────────────────────────────
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation("[GRID] Grid Lab started, state {path}, grids={n}", _path, _state.Grids.Count);
        var lastSave = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                List<string> symbols;
                lock (_gate) symbols = _state.Grids.Where(g => g.Grid.Status != GridStatus.Stopped)
                    .Select(g => g.Grid.Symbol).Distinct().ToList();

                if (symbols.Count > 0)
                {
                    await HourlyAsync(ct);
                    await TickAsync(symbols, ct);
                }

                if (_dirty && DateTime.UtcNow - lastSave > TimeSpan.FromSeconds(5))
                {
                    Save();
                    lastSave = DateTime.UtcNow;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[GRID] loop error (continuing)");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ContinueWith(_ => { });
        }
        Save();
    }

    private async Task TickAsync(List<string> symbols, CancellationToken ct)
    {
        var json = await Http.GetStringAsync("https://fapi.binance.com/fapi/v1/ticker/price", ct);
        using var doc = JsonDocument.Parse(json);
        var now = DateTime.UtcNow;
        var fresh = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var s = el.GetProperty("symbol").GetString() ?? "";
            if (!symbols.Contains(s, StringComparer.OrdinalIgnoreCase)) continue;
            if (decimal.TryParse(el.GetProperty("price").GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) && p > 0)
                fresh[s] = p;
        }

        bool changed = false;
        lock (_gate)
        {
            foreach (var e in _state.Grids)
            {
                if (!fresh.TryGetValue(e.Grid.Symbol, out var p)) continue;
                var prev = _lastPrice.TryGetValue(e.Grid.Symbol, out var q) ? q : p;
                int fillsBefore = e.Grid.Bot?.RecentFills.Count ?? 0;
                var statusBefore = e.Grid.Status;
                e.Grid.OnPath(new[] { prev, p }, now);
                if ((e.Grid.Bot?.RecentFills.Count ?? 0) != fillsBefore || e.Grid.Status != statusBefore)
                {
                    changed = true;
                    _dirty = true;
                    LogFills(e, fillsBefore);
                }
            }
            foreach (var kv in fresh) _lastPrice[kv.Key] = kv.Value;
        }
        if (changed) Changed?.Invoke();
        else Changed?.Invoke(); // prices moved: refresh the page's P&L
    }

    private async Task HourlyAsync(CancellationToken ct)
    {
        var hourStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, 0, 0, DateTimeKind.Utc);
        List<GridLabEntry> due;
        lock (_gate) due = _state.Grids.Where(g => g.Grid.Status != GridStatus.Stopped
                                                   && (g.LastHourBarUtc == null || g.LastHourBarUtc < hourStart)).ToList();
        foreach (var e in due)
        {
            var bars = await LoadHourBarsAsync(e.Grid.Symbol, ct);
            if (bars.Count < e.Grid.Options.SlowEma) continue;
            lock (_gate)
            {
                var before = e.Grid.Status;
                e.Grid.OnHourBar(bars, DateTime.UtcNow);
                e.LastHourBarUtc = hourStart;
                _dirty = true;
                if (before != e.Grid.Status)
                    _log.LogInformation("[GRID][{sym}] {from} → {to}: {why} (ER {er:0.00}, ATR {atr:P2}, trend {tr})",
                        e.Grid.Symbol, before, e.Grid.Status, e.Grid.StatusReason, e.Grid.LastEr, e.Grid.LastAtrPct, e.Grid.LastTrend);
            }
        }
        if (due.Count > 0) Changed?.Invoke();
    }

    private void LogFills(GridLabEntry e, int fromIndex)
    {
        var fills = e.Grid.Bot?.RecentFills;
        if (fills == null) return;
        for (int i = Math.Max(0, fromIndex); i < fills.Count; i++)
        {
            var f = fills[i];
            _log.LogInformation("[GRID][{sym}] {kind} {side} {qty:0.####} @ {px} pnl={pnl:+0.00;-0.00} fee={fee:0.000}",
                e.Grid.Symbol, f.Kind, f.IsLong ? "LONG" : "SHORT", f.Qty, f.Price, f.Pnl, f.Fee);
        }
    }

    /// <summary>Closed 1h bars (the forming bar is dropped), oldest first.</summary>
    private static async Task<List<HourBar>> LoadHourBarsAsync(string symbol, CancellationToken ct)
    {
        var url = $"https://fapi.binance.com/fapi/v1/klines?symbol={Uri.EscapeDataString(symbol)}&interval=1h&limit=500";
        var json = await Http.GetStringAsync(url, ct);
        using var doc = JsonDocument.Parse(json);
        var list = new List<HourBar>();
        var now = DateTime.UtcNow;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var open = DateTimeOffset.FromUnixTimeMilliseconds(r[0].GetInt64()).UtcDateTime;
            if (open.AddHours(1) > now) continue;
            list.Add(new HourBar(open, D(r[1]), D(r[2]), D(r[3]), D(r[4])));
        }
        return list;

        static decimal D(JsonElement e) => decimal.Parse(e.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    // ── Persistence ───────────────────────────────────────────────────
    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _state = JsonSerializer.Deserialize<GridLabState>(fs, JsonOpts) ?? new();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[GRID] could not read {path}; starting empty (file kept as .corrupt)", _path);
            try { File.Copy(_path, _path + ".corrupt", overwrite: true); } catch { }
            _state = new();
        }
    }

    private void Save()
    {
        try
        {
            string json;
            lock (_gate)
            {
                json = JsonSerializer.Serialize(_state, JsonOpts);
                _dirty = false;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[GRID] save failed");
            _dirty = true;
        }
    }

    public static GridOptions Clone(GridOptions o)
        => JsonSerializer.Deserialize<GridOptions>(JsonSerializer.Serialize(o))!;
}
