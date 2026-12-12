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
        isNarrow() { return window.matchMedia('(max-width: 899px)').matches; },
        // the shared menu tree (AppMenuModel) and the ids Lite runs, for the menu check (UAT/lite/test-lite-menubar.mjs)
        setModel(json, runnable) { try { lm.model = JSON.parse(json); lm.runnable = runnable || []; } catch (e) { console.warn('[liteMenu] model', e); } },
        openDebugViewer(which) { window.open('debug/viewers.html?lite=1' + (which ? '#' + which : ''), '_blank'); },
    };
    window.liteMenu = lm;
})();
