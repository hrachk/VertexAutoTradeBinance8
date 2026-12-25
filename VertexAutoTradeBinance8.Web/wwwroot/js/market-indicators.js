// Optional studies for the /market chart, on top of market-chart.js. Everything is computed in the
// browser from the candles already on the chart. The choice is remembered per browser.
'use strict';
(function () {
    const KEY = 'vx.market.studies';
    const LIST = [
        { id: 'ema21', name: 'EMA 21', on: true, group: 'Trend', tip: 'Average price of the last 21 candles. Price above it: buyers lead the short term.' },
        { id: 'ema55', name: 'EMA 55', on: true, group: 'Trend', tip: 'Slower average. EMA 21 above EMA 55 means an uptrend.' },
        { id: 'ema200', name: 'EMA 200', on: false, group: 'Trend', tip: 'The long trend line most traders watch.' },
        { id: 'super', name: 'Supertrend', on: false, group: 'Trend', tip: 'A trailing line: green under the price in an uptrend, red above it in a downtrend.' },
        { id: 'vwap', name: 'Daily VWAP', on: false, group: 'Trend', tip: 'Average price paid today, weighted by volume. Restarts at 00:00 UTC.' },
        { id: 'boll', name: 'Bollinger bands', on: false, group: 'Volatility', tip: 'Two deviations around the 20-candle average. Narrow bands often come before a big move.' },
        { id: 'pools', name: 'Liquidity levels', on: true, group: 'Levels', tip: 'The 20-day high and low, where stop orders gather. The Liquidity strategy trades a 4-hour close beyond them.' },
        { id: 'day', name: 'Yesterday high and low', on: false, group: 'Levels', tip: 'The range of the previous UTC day.' },
        { id: 'volume', name: 'Volume', on: true, group: 'Below the chart', tip: 'How much was traded in each candle.' },
        { id: 'rsi', name: 'RSI 14', on: true, group: 'Below the chart', tip: 'Speed of the move, 0 to 100. Above 70 is overheated, below 30 is oversold.' },
        { id: 'macd', name: 'MACD', on: false, group: 'Below the chart', tip: 'Difference of two averages. Growing bars mean the move is speeding up.' }
    ];
    const C = { ema200: '#e5a93a', vwap: '#b58cff', boll: 'rgba(140,150,164,.65)', up: '#1fc47f', dn: '#f0465a', macd: '#4ea3ff', sig: '#e5a93a', day: '#8c96a4', pool: '#e5a93a' };
    let state = null;
    function load() {
        if (state) return state; let s = {}; try { s = JSON.parse(localStorage.getItem(KEY)) || {}; } catch (e) { }
        state = {}; LIST.forEach(x => state[x.id] = typeof s[x.id] === 'boolean' ? s[x.id] : x.on); return state;
    }
    const L = () => window.LightweightCharts;
    const ses = id => window._vertexChartSessions && window._vertexChartSessions.get(id);
    const ema = (v, n) => { const k = 2 / (n + 1); let p = v[0]; return v.map((x, i) => p = i ? x * k + p * (1 - k) : x); };
    const t = k => Math.floor(k.openTime / 1000);
    const line = (s, o, pane) => s.chart.addSeries(L().LineSeries, Object.assign({ lineWidth: 1, priceLineVisible: false, lastValueVisible: false, crosshairMarkerVisible: false }, o), pane || 0);
    const drop = (s, k) => { const a = s.st[k]; if (!a) return; a.forEach(x => { try { s.chart.removeSeries(x); } catch (e) { } }); delete s.st[k]; };

    function superTrend(k, n, m) {
        const out = []; let atr = 0, up = 0, dn = 0, dir = 1;
        for (let i = 0; i < k.length; i++) {
            const c = k[i], p = k[i - 1], tr = p ? Math.max(c.high - c.low, Math.abs(c.high - p.close), Math.abs(c.low - p.close)) : c.high - c.low;
            atr = i < n ? (atr * i + tr) / (i + 1) : (atr * (n - 1) + tr) / n;
            const mid = (c.high + c.low) / 2; let u = mid + m * atr, d = mid - m * atr;
            if (p) { if (!(u < up || p.close > up)) u = up; if (!(d > dn || p.close < dn)) d = dn; if (dir < 0 && c.close > up) dir = 1; else if (dir > 0 && c.close < dn) dir = -1; }
            up = u; dn = d; out.push({ v: dir > 0 ? dn : up, dir });
        }
        return out;
    }

    function draw(s) {
        const k = s.lastKlinesRaw; if (!k || !k.length) return; const on = load(); s.st = s.st || {}; const closes = k.map(x => x.close);
        const vis = (x, v) => { if (x && x.options().visible !== v) x.applyOptions({ visible: v }); };
        vis(s.ema21Series, on.ema21); vis(s.ema55Series, on.ema55);
        if (on.ema200) { const e = ema(closes, 200); s.st.ema200 = s.st.ema200 || [line(s, { color: C.ema200, lineWidth: 1.5 })]; s.st.ema200[0].setData(k.length < 60 ? [] : k.map((x, i) => ({ time: t(x), value: e[i] })).slice(Math.min(60, k.length - 1))); } else drop(s, 'ema200');
        if (on.vwap) {
            let day = -1, pv = 0, vv = 0; const d = []; k.forEach(x => { const D = Math.floor(x.openTime / 864e5); if (D !== day) { day = D; pv = vv = 0; } pv += (x.high + x.low + x.close) / 3 * x.volume; vv += x.volume; d.push({ time: t(x), value: vv ? pv / vv : x.close }); });
            const step = k.length > 1 ? k[1].openTime - k[0].openTime : 0; s.st.vwap = s.st.vwap || [line(s, { color: C.vwap, lineWidth: 1.5 })]; s.st.vwap[0].setData(step >= 864e5 ? [] : d);
        } else drop(s, 'vwap');
        if (on.boll) {
            const A = [], B = [], M = []; let sum = 0, sq = 0;
            closes.forEach((c, i) => { sum += c; sq += c * c; if (i >= 20) { sum -= closes[i - 20]; sq -= closes[i - 20] ** 2; } if (i < 19) return; const m = sum / 20, sd = Math.sqrt(Math.max(0, sq / 20 - m * m)), time = t(k[i]); A.push({ time, value: m + 2 * sd }); B.push({ time, value: m - 2 * sd }); M.push({ time, value: m }); });
            s.st.boll = s.st.boll || [line(s, { color: C.boll }), line(s, { color: C.boll }), line(s, { color: C.boll, lineStyle: 2 })]; [A, B, M].forEach((d, i) => s.st.boll[i].setData(d));
        } else drop(s, 'boll');
        if (on.super) { const r = superTrend(k, 10, 3); s.st.super = s.st.super || [line(s, { lineWidth: 2 })]; s.st.super[0].setData(k.map((x, i) => ({ time: t(x), value: r[i].v, color: r[i].dir > 0 ? C.up : C.dn })).slice(Math.min(10, k.length - 1))); } else drop(s, 'super');
        panes(s, on, k, closes); levels(s, on, k);
    }
    // Volume, RSI and MACD each own a pane; an unused one is folded away completely.
    function panes(s, on, k, closes) {
        const want = [on.volume, on.rsi, on.macd].join(); 
        if (s.stPanes !== want) {
            const fold = (list, show) => list.forEach(x => { x.applyOptions({ visible: show, priceScaleId: show ? 'right' : 'folded' }); });
            const vol = [s.volumeSeries], rsi = [s.rsiSeries, s.rsiObLine, s.rsiOsLine];
            [...vol, ...rsi].forEach(x => { if (x.getPane().paneIndex() !== 0) x.moveToPane(0); }); fold(vol, false); fold(rsi, false); drop(s, 'macd');
            let p = 1; if (on.volume) { vol.forEach(x => x.moveToPane(p)); fold(vol, true); p++; } if (on.rsi) { rsi.forEach(x => x.moveToPane(p)); fold(rsi, true); p++; }
            if (on.macd) s.st.macd = [s.chart.addSeries(L().HistogramSeries, { priceLineVisible: false, lastValueVisible: false }, p), line(s, { color: C.macd }, p), line(s, { color: C.sig }, p)];
            s.stPanes = want; const all = s.chart.panes(), h = s.chart.chartElement().clientHeight || 480, each = Math.max(56, Math.round(h * .15)); all[0].setHeight(h - 28 - each * (all.length - 1)); for (let r = 0; r < 2; r++) for (let i = 1; i < all.length; i++) all[i].setHeight(each);
        }
        if (on.macd && s.st.macd) {
            const a = ema(closes, 12), b = ema(closes, 26), m = a.map((x, i) => x - b[i]), g = ema(m, 9), from = Math.min(26, k.length - 1), pr = s.candleSeries.options().priceFormat;
            s.st.macd.forEach(x => x.applyOptions({ priceFormat: pr }));
            s.st.macd[0].setData(k.map((x, i) => ({ time: t(x), value: m[i] - g[i], color: m[i] >= g[i] ? 'rgba(31,196,127,.5)' : 'rgba(240,70,90,.5)' })).slice(from));
            s.st.macd[1].setData(k.map((x, i) => ({ time: t(x), value: m[i] })).slice(from)); s.st.macd[2].setData(k.map((x, i) => ({ time: t(x), value: g[i] })).slice(from));
        }
    }
    function levels(s, on, k) {
        const want = [];
        if (on.pools && s.pools) { if (s.pools.high > 0) want.push([s.pools.high, C.pool, '20d high']); if (s.pools.low > 0) want.push([s.pools.low, C.pool, '20d low']); }
        if (on.day) { const d = Math.floor(k[k.length - 1].openTime / 864e5) - 1, y = k.filter(x => Math.floor(x.openTime / 864e5) === d); if (y.length) want.push([Math.max(...y.map(x => x.high)), C.day, 'Yesterday high'], [Math.min(...y.map(x => x.low)), C.day, 'Yesterday low']); }
        const key = JSON.stringify(want); if (s.stLevels === key) return; s.stLevels = key;
        (s.stLines || []).forEach(x => { try { s.candleSeries.removePriceLine(x); } catch (e) { } });
        s.stLines = want.map(([price, color, title]) => s.candleSeries.createPriceLine({ price, color, title, lineWidth: 1, lineStyle: 3, axisLabelVisible: true }));
    }

    const mc = window.marketChart, set0 = mc.setData, upd0 = mc.updateLastBar;
    mc.setData = function (id, k) { set0.call(mc, id, k); const s = ses(id); if (s) { s.shown = null; try { draw(s); paintLast(s); } catch (e) { console.warn('[studies]', e); } } };
    mc.updateLastBar = function (id, k) { upd0.call(mc, id, k); const s = ses(id); if (!s) return; paintLast(s); const now = Date.now(); if (now - (s.stAt || 0) < 1000) return; s.stAt = now; try { draw(s); } catch (e) { console.warn('[studies]', e); } };

    // Entry, stop and targets of the order being prepared, so the idea is visible before it is sent.
    function ticket(s) {
        (s.tkLines || []).forEach(x => { try { s.candleSeries.removePriceLine(x); } catch (e) { } }); s.tkLines = [];
        const t = s.ticket; if (!t) { s.candleSeries.applyOptions({}); return; } const add = (price, color, title) => { if (price > 0) s.tkLines.push(s.candleSeries.createPriceLine({ price, color, title, lineWidth: 1, lineStyle: 2, axisLabelVisible: true })); };
        add(t.entry, '#4ea3ff', 'Entry'); add(t.stop, C.dn, 'Stop'); (t.targets || []).forEach((p, i) => add(p, C.up, 'Target ' + (i + 1)));
        // Keep the stop and the first target on screen when they are near enough to read.
        if (!s.tkScale) { s.tkScale = true; s.candleSeries.applyOptions({ autoscaleInfoProvider: orig => { const r = orig(); if (!r || !r.priceRange || !s.ticket) return r; const p = r.priceRange, span = p.maxValue - p.minValue; [s.ticket.entry, s.ticket.stop, (s.ticket.targets || [])[0]].forEach(v => { if (v > 0 && v > p.minValue - span * .6 && v < p.maxValue + span * .6) { p.minValue = Math.min(p.minValue, v); p.maxValue = Math.max(p.maxValue, v); } }); return r; } }); }
    }
    const paintLast = s => { const k = s.lastKlinesRaw; if (!k || !k.length || !s.symbol) return; const e = document.querySelector('[data-mx-last="' + s.symbol + '"]'); if (!e) return; const v = k[k.length - 1].close; if (s.shown === v) return; if (s.shown != null) { e.classList.toggle('up', v > s.shown); e.classList.toggle('dn', v < s.shown); } s.shown = v; e.textContent = window.formatPrice ? formatPrice(v) : v; };
    // "/" or a click on the coin name jumps to the coin search.
    const search = () => { if (!document.getElementById('mxWork')) return false; window.vxDock.open('mxWork', 'watch'); setTimeout(() => { const i = document.getElementById('mxSearch'); if (i) { i.focus(); i.select(); } }, 30); return true; };
    document.addEventListener('keydown', e => { if (e.key === '/' && !e.ctrlKey && !e.metaKey && !/^(INPUT|TEXTAREA|SELECT)$/.test(document.activeElement.tagName) && search()) e.preventDefault(); });
    document.addEventListener('click', e => { if (e.target.closest && e.target.closest('[data-mx-search]')) search(); });

    window.marketStudies = {
        ticket(id, t) { const s = ses(id); if (s) { s.ticket = t; ticket(s); } },
        list() { const s = load(); return LIST.map(x => ({ id: x.id, name: x.name, tip: x.tip, group: x.group, on: s[x.id] })); },
        set(id, study, on) { load()[study] = on; try { localStorage.setItem(KEY, JSON.stringify(state)); } catch (e) { } const s = ses(id); if (s) draw(s); },
        pools(id, high, low) { const s = ses(id); if (!s) return; s.pools = { high, low }; if (s.lastKlinesRaw) levels(s, load(), s.lastKlinesRaw); }
    };
})();
