using VertexAutoTradeBinance8.Services.Ws;

public sealed class BinanceUserDataHostedService : IHostedService
{
    private readonly BinanceUserDataSubscriber _sub;
    private readonly ILogger<BinanceUserDataHostedService> _log;

    public BinanceUserDataHostedService(BinanceUserDataSubscriber sub, ILogger<BinanceUserDataHostedService> log)
    {
        _log = log;
        _sub = sub;
    }

    /// <summary>The account stream is optional: its failure must not take the whole Engine down.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        try { await _sub.StartAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "[USERDATA] account stream did not start; the Engine continues without it");
        }
    }

    public Task StopAsync(CancellationToken ct)
    {
        _sub.StopWaitingForKeys();
        return _sub.DisposeAsync().AsTask();
    }
}
