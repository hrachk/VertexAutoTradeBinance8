# Grid Lab and the CORE trend filters

Both changes were measured on the Engine's own kline cache (`datadb`), 6 majors
(BTC, ETH, SOL, BNB, XRP, DOGE), Dec 2024 – Nov 2026, 5m execution bars,
maker 0.02%, taker 0.05%, 2 bps slippage on market fills. Re-run them yourself:

```
dotnet run -c Release --project tools/VertexAutoTrade.Backtest -- --datadb C:\Vertex\Engines\client_001\datadb --days 365 --symbols BTCUSDT,ETHUSDT,SOLUSDT,BNBUSDT,XRPUSDT,DOGEUSDT
dotnet run -c Release --project tools/VertexAutoTrade.Backtest -- --grid --datadb C:\Vertex\Engines\client_001\datadb --days 365 --symbols BTCUSDT,ETHUSDT,SOLUSDT,BNBUSDT,XRPUSDT,DOGEUSDT
```

## 1. CORE: four hard filters

Replaying the unchanged CORE setup gave 699 trades in 2 years: 32.9% winners,
expectancy −0.02R, profit factor 0.97, max drawdown 93R. Grouping those trades by
context showed where the losses came from:

| Context at entry | Trades | Expectancy |
|---|---|---|
| Daily stack against the trade (close < EMA20 < EMA50 for a long) | 133 | −0.39R |
| 4H trend not aligned (close/EMA20/EMA50) | 146 | −0.37R |
| Price lower than 7 days ago for a long (higher for a short) | 154 | −0.34R … −0.77R |
| Stop closer than 0.8% | 106 | −0.44R |

The four became hard rejects in `InstitutionalTrendSetup` (`daily_downtrend`,
`daily_uptrend`, `h4_not_aligned_*`, `mom7_against_*`, `stop_too_tight`). They were
chosen on the first year and checked on the second, which played no part in the choice:

| Period | Trades | Win % | Expectancy | PF | Max DD |
|---|---|---|---|---|---|
| Before, 2 years | 699 | 32.9% | −0.02R | 0.97 | 93R |
| After, year 1 (Dec 24 – Dec 25) | 237 | 35.0% | +0.10R | 1.14 | 23R |
| After, year 2 (Dec 25 – Nov 26) | 204 | 38.7% | +0.26R | 1.38 | 34R |

Hour-of-day and weekday also separated winners from losers in this sample, but they
have no economic reason behind them and were left out on purpose (curve-fitting).
A 34R drawdown is still deep: at 0.65% risk per trade it is roughly −20% of equity.

## 2. Grid Lab

Research: a plain grid has an expected value of about zero before fees and negative
after them (Chen, Chen & Jang 2025, arXiv:2506.11921); its main risk is a breakout
that leaves it holding inventory against the trend. Binance's futures grid offers
Neutral / Long / Short modes over a fixed range.

What the replay showed (6 symbols, 2 years, no kill-switch, 1000 USDT each):

| Variant | Average | Notes |
|---|---|---|
| Neutral, step 0.75×ATR, 8 levels | about −70% | small cycle profits, frequent full-size stops |
| Neutral, step 2×ATR, 6 levels | −25% | "sell every rise, buy every dip" loses in trends |
| **Trend-aligned, step 2×ATR, 6 levels, stop 2 steps out** | **+17%** | max DD 11–32% per symbol |

Started on 9 different dates (300–660 days back) the trend-aligned grid averaged
+10% … +31%; BNB was usually negative and BTC ranged −30% … +22% by start date.

How it trades (`src/VertexAutoTrade.Core/Grid`):

- **Side from the trend** (1h EMA50 vs EMA200): uptrend → only buys dips and sells one
  step higher; downtrend → only sells rallies and covers one step lower; no trend → neutral.
  If the trend flips while running, new entries stop and open lots work off.
- **Geometric step** = 2 × ATR(1h)%, floor 0.30%, ceiling 2.5%.
- **Size from the stop**: every order has the same USDT size, chosen so that filling
  every level on one side and then hitting the stop loses 10% of the grid's capital.
  The order size is also capped so the full position fits in capital × leverage × 80%,
  and the plan reports the liquidation price; it warns if liquidation is not beyond the stop.
- **Regime**: arms when the 1h efficiency ratio ≤ 0.30 and ATR is 0.15–2.5%; pauses new
  entries at ER ≥ 0.45; with no open lots it re-centres after a 2-step drift.
- **After a stop**: 6 h cooldown. Kill-switch: realised loss ≥ 3 × the risk budget
  (−30% of the grid's capital) stops the grid until it is restarted by hand.

The Web runs it on a separate Demo book (`/grid`, state in `grid-lab.json`) from Binance
last price every 2 s and closed 1h klines; no real orders are sent.
