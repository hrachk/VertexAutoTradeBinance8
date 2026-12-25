# Liquidity breakout (`/liquidity`, Demo only)

Stops of the crowd rest just beyond obvious highs and lows. The question was whether to fade the run on those
stops or to follow it. Data: Binance spot candles, ten coins, 2018 to 25 December 2026 (github.com/finom/static-klines).

## What the data said

| Idea | Result |
|---|---|
| Fade the run (sell above the 7-day high, buy below the low), hold 0.5 to 3 days | Loses in all four periods, −23 to −47 bps per trade after costs |
| Buy a wick below a 3-day low inside an uptrend | Makes the system worse in three of four periods |
| Follow a 4-hour or 1-hour **close** above the 7/20-day high | Rises on average over the next 1 to 14 days in all four periods |
| Follow a close below the low | Unreliable, so shorts risk half and need a weak BTC |

A first event study seemed to show that fading works. It averaged by calendar day, which needs to know in advance
how many signals the day will bring. As a tradable portfolio the same idea lost money, so it was dropped.

## Rules (`src/VertexAutoTrade.Core/Liquidity`)

1. Level: highest high and lowest low of the previous 20 days.
2. A wick through the level that closes back is a stop hunt: no entry.
3. A 4-hour close beyond it opens a trade: longs only with BTC above its 100-day mean, shorts only below.
4. First stop 2 daily ATR from the entry. Size = risk / distance, 1% of the balance for a long, 0.5% for a short.
5. The stop trails 3 daily ATR behind the best close. There is no take-profit.
6. At most 4 full risks open at once, 3x equity in total, 1.5x per coin. At 45% drawdown everything closes.
7. Costs: 0.05% fee and 0.05% slippage per side, 0.03% per day funding on longs, nothing credited to shorts.

## Results of the C# code at 1% risk

| Start | Capital | End | Per year | Max drawdown |
|---|---|---|---|---|
| Jan 2022 | 1000 | 3866 | 31% | 32% |
| Jan 2022 | 500 | 1927 | 31% | 32% |
| Jan 2025 | 1000 | 1418 | 19% | 23% |
| 30 Nov 2026 | 1000 | 994 | | 5% |

By year: 2022 +6.9%, 2023 +70.8%, 2024 +50.4%, 2025 +1.6%, 2026 +38.7%. At 0.5% risk: 16% per year, drawdown 18%.

12 months from 1000 USDT, resampled from 2022 to 2026 in 20-day blocks:

| Risk | Bad (5%) | Weak (25%) | Middle | Good (75%) | Very good (95%) | Losing year | Doubles |
|---|---|---|---|---|---|---|---|
| 1% | 778 | 1022 | 1272 | 1658 | 2552 | 23% | 13% |
| 0.5% | 892 | 1025 | 1152 | 1319 | 1653 | 20% | 1% |

## Read this before trusting it

* About 20 rule variants and 20 stress tests were run. All stayed positive in every period, including triple costs,
  each half of the coins, and levels of 7 to 40 days. The chosen version was picked with the results in view, so
  expect less than the table.
* The limit of 4 open risks instead of 6 was chosen after seeing the drawdown (32% against 38%).
* The best ten trades of 2022 to 2026 made 71% of the profit. Closing winners by hand destroys the system.
* 61% of trades lose, and up to 27 losers came in a row. Six months in ten lose. The worst month was −14%.
* The longest wait for a new high since 2018 was about 620 days.
* 1.5% risk had a 50% drawdown, so the page offers 0.5% and 1% only.
* The ten coins are today's survivors, spot candles stand in for futures, and funding is an estimate.

```
git clone --depth 1 https://github.com/finom/static-klines C:\data\static-klines
dotnet run -c Release --project tools/VertexAutoTrade.Backtest -- --liquidity --archive C:\data\static-klines --from 2022-01-01
```
