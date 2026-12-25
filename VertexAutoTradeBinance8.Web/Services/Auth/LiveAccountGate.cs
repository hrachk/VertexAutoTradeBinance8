using Binance.Net.Clients;
using VertexAutoTradeBinance8.Services;

namespace VertexAutoTradeBinance8.Web.Services.Auth;

/// <summary>
/// The only door from a page to the real Binance account. BinanceClientFactory falls back to the
/// keys in appsettings.runtime.json, so in Demo it still returned a working private client and some
/// "(DEMO)" buttons sent real orders. Every private call on a page must take its client from here:
/// it is null unless the signed-in user switched to LIVE and the page itself shows LIVE.
/// </summary>
public sealed class LiveAccountGate(AuthSessionService auth, BinanceClientFactory factory)
{
    public bool IsLive => auth.IsAuthenticated && !auth.IsDemo;

    public BinanceRestClient? Client(bool pageShowsDemo)
        => !pageShowsDemo && IsLive ? factory.TryCreateRestClient() : null;
}
