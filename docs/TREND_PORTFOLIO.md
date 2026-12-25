# Trend portfolio and the December 2026 review

## What the review found

Replays use the project's own classes on Binance spot candles (github.com/finom/static-klines, 15m execution
bars), because the Engine's cache was not reachable. Results on futures prices can differ a little.

| What | Period | Result |
|---|---|---|
| Grid Lab, 6 coins | 30 Nov to 25 Dec 2026 | −1.5% average, while the coins fell 3% to 15% |
| Grid Lab, 6 coins | Jan 2025 to Dec 2026 | +5.8% average, BTC −31% |
| CORE, current exits, 8 coins | 30 Nov to 25 Dec 2026 | 26 trades, −9.6R |
| CORE, current exits, 8 coins | last 360 days | 303 trades, +0.16R each, PF 1.23, drawdown 49R |
| CORE, current exits, 8 coins | Jan 2025 to Dec 2026 | 623 trades, +0.15R each, PF 1.22, drawdown 58R |

* CORE has a small edge on paper, but a 58R drawdown is about a third of the account at 0.65% risk per trade.
  A block bootstrap of the last 360 days puts the 90% range of the total at −40R to +157R: zero is inside it.
* The CORE filters were chosen on data up to November 2026. December is the only month they had never seen, and it lost.
* The old quick exit (1.15R) beat the 2/3/5/7R ladder over the last 360 days (+137R against +48R). Over two years
  it made less per trade (0.07R against 0.15R). That is not enough evidence to switch, so the exits stay as they are.
* The replay project did not build: its csproj had a double hyphen inside an XML comment. Fixed.
* The macro calendar ended on 13 January 2027 and two built-in FOMC dates were wrong. `MacroSchedule` now
  holds every 2027 FOMC, CPI and jobs-report date, and the Engine warns 30 days before the list ends.

## The trend portfolio (`/trend`, Demo only)

One decision per day on ten coins (`src/VertexAutoTrade.Core/Trend`):

1. **Direction.** Three breakout windows (20, 40, 80 days) each vote up after a new high and down after a new low.
2. **Size.** Every coin gets equal risk by its recent volatility. The book is then scaled to 10% yearly volatility
   using the coins' real correlation. Shorts get half size.
3. **Limits.** At most 50% of equity per coin and 200% in total. At 25% drawdown everything closes and waits for a person.
4. **Costs.** 0.10% per trade (fee and slippage), and 0.03% per day funding on longs. Shorts are credited nothing.

| Period | Per year | Sharpe | Max drawdown |
|---|---|---|---|
| 2019 to 2022 | 15.3% | 1.40 | 14.6% |
| 2023 to 24 Dec 2026 | 5.6% | 0.57 | 13.2% |
| 30 Nov to 24 Dec 2026 | +2.8% in total | | 1.6% |

By year, one continuous run: 2019 +8.7%, 2020 +21.9%, 2021 +32.8%, 2022 +0.6%, 2023 +6.3%, 2024 +5.5%,
2025 +2.2%, 2026 +8.5%. Its deepest drawdown was 16.7%.

### Read this before trusting it

* The three windows and the sizing were fixed before the first test. Three versions of the short side were then
  compared (full, half, none); half was kept as the middle one, not the best one.
* Other settings also stayed positive after 2023 (Sharpe 0.12 to 0.65 across 12 variants). Doubling the costs gave 0.43.
* The 90% range of the 2023+ Sharpe is −0.29 to 1.46, and about one simulated year in three loses money.
* The ten coins are today's survivors, which flatters the early years.
* 15% target volatility reached the 25% drawdown limit in 2023, so the page offers 5% and 10% only.
* Halving risk after a 10% drawdown made results worse, so it is not included.

Run it again:

```
git clone --depth 1 https://github.com/finom/static-klines C:\data\static-klines
dotnet run -c Release --project tools/VertexAutoTrade.Backtest -- --trend --archive C:\data\static-klines --from 2023-01-01
```

## Before any real money

At least 60 days on Demo, daily results close to the replay for the same days, and a drawdown under 10%.
