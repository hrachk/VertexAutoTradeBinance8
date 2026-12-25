// Live order book and trade tape for the /market terminal.
// The browser reads Binance's public streams directly: no keys, nothing sent, no load on the server.
// Futures streams are split by kind since April 2026: depth lives under /public, trades under /market.
'use strict';
(function () {
    const BASE = 'wss://fstream.binance.com', ROWS = 12;
    const boards = new Map();
    const num = (v, d) => v.toLocaleString('en-US', { minimumFractionDigits: d, maximumFractionDigits: d });
    const short = v => v >= 1e9 ? (v / 1e9).toFixed(2) + 'B' : v >= 1e6 ? (v / 1e6).toFixed(2) + 'M' : v >= 1e3 ? (v / 1e3).toFixed(1) + 'K' : v.toFixed(0);
    const places = p => p >= 1000 ? 1 : p >= 100 ? 2 : p >= 1 ? 4 : p >= .01 ? 5 : 7;

    class Board {
        constructor(root, cb) {
            this.root = root; this.cb = cb; this.q = s => root.querySelector('[data-ob="' + s + '"]');
            this.asks = this.rows(this.q('asks')); this.bids = this.rows(this.q('bids')); this.tape = [];
            this.timer = setInterval(() => this.watch(), 1000);
        }
        rows(host) {
            host.textContent = ''; const list = [];
            for (let i = 0; i < ROWS; i++) {
                const b = document.createElement('button'); b.type = 'button'; b.className = 'ob-r'; b.tabIndex = -1;
                b.innerHTML = '<i></i><span class="p"></span><span></span><span></span>';
                b.onclick = () => { if (b.dataset.p && this.cb) this.cb.invokeMethodAsync('OnPricePicked', +b.dataset.p).catch(() => { }); };
                host.append(b); list.push(b);
            }
            return list;
        }
        visible() { return !document.hidden && getComputedStyle(this.root).visibility !== 'hidden' && this.root.offsetWidth > 0; }
        watch() {
            const want = this.visible() ? this.symbol : '';
            if (want !== this.live) want ? this.open(want) : this.close();
            if (this.live && this.last && Date.now() - this.last > 15000) { this.state('No data for 15 seconds. Reconnecting.'); this.open(this.live); }
        }
        set(symbol) { if (symbol === this.symbol) return; this.symbol = symbol; this.tape = []; this.clear(); this.watch(); }
        clear() { [...this.asks, ...this.bids].forEach(r => { r.dataset.p = ''; r.querySelectorAll('span').forEach(s => s.textContent = ''); r.firstChild.style.transform = 'scaleX(0)'; }); this.q('tape').textContent = ''; this.q('mid').textContent = ''; this.q('spread').textContent = ''; this.balance(null); }
        close() { this.live = ''; (this.ws || []).forEach(w => { w.onclose = w.onmessage = w.onerror = null; try { w.close(); } catch (e) { } }); this.ws = []; }
        open(symbol) {
            this.close(); this.live = symbol; this.last = Date.now(); this.state('Connecting to Binance…');
            const s = symbol.toLowerCase();
            const go = (url, fn) => {
                let w; try { w = new WebSocket(url); } catch (e) { return this.state('This browser blocked the connection to Binance.'); }
                w.onmessage = m => { this.last = Date.now(); try { fn(JSON.parse(m.data)); } catch (e) { } };
                w.onclose = () => { if (this.live === symbol) { this.state('Connection lost. Trying again.'); this.last = Date.now() - 11000; } };
                this.ws.push(w);
            };
            go(BASE + '/public/ws/' + s + '@depth20@500ms', d => this.depth(d));
            go(BASE + '/market/ws/' + s + '@aggTrade', t => this.trade(t));
        }
        state(t) { const e = this.q('state'); e.textContent = t || ''; e.hidden = !t; }
        depth(d) {
            const a = (d.a || d.asks || []).slice(0, ROWS).map(x => [+x[0], +x[1]]), b = (d.b || d.bids || []).slice(0, ROWS).map(x => [+x[0], +x[1]]);
            if (!a.length || !b.length) return; this.state('');
            const dp = places(a[0][0]), sum = l => { let t = 0; return l.map(([p, q]) => [p, p * q, t += p * q]); };
            const A = sum(a), B = sum(b), max = Math.max(A[A.length - 1][2], B[B.length - 1][2]);
            const paint = (rows, l) => rows.forEach((r, i) => {
                const x = l[i]; if (!x) return; const s = r.children;
                r.dataset.p = x[0]; s[0].style.transform = 'scaleX(' + (x[2] / max).toFixed(3) + ')';
                s[1].textContent = num(x[0], dp); s[2].textContent = short(x[1]); s[3].textContent = short(x[2]);
            });
            paint(this.asks, A); paint(this.bids, B);
            const mid = (a[0][0] + b[0][0]) / 2; this.q('mid').textContent = num(mid, dp);
            this.q('spread').textContent = 'spread ' + ((a[0][0] - b[0][0]) / mid * 100).toFixed(3) + '%';
            this.balance(B[B.length - 1][2] / (A[A.length - 1][2] + B[B.length - 1][2]));
        }
        balance(v) {
            const bar = this.q('bal'), t = this.q('balt'); if (v == null) { bar.style.width = '50%'; t.textContent = ''; return; }
            bar.style.width = (v * 100).toFixed(1) + '%';
            t.textContent = (v * 100).toFixed(0) + '% bids, ' + (100 - v * 100).toFixed(0) + '% asks near the price';
        }
        trade(t) {
            const usd = t.p * t.q; this.tape.unshift({ p: +t.p, usd, sell: t.m, at: t.T }); if (this.tape.length > 40) this.tape.length = 40;
            if (this.raf) return; this.raf = requestAnimationFrame(() => {
                this.raf = 0; const host = this.q('tape'), f = document.createDocumentFragment();
                const big = this.tape.map(x => x.usd).sort((a, b) => b - a)[3] || Infinity;
                this.tape.slice(0, 24).forEach(x => {
                    const r = document.createElement('div'); r.className = 'ob-t ' + (x.sell ? 'dn' : 'up') + (x.usd >= big && x.usd > 5000 ? ' big' : '');
                    [num(x.p, places(x.p)), short(x.usd), new Date(x.at).toLocaleTimeString('en-GB')].forEach(v => { const s = document.createElement('span'); s.textContent = v; r.append(s); });
                    f.append(r);
                });
                host.replaceChildren(f);
            });
        }
        destroy() { clearInterval(this.timer); if (this.raf) cancelAnimationFrame(this.raf); this.close(); }
    }
    window.vxBook = {
        init(id, cb) { this.dispose(id); const r = document.getElementById(id); if (r) boards.set(id, new Board(r, cb)); },
        symbol(id, s) { const b = boards.get(id); if (b) b.set(s || ''); },
        dispose(id) { const b = boards.get(id); if (b) { b.destroy(); boards.delete(id); } }
    };
})();
