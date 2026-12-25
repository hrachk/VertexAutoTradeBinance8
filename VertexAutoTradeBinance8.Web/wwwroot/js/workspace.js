// Vertex workspace: dockable panels for the trading terminal.
//
// Blazor renders every panel once, as a flat sibling. This script only positions those elements with
// CSS and never moves them in the DOM, so the chart, its drawings and half-typed orders survive any
// change of layout. Tabs, splitters and drop zones live in one overlay element that Blazor leaves empty.
//
// Layout tree:  {t:'row'|'col', k:[node…], s:[weight…]}  or  {t:'g', p:[panelId…], a:activeId}
'use strict';
(function () {
    const HEAD = 34, GAP = 6, MIN_W = 220, MIN_H = 120, MOBILE = 900;
    const spaces = new Map();

    const row = (s, ...k) => ({ t: 'row', k, s });
    const col = (s, ...k) => ({ t: 'col', k, s });
    const g = (...p) => ({ t: 'g', p, a: p[0] });
    const clone = o => JSON.parse(JSON.stringify(o));
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };

    function groups(n, out) { out = out || []; if (!n) return out; if (n.t === 'g') out.push(n); else n.k.forEach(c => groups(c, out)); return out; }
    function parentOf(root, node) {
        if (!root || root.t === 'g') return null;
        for (const c of root.k) { if (c === node) return root; const p = parentOf(c, node); if (p) return p; }
        return null;
    }
    function prune(n) {
        if (!n) return null;
        if (n.t === 'g') { if (!n.p.length) return null; if (!n.p.includes(n.a)) n.a = n.p[0]; return n; }
        const k = [], s = [];
        n.k.forEach((c, i) => {
            const x = prune(c); if (!x) return;
            const w = n.s[i] > 0 ? n.s[i] : 1;
            if (x.t === n.t) { const sum = x.s.reduce((a, b) => a + b, 0) || 1; x.k.forEach((y, j) => { k.push(y); s.push(w * x.s[j] / sum); }); }
            else { k.push(x); s.push(w); }
        });
        if (!k.length) return null;
        if (k.length === 1) return k[0];
        n.k = k; n.s = s; return n;
    }
    function valid(n, ids, seen) {
        if (!n || typeof n !== 'object') return false;
        if (n.t === 'g') return Array.isArray(n.p) && n.p.length > 0 && n.p.every(p => ids.has(p) && !seen.has(p) && seen.add(p));
        return (n.t === 'row' || n.t === 'col') && Array.isArray(n.k) && Array.isArray(n.s) && n.k.length === n.s.length
            && n.k.length > 1 && n.s.every(x => typeof x === 'number' && x > 0) && n.k.every(c => valid(c, ids, seen));
    }

    class Space {
        constructor(root, opt) {
            this.root = root; this.opt = opt; this.ui = root.querySelector('[data-wk-ui]');
            this.badges = {}; this.max = null; this.locked = false;
            this.ac = new AbortController();
            this.collect();
            this.load();
            const on = (t, e, f, o) => t.addEventListener(e, f, Object.assign({ signal: this.ac.signal }, o || {}));
            on(window, 'resize', () => this.fit());
            on(document, 'keydown', e => { if (e.key === 'Escape') { if (this.menu) this.closeMenu(true); else if (this.drag) this.endDrag(); else if (this.max) { this.max = null; this.render(); } } });
            on(document, 'pointerdown', e => { if (this.menu && !this.menu.contains(e.target) && !(this.menuBtn && this.menuBtn.contains(e.target))) this.closeMenu(); });
            on(document, 'click', e => {
                const b = e.target.closest && e.target.closest('[data-wk-open="' + this.opt.key + '"]');
                if (b) this.menu && this.menuBtn === b ? this.closeMenu() : this.layoutMenu(b);
            });
            this.ro = new ResizeObserver(() => this.fit()); this.ro.observe(root.parentElement);
            this.fit();
        }
        collect() {
            this.panels = {};
            this.root.querySelectorAll(':scope > [data-panel]').forEach(p => this.panels[p.dataset.panel] = p);
            this.ids = new Set(Object.keys(this.panels));
        }
        title(id) { return this.panels[id].dataset.title || id; }
        size() { const w = this.root.clientWidth; return w < 1360 ? 'narrow' : 'wide'; }
        preset(name) { const p = this.opt.presets[name]; return clone(p[this.size()] || p.wide); }
        load() {
            let s = null;
            try { s = JSON.parse(localStorage.getItem('vx.wk.' + this.opt.key)); } catch (e) { }
            if (s && valid(s.tree, this.ids, new Set())) { this.tree = s.tree; this.locked = !!s.locked; this.name = s.name || ''; this.mob = s.mob; }
            else { this.name = this.opt.start; this.tree = prune(this.preset(this.name)); }
            if (!this.ids.has(this.mob)) this.mob = this.opt.mobile[0];
        }
        save() { try { localStorage.setItem('vx.wk.' + this.opt.key, JSON.stringify({ tree: this.tree, locked: this.locked, name: this.name, mob: this.mob })); } catch (e) { } }

        fit() {
            const mobile = window.innerWidth < MOBILE;
            if (mobile !== this.isMobile) { this.isMobile = mobile; this.root.classList.toggle('wk-mobile', mobile); }
            const top = Math.max(0, this.root.getBoundingClientRect().top + window.scrollY);
            const h = Math.max(360, window.innerHeight - top);
            if (this.h !== h) { this.h = h; this.root.style.height = h + 'px'; }
            const w = this.root.clientWidth;
            if (!w) return;
            this.w = w; this.render();
        }

        // ── drawing ───────────────────────────────────────────────
        render() {
            if (this.isMobile) return this.renderMobile();
            const live = new Set(); this.rects = []; const ui = document.createDocumentFragment();
            const place = (n, x, y, w, h) => {
                if (n.t === 'g') return this.group(n, x, y, w, h, live, ui);
                const horizontal = n.t === 'row', total = (horizontal ? w : h) - GAP * (n.k.length - 1);
                const sum = n.s.reduce((a, b) => a + b, 0);
                let pos = horizontal ? x : y;
                n.k.forEach((c, i) => {
                    const last = i === n.k.length - 1, end = horizontal ? x + w : y + h;
                    const size = last ? end - pos : Math.round(total * n.s[i] / sum);
                    horizontal ? place(c, pos, y, size, h) : place(c, x, pos, w, size);
                    pos += size;
                    if (!last) { ui.appendChild(this.splitter(n, i, horizontal, horizontal ? pos : x, horizontal ? y : pos, horizontal ? GAP : w, horizontal ? h : GAP, total, sum)); pos += GAP; }
                });
            };
            if (this.max && !this.find(this.max)) this.max = null;
            if (this.max) this.group(this.find(this.max), 0, 0, this.w, this.h, live, ui);
            else if (this.tree) place(this.tree, 0, 0, this.w, this.h);
            else {
                const e = el('div', 'wk-empty'); e.append(el('p', '', 'Every panel is closed.'));
                const b = el('button', '', 'Restore the default layout'); b.type = 'button'; b.onclick = () => this.usePreset(this.opt.start); e.append(b); ui.appendChild(e);
            }
            for (const id in this.panels) if (!live.has(id)) this.hide(id);
            const f = document.activeElement, key = f && this.ui.contains(f) ? f.dataset.k : null;
            this.ui.replaceChildren(ui);
            if (key) { const t = this.ui.querySelector('[data-k="' + key + '"]'); if (t) t.focus({ preventScroll: true }); }
        }
        group(n, x, y, w, h, live, ui) {
            this.rects.push({ n, x, y, w, h });
            const head = el('div', 'wk-head'); this.box(head, x, y, w, HEAD);
            const tabs = el('div', 'wk-tabs'); tabs.setAttribute('role', 'tablist');
            n.p.forEach((id, i) => {
                const t = el('button', 'wk-tab' + (id === n.a ? ' on' : '')); t.type = 'button'; t.dataset.k = 'tab-' + id;
                t.setAttribute('role', 'tab'); t.setAttribute('aria-selected', id === n.a); t.tabIndex = id === n.a ? 0 : -1;
                t.append(el('span', '', this.title(id)));
                if (this.badges[id]) t.append(el('b', 'wk-badge', this.badges[id]));
                t.onclick = () => { if (this.justDragged) return; if (n.a !== id) { n.a = id; this.save(); this.render(); } };
                t.ondblclick = () => this.toggleMax(id);
                t.onpointerdown = e => this.startDrag(e, id);
                t.onkeydown = e => {
                    const d = e.key === 'ArrowRight' ? 1 : e.key === 'ArrowLeft' ? -1 : 0; if (!d) return;
                    e.preventDefault(); n.a = n.p[(i + d + n.p.length) % n.p.length]; this.save(); this.render();
                    const f = this.ui.querySelector('[data-k="tab-' + n.a + '"]'); if (f) f.focus();
                };
                tabs.append(t);
            });
            const act = el('div', 'wk-act');
            const mk = (k, label, path, fn) => {
                const b = el('button', 'wk-ico'); b.type = 'button'; b.title = label; b.setAttribute('aria-label', label); b.dataset.k = k + '-' + n.a;
                b.innerHTML = '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="' + path + '"/></svg>'; b.onclick = () => fn(b); return b;
            };
            const isMax = this.max && n.p.includes(this.max);
            act.append(mk('max', isMax ? 'Restore size (Esc)' : 'Fill the screen', isMax ? 'M6 2.5V6H2.5M10 13.5V10h3.5M13.500 6H10V2.500M2.500 10H6v3.500' : 'M2.500 6V2.500H6M10 2.500h3.5V6M13.500 10v3.500H10M6 13.500H2.500V10', () => this.toggleMax(n.a)));
            act.append(mk('menu', 'Move or close this panel', 'M3.500 8h.01M8 8h.01M12.500 8h.01', b => this.menu && this.menuBtn === b ? this.closeMenu() : this.panelMenu(n, b)));
            head.append(tabs, act); ui.appendChild(head);
            n.p.forEach(id => id === n.a ? (live.add(id), this.show(id, x, y + HEAD, w, h - HEAD)) : this.hide(id));
        }
        splitter(n, i, horizontal, x, y, w, h, total, sum) {
            const s = el('div', 'wk-split ' + (horizontal ? 'v' : 'h')); this.box(s, x, y, w, h);
            s.setAttribute('role', 'separator'); s.setAttribute('aria-orientation', horizontal ? 'vertical' : 'horizontal'); s.setAttribute('aria-label', 'Resize panels');
            s.dataset.k = 'split-' + x + '-' + y;
            if (this.locked) { s.classList.add('locked'); return s; }
            s.tabIndex = 0;
            const min = horizontal ? MIN_W : MIN_H, px = v => v / total * sum;
            const move = (a0, b0, d) => {
                const both = a0 + b0, lo = Math.min(px(min), both / 2);
                const a = Math.max(lo, Math.min(both - lo, a0 + px(d)));
                n.s[i] = a; n.s[i + 1] = both - a;
            };
            s.onpointerdown = e => {
                e.preventDefault();
                const start = horizontal ? e.clientX : e.clientY, a0 = n.s[i], b0 = n.s[i + 1]; let raf = 0, d = 0;
                document.body.classList.add('wk-resizing', horizontal ? 'wk-rv' : 'wk-rh');
                const mv = ev => { d = (horizontal ? ev.clientX : ev.clientY) - start; if (!raf) raf = requestAnimationFrame(() => { raf = 0; move(a0, b0, d); this.render(); }); };
                const up = () => { window.removeEventListener('pointermove', mv); window.removeEventListener('pointerup', up); window.removeEventListener('pointercancel', up); document.body.classList.remove('wk-resizing', 'wk-rv', 'wk-rh'); this.save(); };
                window.addEventListener('pointermove', mv); window.addEventListener('pointerup', up); window.addEventListener('pointercancel', up);
            };
            s.ondblclick = () => { const m = (n.s[i] + n.s[i + 1]) / 2; n.s[i] = n.s[i + 1] = m; this.save(); this.render(); };
            s.onkeydown = e => {
                const d = { ArrowLeft: horizontal ? -24 : 0, ArrowRight: horizontal ? 24 : 0, ArrowUp: horizontal ? 0 : -24, ArrowDown: horizontal ? 0 : 24 }[e.key];
                if (!d) return; e.preventDefault(); move(n.s[i], n.s[i + 1], d); this.save(); this.render();
                const list = [...this.ui.querySelectorAll('.wk-split')]; const near = list.sort((p, q) => Math.abs(p.offsetLeft - x) + Math.abs(p.offsetTop - y) - Math.abs(q.offsetLeft - x) - Math.abs(q.offsetTop - y))[0]; if (near) near.focus();
            };
            return s;
        }
        renderMobile() {
            const bar = 54, ui = document.createDocumentFragment(); this.rects = [];
            for (const id in this.panels) id === this.mob ? this.show(id, 0, 0, this.w, this.h - bar) : this.hide(id);
            const nav = el('div', 'wk-mbar'); nav.setAttribute('role', 'tablist'); this.box(nav, 0, this.h - bar, this.w, bar);
            this.opt.mobile.filter(id => this.ids.has(id)).forEach(id => {
                const b = el('button', 'wk-mtab' + (id === this.mob ? ' on' : '')); b.type = 'button'; b.setAttribute('role', 'tab'); b.setAttribute('aria-selected', id === this.mob);
                b.append(el('span', '', this.panels[id].dataset.short || this.title(id))); if (this.badges[id]) b.append(el('b', 'wk-badge', this.badges[id]));
                b.onclick = () => { this.mob = id; this.save(); this.render(); }; nav.append(b);
            });
            ui.append(nav); this.ui.replaceChildren(ui);
            const on = nav.querySelector('.on'); if (on) nav.scrollLeft = on.offsetLeft - (this.w - on.offsetWidth) / 2;
        }
        box(e, x, y, w, h) { e.style.left = x + 'px'; e.style.top = y + 'px'; e.style.width = w + 'px'; e.style.height = Math.max(0, h) + 'px'; }
        show(id, x, y, w, h) { const p = this.panels[id]; this.box(p, x, y, w, h); if (p.style.visibility !== 'visible') { p.style.visibility = 'visible'; p.removeAttribute('inert'); } p.dataset.w = w < 300 ? 's' : w < 620 ? 'm' : 'l'; }
        // Hidden panels keep their size: the chart library must not be squeezed to zero and back.
        hide(id) { const p = this.panels[id]; if (p.style.visibility !== 'hidden') { p.style.visibility = 'hidden'; p.setAttribute('inert', ''); } }

        // ── moving panels ─────────────────────────────────────────
        find(id) { return groups(this.tree).find(n => n.p.includes(id)); }
        detach(id) { const n = this.find(id); if (n) n.p = n.p.filter(p => p !== id); }
        dock(id, target, side) {
            if (side === 'center') {
                if (target.p.includes(id)) { target.a = id; return this.done(); }
                this.detach(id); target.p.push(id); target.a = id;
            } else {
                if (target.t === 'g' && target.p.length === 1 && target.p[0] === id) return;
                this.detach(id);
                const dir = side === 'left' || side === 'right' ? 'row' : 'col', first = side === 'left' || side === 'top', n = g(id);
                const parent = parentOf(this.tree, target), share = target === this.tree && target.t !== 'g' ? [1, 3] : target.t === 'g' && target.p.includes('chart') ? [1, dir === 'row' ? 3 : 2.2] : [1, 1];
                const wrap = { t: dir, k: first ? [n, target] : [target, n], s: first ? share : share.slice().reverse() };
                if (parent) parent.k[parent.k.indexOf(target)] = wrap; else this.tree = wrap;
            }
            this.done();
        }
        done() { this.tree = prune(this.tree); this.name = ''; this.max = null; this.save(); this.render(); }
        close(id) { this.detach(id); this.done(); }
        open(id) {
            if (this.isMobile) { this.mob = id; this.save(); return this.render(); }
            const n = this.find(id);
            if (n) { n.a = id; if (this.max && !n.p.includes(this.max)) this.max = null; this.save(); return this.render(); }
            const mate = (this.opt.mates[id] || []).map(m => this.find(m)).find(Boolean);
            if (mate) { mate.p.push(id); mate.a = id; } else if (this.tree) { const t = this.tree; this.tree = t.t === 'row' ? (t.k.push(g(id)), t.s.push(t.s.reduce((a, b) => a + b, 0) / t.s.length), t) : row([3, 1], t, g(id)); } else this.tree = g(id);
            this.done();
        }
        toggleMax(id) { this.max = this.max ? null : id; if (this.max) { const n = this.find(id); n.a = id; } this.render(); }
        usePreset(name) { this.tree = prune(this.preset(name)); this.name = name; this.max = null; this.save(); this.render(); }

        startDrag(e, id) {
            if (e.button || this.locked || this.max || e.pointerType === 'touch') return;
            const sx = e.clientX, sy = e.clientY; this.justDragged = false;
            const mv = ev => {
                if (!this.drag) {
                    if (Math.hypot(ev.clientX - sx, ev.clientY - sy) < 6) return;
                    this.drag = { id, ghost: el('div', 'wk-ghost', this.title(id)), zone: el('div', 'wk-zone') };
                    document.body.append(this.drag.ghost); this.ui.append(this.drag.zone); document.body.classList.add('wk-dragging');
                }
                this.drag.ghost.style.transform = 'translate(' + (ev.clientX + 12) + 'px,' + (ev.clientY + 12) + 'px)';
                this.aim(ev);
            };
            const up = () => {
                window.removeEventListener('pointermove', mv); window.removeEventListener('pointerup', up); window.removeEventListener('pointercancel', cancel);
                if (!this.drag) return; const d = this.drag; this.endDrag(); this.justDragged = true; setTimeout(() => this.justDragged = false, 0);
                if (d.to) this.dock(id, d.to, d.side);
            };
            const cancel = () => { if (this.drag) this.drag.to = null; up(); };
            window.addEventListener('pointermove', mv); window.addEventListener('pointerup', up); window.addEventListener('pointercancel', cancel);
        }
        aim(ev) {
            const r = this.root.getBoundingClientRect(), x = ev.clientX - r.left, y = ev.clientY - r.top, d = this.drag, E = 14;
            let to = null, side = '', b = null;
            if (x > -30 && y > -30 && x < this.w + 30 && y < this.h + 30) {
                const edge = x < E ? 'left' : x > this.w - E ? 'right' : y > this.h - E ? 'bottom' : '';
                if (edge && this.tree.t !== 'g') { to = this.tree; side = edge; b = { x: 0, y: 0, w: this.w, h: this.h }; }
                else {
                    b = this.rects.find(q => x >= q.x && x <= q.x + q.w && y >= q.y && y <= q.y + q.h);
                    if (b) {
                        to = b.n; const fx = (x - b.x) / b.w, fy = (y - b.y) / b.h;
                        const near = [['left', fx], ['right', 1 - fx], ['top', fy], ['bottom', 1 - fy]].sort((p, q) => p[1] - q[1])[0];
                        side = y - b.y < HEAD || near[1] > .26 ? 'center' : near[0];
                    }
                }
            }
            d.to = to; d.side = side; d.zone.hidden = !to; if (!to) return;
            let { x: X, y: Y, w: W, h: H } = b; const q = to === this.tree && to.t !== 'g' ? .25 : .5;
            if (side === 'left') W *= q; if (side === 'right') { X += W * (1 - q); W *= q; } if (side === 'top') H *= q; if (side === 'bottom') { Y += H * (1 - q); H *= q; }
            this.box(d.zone, X, Y, W, H); d.zone.textContent = side === 'center' ? 'Add as a tab' : '';
        }
        endDrag() { const d = this.drag; if (!d) return; d.ghost.remove(); d.zone.remove(); document.body.classList.remove('wk-dragging'); this.drag = null; }

        // ── menus ─────────────────────────────────────────────────
        openMenu(btn, build) {
            this.closeMenu(); const m = el('div', 'wk-menu'); m.setAttribute('role', 'menu'); build(m); document.body.append(m);
            const r = btn.getBoundingClientRect(); m.style.top = Math.min(r.bottom + 6, window.innerHeight - m.offsetHeight - 8) + 'px'; m.style.left = Math.max(8, Math.min(r.right - m.offsetWidth, window.innerWidth - m.offsetWidth - 8)) + 'px';
            this.menu = m; this.menuBtn = btn; btn.setAttribute('aria-expanded', 'true');
            const it = [...m.querySelectorAll('button:not(:disabled)')]; if (it[0]) it[0].focus({ preventScroll: true });
            m.onkeydown = e => { const d = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0; if (!d) return; e.preventDefault(); it[(it.indexOf(document.activeElement) + d + it.length) % it.length].focus(); };
        }
        closeMenu(focus) { if (!this.menu) return; this.menu.remove(); this.menu = null; const b = this.menuBtn; this.menuBtn = null; if (b) { b.setAttribute('aria-expanded', 'false'); if (focus) b.focus(); } }
        item(m, text, fn, o) {
            o = o || {}; const b = el('button', 'wk-mi' + (o.on ? ' on' : '')); b.type = 'button'; b.setAttribute('role', o.check ? 'menuitemcheckbox' : 'menuitem'); if (o.check) b.setAttribute('aria-checked', !!o.on);
            b.append(el('span', '', text)); if (o.note) b.append(el('small', '', o.note)); b.disabled = !!o.off; b.onclick = () => { if (!o.stay) this.closeMenu(); fn(); }; m.append(b); return b;
        }
        panelMenu(n, btn) {
            const id = n.a;
            this.openMenu(btn, m => {
                m.append(el('h4', '', this.title(id)));
                const solo = n.p.length === 1 && n === this.tree;
                [['Dock to the left', 'left'], ['Dock to the right', 'right'], ['Dock to the bottom', 'bottom']].forEach(([t, s]) => this.item(m, t, () => {
                    this.detach(id); this.tree = prune(this.tree); this.dock(id, this.tree, s);
                }, { off: this.locked || solo }));
                if (n.p.length > 1) this.item(m, 'Split out of this tab group', () => this.dock(id, n, 'bottom'), { off: this.locked });
                m.append(el('hr'));
                this.item(m, 'Close panel', () => this.close(id), { off: this.locked });
            });
        }
        layoutMenu(btn) {
            this.openMenu(btn, m => {
                m.append(el('h4', '', 'Layouts'));
                for (const k in this.opt.presets) { const p = this.opt.presets[k]; this.item(m, p.title, () => this.usePreset(k), { on: this.name === k, note: p.note }); }
                m.append(el('h4', '', 'Panels'));
                for (const id in this.panels) this.item(m, this.title(id), () => { this.find(id) ? this.close(id) : this.open(id); this.layoutMenu(btn); }, { check: true, on: !!this.find(id), off: this.locked });
                m.append(el('hr'));
                this.item(m, this.locked ? 'Unlock layout' : 'Lock layout', () => { this.locked = !this.locked; this.save(); this.render(); }, { note: this.locked ? 'Panels cannot be moved now' : 'Stops accidental moves' });
            });
        }
        badge(id, text) { const t = text ? String(text) : ''; if ((this.badges[id] || '') === t) return; this.badges[id] = t; if (!this.drag) this.render(); }
        destroy() { this.ac.abort(); this.ro.disconnect(); this.closeMenu(); this.endDrag(); }
    }

    window.vxDock = {
        init(rootId, opt) { if (typeof opt === 'string') opt = this.presets[opt]; this.dispose(rootId); const r = document.getElementById(rootId); if (!r) return false; spaces.set(rootId, new Space(r, opt)); return true; },
        open(rootId, id) { const s = spaces.get(rootId); if (s && s.ids.has(id)) s.open(id); },
        // Brings a panel forward only when it is already part of the layout.
        reveal(rootId, id) { const s = spaces.get(rootId); if (!s || !s.ids.has(id)) return; const n = !s.isMobile && s.find(id); if (n && n.a !== id) { n.a = id; s.save(); s.render(); } },
        badges(rootId, map) { const s = spaces.get(rootId); if (s) for (const k in map) s.badge(k, map[k]); },
        dispose(rootId) { const s = spaces.get(rootId); if (s) { s.destroy(); spaces.delete(rootId); } },
        presets: {
            market: {
                key: 'market', start: 'trade',
                mobile: ['chart', 'ticket', 'signals', 'blotter', 'brief', 'watch', 'book'],
                mates: { ticket: ['position', 'book', 'brief'], position: ['ticket', 'brief'], signals: ['watch'], watch: ['signals'], book: ['brief', 'ticket'], brief: ['book', 'signals'], blotter: ['chart'], chart: [] },
                presets: {
                    trade: {
                        title: 'Trade', note: 'Chart, order ticket, positions',
                        wide: row([1.05, 4, 1.35], col([1, 1.25], g('signals'), g('watch')), col([2.1, 1], g('chart'), g('blotter')), col([1.75, 1], g('ticket', 'position'), g('brief', 'book'))),
                        narrow: row([2.6, 1], col([1.9, 1], g('chart'), g('blotter')), col([1.7, 1], g('ticket', 'position', 'book'), g('signals', 'watch', 'brief')))
                    },
                    analysis: {
                        title: 'Analysis', note: 'Big chart with the plain-language reading',
                        wide: row([1, 4.4, 1.5], g('watch'), g('chart'), col([1.5, 1], g('brief'), g('signals', 'book'))),
                        narrow: row([2.6, 1], g('chart'), col([1.4, 1], g('brief'), g('signals', 'watch', 'book')))
                    },
                    scalp: {
                        title: 'Order flow', note: 'Order book next to the chart',
                        wide: row([4, 1.1, 1.3], col([2.6, 1], g('chart'), g('blotter')), g('book'), g('ticket', 'position', 'signals')),
                        narrow: row([2.2, 1, 1.2], g('chart'), g('book'), g('ticket', 'position', 'blotter'))
                    },
                    monitor: {
                        title: 'Monitor', note: 'Positions first',
                        wide: row([3, 1.4], col([1, 1.15], g('chart'), g('blotter')), col([1, 1], g('position', 'ticket'), g('signals', 'watch', 'brief'))),
                        narrow: col([1, 1.2], g('chart', 'brief'), g('blotter', 'position', 'signals'))
                    }
                }
            }
        }
    };
})();
