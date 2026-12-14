// Lite's app menu helpers (docs/projects/lite-align-plan.md L1-L3): recents, screenshot, speed, volume, small prefs.
// Everything persistent lives in localStorage under "lite.menu.*" (small values; the big stores stay in IndexedDB).
(function () {
    const P = 'lite.menu.';
    const lm = {
        prefGet(k) { try { return localStorage.getItem(P + k); } catch { return null; } },
        prefSet(k, v) { try { if (v == null) localStorage.removeItem(P + k); else localStorage.setItem(P + k, String(v)); } catch { } },

        // ---- Recent ROMs (newest first, max 10) ----
        recents() { try { return JSON.parse(localStorage.getItem(P + 'recents') || '[]'); } catch { return []; } },
        pushRecent(key) {
            if (!key) return lm.recents();
            const list = lm.recents().filter(k => k !== key); list.unshift(key);
            const out = list.slice(0, 10); lm.prefSet('recents', JSON.stringify(out)); return out;
        },
        clearRecents() { lm.prefSet('recents', '[]'); return []; },

        // ---- Take Screenshot: the next drawn frame (the WebGL buffer is only valid in the task that drew it), else the canvas as it is ----
        screenshot(name) {
            return new Promise(resolve => {
                const canvas = document.getElementById('nes-canvas');
                if (!canvas) { resolve(false); return; }
                const save = () => {
                    try {
                        canvas.toBlob(b => {
                            if (!b) { resolve(false); return; }
                            const a = document.createElement('a'); a.href = URL.createObjectURL(b); a.download = name || 'screenshot.png';
                            document.body.appendChild(a); a.click(); a.remove(); setTimeout(() => URL.revokeObjectURL(a.href), 4000); resolve(true);
                        }, 'image/png');
                    } catch { resolve(false); }
                };
                const ni = window.nesInterop;
                if (!ni || typeof ni.drawFrame !== 'function') { save(); return; }
                const orig = ni.drawFrame; let done = false;
                ni.drawFrame = function () { const r = orig.apply(this, arguments); if (!done) { done = true; ni.drawFrame = orig; save(); } return r; };
                setTimeout(() => { if (!done) { done = true; ni.drawFrame = orig; save(); } }, 250);   // paused: no frame comes
            });
        },

        // ---- Emulation Speed: Emulator.SetEmulationSpeed (C#) picks fast-forward (3 frames a tick) and this pacing multiplier on the frame loop ----
        setPace(mul) { const v = Math.max(0.05, Math.min(4, Number(mul) || 1)); if (window.nesInterop) window.nesInterop._speedMul = v; return v; },
        getSpeed() { const v = Number(lm.prefGet('speed')); return isFinite(v) && v > 0 ? v : 1; },
        speedFromKnob(v) { const r = window.nesInterop && window.nesInterop._dotNetRef; if (r) r.invokeMethodAsync('SetEmulationSpeed', Number(v)).catch(() => { }); },

        // ---- Volume (master bus) + mute ----
        async setVolume(v) { const ni = window.nesInterop; if (!ni || !ni.setMasterVolume) return 1; lm.prefSet('muted', null); return await ni.setMasterVolume(v, true); },
        getVolume() { const ni = window.nesInterop; return ni && ni.getMasterVolume ? ni.getMasterVolume() : 1; },
        async setMuted(on) {
            const ni = window.nesInterop; if (!ni) return false;
            if (on) { lm.prefSet('unmuteTo', ni.getMasterVolume()); window._nesMasterGain && (window._nesMasterGain.gain.value = 0); lm.prefSet('muted', '1'); }
            else { const back = Number(lm.prefGet('unmuteTo')); lm.prefSet('muted', null); await ni.setMasterVolume(isFinite(back) && back > 0 ? back : 1, false); }
            return !!on;
        },
        isMuted() { return lm.prefGet('muted') === '1'; },

        // ---- Emulator > State > Load State File: the browser's file picker; resolves the bytes, or null when cancelled ----
        pickFileBytes(accept) {
            return new Promise(resolve => {
                const inp = document.createElement('input'); inp.type = 'file'; if (accept) inp.accept = accept; inp.style.display = 'none';
                let done = false; const fin = v => { if (done) return; done = true; inp.remove(); resolve(v); };
                inp.addEventListener('change', async () => { const f = inp.files && inp.files[0]; if (!f) { fin(null); return; } try { fin(new Uint8Array(await f.arrayBuffer())); } catch { fin(null); } });
                inp.addEventListener('cancel', () => fin(null));
                document.body.appendChild(inp); inp.click();
            });
        },

        // ---- Display: smoothing off = pixel-perfect nearest (default); on = bilinear ----
        setSmooth(on) { const c = document.getElementById('nes-canvas'); if (c) c.style.imageRendering = on ? 'auto' : ''; lm.prefSet('smooth', on ? '1' : null); return !!on; },
        applyStored() {
            lm.setSmooth(lm.prefGet('smooth') === '1');
            lm.applyDisplay();
            if (!lm._ppWatch) { lm._ppWatch = true; window.addEventListener('resize', () => lm.applyDisplay()); document.addEventListener('fullscreenchange', () => setTimeout(() => lm.applyDisplay(), 30)); }
        },
        // ---- Config > Display + Background Effects: the desktop's EmulatorConfig switches (Windows/EmulatorConfig.cs), same defaults:
        //      pixelPerfect / nativeAspect off, hideMenuFs on, scanlines on, shadow on. Look follows Windows/Rendering/NesDirectXRenderer.cs. ----
        _dispDefaults: { pixelPerfect: false, nativeAspect: false, hideMenuFs: true, scanlines: true, shadow: true },
        display() {
            const out = {};
            for (const k in lm._dispDefaults) { const v = lm.prefGet('disp.' + k); out[k] = v == null ? lm._dispDefaults[k] : v === '1'; }
            return out;
        },
        setDisplay(key, on) {
            if (!(key in lm._dispDefaults)) return false;
            lm.prefSet('disp.' + key, on === lm._dispDefaults[key] ? null : (on ? '1' : '0'));
            lm.applyDisplay();
            return lm.display()[key];
        },
        applyDisplay() {
            const d = lm.display(), root = document.documentElement;
            root.classList.toggle('lite-bg-scanlines', d.scanlines);
            root.classList.toggle('lite-vp-shadow', d.shadow);
            root.classList.toggle('lite-pixel-perfect', d.pixelPerfect);
            root.classList.toggle('lite-native-aspect', d.nativeAspect);
            const ni = window.nesInterop, c = document.getElementById('nes-canvas');
            const AW = (ni && ni._frameAW) || 256, H = (ni && ni._frameH) || 240;
            // the desktop's 8:7 only for 256-wide pictures 224 lines or more (NES, SNES, Genesis H32); Game Boy and Master System keep their own shape
            const native = d.nativeAspect && AW === 256 && H >= 224;
            const ratio = native ? 8 / 7 : AW / H, shape = native ? '8 / 7' : AW + ' / ' + H;
            root.style.setProperty('--screen-aspect', shape);
            root.style.setProperty('--screen-ratio', String(ratio));
            if (!c) return d;
            c.style.aspectRatio = shape;
            c.style.objectFit = native ? 'fill' : '';
            // Force Pixel Perfect: a whole-number multiple of the picture that fits the box (1x minimum); a box smaller than 1x scales to fit, as the desktop
            const box = c.parentElement;
            c.style.width = ''; c.style.height = '';
            if (d.pixelPerfect && box) {
                const bw = box.clientWidth, bh = box.clientHeight || bw / ratio;
                if (bw >= AW && bh >= H) {
                    const s = Math.max(1, Math.min(Math.floor(bw / AW), Math.floor(bh / H)));
                    c.style.width = (AW * s) + 'px'; c.style.height = (H * s) + 'px'; c.style.objectFit = 'fill'; c.style.aspectRatio = AW + ' / ' + H;
                }
            }
            return d;
        },
        // ---- L3: controller-standard knobs (Windows/Webmodules/shared/controls, linked into wwwroot/controls) ----
        mountKnobs(hostId, kind, current) {
            const host = document.getElementById(hostId);
            if (!host || host.dataset.mounted === kind || !window.BNControls) return false;
            host.innerHTML = ''; host.dataset.mounted = kind;
            const P = BNControls.param;
            if (kind === 'speed') {
                const p = P({ id: 'speed', label: 'Speed', min: 0.25, max: 4, default: 1, taper: 'log', step: 0.05, format: v => (v >= 4 ? 'No limit' : Math.round(v * 100) + '%') });
                p.set(Number(current) || 1);
                lm._speedPanel = BNControls.createPanel(host, { title: 'Emulation Speed', cols: 3, rows: 2, accent: '#4fb3ff',
                    controls: [{ type: 'knob', param: 'speed', x: 0, y: 0, w: 2, h: 2 }, { type: 'display', param: 'speed', label: 'Speed', x: 2, y: 0 }, { type: 'button', id: 'normal', label: 'Normal', glyph: '1x', x: 2, y: 1 }] },
                    [p], { onChange: (id, v) => { lm.speedFromKnob(v); lm._speedPanel && lm._speedPanel.refresh(); }, onPress: () => { lm._speedPanel.set('speed', 1); lm.speedFromKnob(1); } });
            } else if (kind === 'volume') {
                const v = P({ id: 'volume', label: 'Volume', min: 0, max: 100, default: 100, unit: '%', step: 1 });
                v.set(Math.round((Number(current) || 0) * 100));
                const m = P({ id: 'mute', label: 'Mute', default: lm.isMuted() });
                lm._volPanel = BNControls.createPanel(host, { title: 'Volume', cols: 3, rows: 2, accent: '#7fe0a0',
                    controls: [{ type: 'knob', param: 'volume', x: 0, y: 0, w: 2, h: 2 }, { type: 'display', param: 'volume', label: 'Level', x: 2, y: 0 }, { type: 'toggle', param: 'mute', x: 2, y: 1 }] },
                    [v, m], { onChange: (id, val) => { if (id === 'volume') { lm.setVolume(val / 100); lm._volPanel.set('mute', false); } else lm.setMuted(!!val); lm._volPanel.refresh(); } });
            }
            return true;
        },
        syncKnob(kind, value) {
            if (kind === 'speed' && lm._speedPanel && document.body.contains(lm._speedPanel.node)) lm._speedPanel.set('speed', Number(value) || 1);
        },
        // ---- desktop width (>= 768 px): the menu bar behaves like the Windows one (AppMenu.razor wide mode) ----
        isWide() { return window.matchMedia('(min-width: 768px)').matches; },
        watchWide(ref) {
            lm._ref = ref;
            if (!lm._wideMq) {
                lm._wideMq = window.matchMedia('(min-width: 768px)');
                lm._wideMq.addEventListener('change', e => { lm._ref && lm._ref.invokeMethodAsync('SetWide', e.matches).catch(() => { }); });
                lm._installKeys();
                lm._installAccel();
                lm._installDrop();
            }
            return lm._wideMq.matches;
        },
        // puts each flyout beside the sub-menu row that opened it (flips left at the window edge, slides up to fit) and keeps the drop-down on screen
        place() {
            const w = document.getElementById('am-panel'); if (!w || !w.classList.contains('am-menus')) return;
            const dd = w.querySelector('.am-dd');
            if (dd) { dd.style.marginLeft = '0px'; const r = dd.getBoundingClientRect(); if (r.right > innerWidth - 2) dd.style.marginLeft = Math.min(0, innerWidth - 2 - r.right) + 'px'; }
            for (const f of w.querySelectorAll('.am-fly')) {
                const row = w.querySelector('[data-sub="' + CSS.escape(f.dataset.of) + '"]');
                if (!row) continue;
                const pane = row.closest('.am-dd, .am-fly').getBoundingClientRect(), rr = row.getBoundingClientRect();
                f.style.maxHeight = (innerHeight - 8) + 'px';
                const fw = f.offsetWidth, fh = Math.min(f.scrollHeight + 2, innerHeight - 8);
                let x = pane.right - 3; if (x + fw > innerWidth - 2) x = Math.max(2, pane.left - fw + 3);
                let y = rr.top - 4; if (y + fh > innerHeight - 4) y = Math.max(4, innerHeight - 4 - fh);
                f.style.left = x + 'px'; f.style.top = y + 'px'; f.dataset.placed = '1';
            }
        },
        _until(fn, ms) { return new Promise(res => { const t0 = performance.now(); (function poll() { const v = fn(); if (v || performance.now() - t0 > (ms || 600)) res(v); else setTimeout(poll, 16); })(); }); },
        _kbd(on) { document.body.classList.toggle('am-kbd', !!on); },
        _tops() { return [...document.querySelectorAll('#app-menu .am-top')].filter(b => b.offsetParent !== null && !['cpu', 'ppu', 'apu'].includes(b.dataset.menu)); },
        _rows(pane) { return pane ? [...pane.querySelectorAll('.am-row:not(:disabled)')] : []; },
        async _openTop(btn, focusFirst) {
            if (!btn) return;
            const was = document.getElementById('am-panel');
            if (!(was && was.dataset.menu === btn.dataset.menu)) btn.click();
            const dd = await lm._until(() => { const p = document.getElementById('am-panel'); return p && p.dataset.menu === btn.dataset.menu && p.querySelector('.am-dd'); });
            if (focusFirst && dd) { const r = lm._rows(dd)[0]; (r || btn).focus(); }
        },
        async _openSub(row) {
            const id = row.dataset.sub; row.click();
            const f = await lm._until(() => document.querySelector('#am-panel .am-fly[data-of="' + CSS.escape(id) + '"]'));
            const r = lm._rows(f)[0]; if (r) r.focus();
        },
        _installKeys() {
            let altAlone = false;
            const barMode = () => { const a = document.activeElement; return a && a.classList && a.classList.contains('am-top') && a.closest('#app-menu'); };
            const leave = () => { lm._kbd(false); if (barMode()) document.activeElement.blur(); };
            document.addEventListener('keydown', async e => {
                if (!lm.isWide() || !document.getElementById('app-menu')) return;
                if (e.key === 'Alt') { altAlone = !e.repeat; return; }
                altAlone = false;
                const panel = document.getElementById('am-panel');
                const tops = lm._tops();
                const k = e.key;
                if (k === 'F10' && !e.shiftKey) { e.preventDefault(); e.stopPropagation(); if (barMode() || panel) { panel && lm._ref && lm._ref.invokeMethodAsync('CloseMenu'); leave(); } else { lm._kbd(true); tops[0] && tops[0].focus(); } return; }
                if (e.altKey && !e.ctrlKey && k.length === 1) {   // Alt+letter: the menu with that access key
                    const t = tops.find(b => b.dataset.mn === k.toLowerCase());
                    if (t) { e.preventDefault(); e.stopPropagation(); lm._kbd(true); await lm._openTop(t, true); }
                    return;
                }
                if (!panel && !barMode()) return;
                const step = (list, cur, d) => list.length ? list[((list.indexOf(cur) + d) % list.length + list.length) % list.length] : null;
                if (!panel) {   // the bar has focus, no menu open
                    const cur = document.activeElement;
                    if (k === 'ArrowRight' || k === 'ArrowLeft') { e.preventDefault(); e.stopPropagation(); const n = step(tops, cur, k === 'ArrowRight' ? 1 : -1); n && n.focus(); }
                    else if (k === 'ArrowDown' || k === 'Enter' || k === ' ') { e.preventDefault(); e.stopPropagation(); await lm._openTop(cur, true); }
                    else if (k === 'Escape') { e.preventDefault(); e.stopPropagation(); leave(); }
                    else if (k.length === 1 && !e.ctrlKey && !e.metaKey) { const t = tops.find(b => b.dataset.mn === k.toLowerCase()); if (t) { e.preventDefault(); e.stopPropagation(); await lm._openTop(t, true); } }
                    return;
                }
                const panes = [...panel.querySelectorAll('.am-dd, .am-fly')];
                const a = document.activeElement;
                const pane = (a && a.closest && a.closest('#am-panel .am-dd, #am-panel .am-fly')) || panes[panes.length - 1];
                const rows = lm._rows(pane), level = Number(pane && pane.dataset.level || 0);
                const row = rows.includes(a) ? a : null;
                const curTop = tops.find(b => b.dataset.menu === panel.dataset.menu);
                const backToParent = async () => {
                    const of = pane.dataset.of; await lm._ref.invokeMethodAsync('PopFly', level);
                    const p = await lm._until(() => document.querySelector('#am-panel [data-sub="' + CSS.escape(of) + '"]')); p && p.focus();
                };
                if (k === 'ArrowDown' || k === 'ArrowUp') { e.preventDefault(); e.stopPropagation(); const n = row ? step(rows, row, k === 'ArrowDown' ? 1 : -1) : rows[k === 'ArrowDown' ? 0 : rows.length - 1]; n && n.focus(); }
                else if (k === 'Home' || k === 'End') { e.preventDefault(); e.stopPropagation(); const n = rows[k === 'Home' ? 0 : rows.length - 1]; n && n.focus(); }
                else if (k === 'ArrowRight') { e.preventDefault(); e.stopPropagation(); if (row && row.classList.contains('am-sub')) await lm._openSub(row); else { lm._kbd(true); await lm._openTop(step(tops, curTop, 1), true); } }
                else if (k === 'ArrowLeft') { e.preventDefault(); e.stopPropagation(); if (level > 0) await backToParent(); else { lm._kbd(true); await lm._openTop(step(tops, curTop, -1), true); } }
                else if (k === 'Escape') { e.preventDefault(); e.stopPropagation(); if (level > 0) await backToParent(); else { await lm._ref.invokeMethodAsync('CloseMenu'); if (curTop && document.body.classList.contains('am-kbd')) curTop.focus(); } }
                else if ((k === 'Enter' || k === ' ') && row && row.classList.contains('am-sub')) { e.preventDefault(); e.stopPropagation(); await lm._openSub(row); }
                else if (k.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey) {
                    const t = rows.find(r => r.dataset.mn === k.toLowerCase());
                    if (t) { e.preventDefault(); e.stopPropagation(); if (t.classList.contains('am-sub')) await lm._openSub(t); else t.click(); }
                }
            }, true);
            document.addEventListener('keyup', e => {
                if (e.key !== 'Alt' || !altAlone || !lm.isWide() || !document.getElementById('app-menu')) return;
                altAlone = false; e.preventDefault(); e.stopPropagation();
                const panel = document.getElementById('am-panel');
                if (panel || barMode()) { panel && lm._ref && lm._ref.invokeMethodAsync('CloseMenu'); leave(); }
                else { const t = lm._tops()[0]; if (t) { lm._kbd(true); t.focus(); } }
            }, true);
            document.addEventListener('mousedown', e => { if (!e.target.closest || !e.target.closest('#am-panel, #app-menu')) lm._kbd(false); }, true);
        },
        // ---- the desktop's window title (AppMenu.WindowTitle) ----
        setTitle(t) { if (t) document.title = t; },
        // ---- the desktop's menu shortcut keys Lite binds (AppMenu.Accel: node id -> "Ctrl+Shift+S"); browser-reserved keys are not in it ----
        setAccel(map) { lm._accel = {}; for (const id in (map || {})) lm._accel[String(map[id]).toLowerCase()] = id; },
        _combo(e) {
            let k = e.key; if (!k || k === 'Control' || k === 'Shift' || k === 'Alt' || k === 'Meta') return '';
            if (k.length === 1) k = k.toUpperCase();
            return ((e.ctrlKey ? 'ctrl+' : '') + (e.shiftKey ? 'shift+' : '') + (e.altKey ? 'alt+' : '') + k).toLowerCase();
        },
        _installAccel() {
            document.addEventListener('keydown', e => {
                if (!lm._accel || e.repeat || e.metaKey) return;
                const id = lm._accel[lm._combo(e)]; if (!id) return;
                const t = e.target; if (t && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName))) return;
                e.preventDefault(); e.stopPropagation();
                lm._ref && lm._ref.invokeMethodAsync('RunShortcut', id).catch(() => { });
            }, true);
        },
        // ---- like the desktop window: a ROM file dropped anywhere on the page loads and runs (Emulator.OnRomsDropped) ----
        _installDrop() {
            const ni = window.nesInterop; if (!ni || !ni.initRomDragDrop) { setTimeout(lm._installDrop, 500); return; }
            ni.initRomDragDrop(document.body, null);
        },
        isNarrow() { return window.matchMedia('(max-width: 767px)').matches; },
        // the shared menu tree (AppMenuModel) and the ids Lite runs, for the menu check (UAT/lite/test-lite-menubar.mjs)
        setModel(json, runnable) { try { lm.model = JSON.parse(json); lm.runnable = runnable || []; } catch (e) { console.warn('[liteMenu] model', e); } },
        openDebugViewer(which) { window.open('debug/viewers.html?lite=1' + (which ? '#' + which : ''), '_blank'); },
    };
    window.liteMenu = lm;
})();
