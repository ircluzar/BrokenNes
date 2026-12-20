// nesInterop.js - Blazor JS interop for NES framebuffer drawing
// The phone layout (the picture with the touch pad, no page around it): a phone upright, or a phone held sideways (landscape with a short screen: the pad goes on both sides of the picture).
const MOBILE_FS_QUERY = '(max-width: 899px) and (orientation: portrait), (orientation: landscape) and (max-height: 599px)';
window.nesInterop = {
    // BrokenDev D8: the read-only debug bridge's .NET reference (Emulator.DebugJson); window.brokenNesDebug (end of file) uses it
    registerDebugBridge: function (ref) { this._debugRef = ref; return true; },
    _cache: {},
    _loopActive: false,
    // Monotonic token used to invalidate any in-flight RAF steps when restarting/stopping the loop
    _loopToken: 0,
    _dotNetRef: null,
    _rafId: null,
    _lastRafTs: 0,
    _lastFpsTime: 0,
    _framesThisSecond: 0,
    _gl: null,
    _glObjects: null,
    _hasVAO: false,
    _vaoExt: null,
    _vpW: 0,
    _vpH: 0,
    _perfMarksEnabled: false,
    // Active Clock Core id for per-core audio policy (e.g., 'TRB', 'FMC', 'CLR')
    _activeClockId: '',
    // Legacy audio mixer (no COOP/COEP): resample + chunk + equal-power crossfade
    _mixStash: null,              // Array<number> temporary queue
    _mixMaxStashSamples: 24000,   // cap ~0.5s at 48k
    _mixChunkMs: 20,              // schedule ~20ms chunks
    _fadeMs: 5,                   // overlap equal-power fade length (ms)
    _fadeCurveIn: null,
    _fadeCurveOut: null,
    _fadeCurveLen: 128,
    _ensureFadeCurves(){
        if(this._fadeCurveIn && this._fadeCurveOut) return;
        const n = this._fadeCurveLen;
        const inC = new Float32Array(n);
        const outC = new Float32Array(n);
        for(let i=0;i<n;i++){
            const t = i/(n-1);
            // equal-power curves
            inC[i] = Math.sin(1.57079632679 * t);
            outC[i] = Math.cos(1.57079632679 * t);
        }
        this._fadeCurveIn = inC; this._fadeCurveOut = outC;
    },
    _resampleLinear(src, srcRate, dstRate){
        if(!src || !src.length) return new Float32Array(0);
        if(!isFinite(srcRate) || !isFinite(dstRate) || srcRate<=0 || dstRate<=0) return Float32Array.from(src);
        if(Math.abs(srcRate - dstRate) < 1e-6) return (src instanceof Float32Array) ? src : Float32Array.from(src);
        const ratio = srcRate / dstRate;
        const outLen = Math.max(1, Math.round(src.length / ratio));
        const out = new Float32Array(outLen);
        for(let i=0;i<outLen;i++){
            const s = i * ratio;
            const i0 = Math.floor(s);
            const i1 = Math.min(i0+1, src.length-1);
            const a = src[i0] || 0;
            const b = src[i1] || 0;
            const t = s - i0;
            out[i] = a + (b - a) * t;
        }
        return out;
    },
    _stashAppend(samples){
        if(!samples || samples.length===0) return;
        if(!this._mixStash) this._mixStash = [];
        const cap = this._mixMaxStashSamples|0;
        const need = this._mixStash.length + samples.length - cap;
        if(need > 0){ this._mixStash.splice(0, need); }
        for(let i=0;i<samples.length;i++) this._mixStash.push(samples[i]);
    },
    _stashTake(n){
        if(!this._mixStash || this._mixStash.length < n) return null;
        const out = new Float32Array(n);
        for(let i=0;i<n;i++) out[i] = this._mixStash[i];
        this._mixStash.splice(0, n);
        return out;
    },
    // Frame-skip configuration (skip video present when behind; keep audio steady)
    _frameSkipEnabled: true,
    _maxFrameSkips: 1,
    _skipsThisBurst: 0,
    _targetFps: 60,
    // Deprecated single toggle flags replaced by registry-driven system
    _shaderEnabled: true, // kept for backward compatibility (toggle between first two registered shaders if desired)
    _rfStrength: 1.35, // Default RF strength (uniform uStrength if present)
    _basicLogged: false,
    _dbPromise: null,
    // ===== Audio volume state (persisted in IDB) =====
    _audioLoaded: false,
    _audioVolumes: { master: 1.0, music: 0.42, sfx: 0.8 },
    // ================= Shader Registry (extensible) =================
    // Internal registry: key -> { displayName, fragment, vertex(optional), meta }
    _shaderRegistry: {},
    // Compiled program objects: key -> { program, aPos, aTex, uTime, uTexSize, uStrength }
    _shaderPrograms: {},
    _sharedVertexSource: "attribute vec2 aPos;attribute vec2 aTex;varying vec2 vTex;void main(){vTex=aTex;gl_Position=vec4(aPos,0.0,1.0);}",
    _activeShaderKey: 'RF', // default
    registerShader(key, displayName, fragmentSrc, options){
        if(!key||!fragmentSrc) return;
        this._shaderRegistry[key]={ key, displayName: displayName||key, fragment: fragmentSrc, options: options||{} };
    },
    getShaderOptions(){
        if(Object.keys(this._shaderRegistry).length===0){
            // In case initialization path (WebGL init) not hit yet
            this._registerBuiltInShaders();
        }
        return Object.keys(this._shaderRegistry).map(k=>({ key: k, label: this._shaderRegistry[k].displayName }));
    },
    getActiveShader(){ return this._activeShaderKey; },
    setShader(key){
        if(Object.keys(this._shaderRegistry).length===0){
            this._registerBuiltInShaders();
        }
        if(!this._shaderRegistry[key]) return this._shaderRegistry[this._activeShaderKey]?.displayName||'';
        this._activeShaderKey = key;
        // ensure programs built
        if(this._gl && this._glObjects && !this._shaderPrograms[key]){
            this._buildAllShaderPrograms();
        }
        return this._shaderRegistry[key].displayName;
    },
    // Legacy toggle (kept so existing C# calls won't break if any remain)
    toggleShader(){
        const keys = Object.keys(this._shaderRegistry);
        if(keys.length<2) return this._shaderEnabled;
        const idx = keys.indexOf(this._activeShaderKey);
        const next = keys[(idx+1)%keys.length];
        this.setShader(next);
        this._shaderEnabled = true; // always enabled in new system
        return true;
    },

    // ================= IndexedDB Helpers =================
    _openDb() {
        if (this._dbPromise) return this._dbPromise;
        this._dbPromise = new Promise((resolve, reject) => {
            try {
                const req = indexedDB.open('nesStorage', 1);
                req.onupgradeneeded = (e) => {
                    const db = req.result;
                    if (!db.objectStoreNames.contains('roms')) {
                        db.createObjectStore('roms', { keyPath: 'name' });
                    }
                    if (!db.objectStoreNames.contains('kv')) {
                        const kv = db.createObjectStore('kv', { keyPath: 'key' });
                        kv.createIndex('key_idx', 'key', { unique: true });
                    }
                };
                req.onsuccess = () => resolve(req.result);
                req.onerror = () => reject(req.error || new Error('IndexedDB open error'));
            } catch (e) { reject(e); }
        });
        return this._dbPromise;
    },
    _tx(store, mode) {
        return this._openDb().then(db => db.transaction(store, mode).objectStore(store));
    },
    async idbSetItem(key, value) {
        try {
            const store = await this._tx('kv', 'readwrite');
            await new Promise((res, rej) => {
                const r = store.put({ key, value });
                r.onsuccess = () => res();
                r.onerror = () => rej(r.error);
            });
        } catch (e) { console.warn('idbSetItem failed', e); }
    },
    async idbGetItem(key) {
        try {
            const store = await this._tx('kv', 'readonly');
            return await new Promise((res, rej) => {
                const r = store.get(key);
                r.onsuccess = () => res(r.result ? r.result.value : null);
                r.onerror = () => rej(r.error);
            });
        } catch { return null; }
    },
    async idbRemoveItem(key) {
        try {
            const store = await this._tx('kv', 'readwrite');
            await new Promise((res, rej) => { const r = store.delete(key); r.onsuccess = () => res(); r.onerror = () => rej(r.error); });
        } catch {}
    },
    // ---- Binary siblings of idbSetItem/idbGetItem, for save data that is genuinely bytes ----
    //
    // WHY NOT just base64 through idbSetItem: a mapper-30 (UNROM-512) flash blob is up to 525,336
    // bytes once the game has erased the whole chip, and base64 inflates that by a third before it
    // is ever stored. IndexedDB persists values with the structured clone algorithm, which takes a
    // Uint8Array natively - no encode on write, no decode on read, and no ~700KB string sitting in
    // memory during either. (Same reasoning that already moved ROM blobs off localStorage into the
    // 'roms' store; these live in the same DB, no version bump needed.)
    //
    // WHY THESE REPORT FAILURE and idbSetItem does not: idbSetItem backs preferences, where a lost
    // write is a shrug. This backs the player's save game. A battery write that silently fails is
    // indistinguishable from one that worked right up until they come back and find their progress
    // gone, so the caller has to be able to tell - quota-exceeded and private-mode IDB refusals are
    // both real on mobile. The C# side uses the false to keep its "what's already stored" tracker
    // honest, so the next autosave retries instead of assuming the bytes landed.
    async idbSetBytes(key, bytes) {
        try {
            if (!bytes) return false;
            // Copy into a plain Uint8Array. The array handed over by Blazor interop is not
            // guaranteed to outlive this call, and structured clone must see an ordinary
            // (non-shared, non-detached) buffer.
            const value = new Uint8Array(bytes);
            const store = await this._tx('kv', 'readwrite');
            await new Promise((res, rej) => {
                const r = store.put({ key, value });
                r.onsuccess = () => res();
                r.onerror = () => rej(r.error);
            });
            return true;
        } catch (e) { console.warn('idbSetBytes failed', key, e); return false; }
    },
    // BrokenDev D6, the bug capture: the note (the browser's own prompt: null when cancelled), and the bundle handed to the browser as a download
    askBugNote(message) {
        const v = window.prompt(message, '');
        return v === null ? null : String(v);
    },
    downloadBytes(name, bytes, mime) {
        const blob = new Blob([bytes], { type: mime || 'application/octet-stream' });
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url; a.download = name; a.style.display = 'none';
        document.body.appendChild(a); a.click(); a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 30000);
        return true;
    },
    async idbGetBytes(key) {
        try {
            const store = await this._tx('kv', 'readonly');
            const v = await new Promise((res, rej) => {
                const r = store.get(key);
                r.onsuccess = () => res(r.result ? r.result.value : null);
                r.onerror = () => rej(r.error);
            });
            if (v === null || v === undefined) return null;
            if (v instanceof Uint8Array) return v;
            if (v instanceof ArrayBuffer) return new Uint8Array(v);
            if (ArrayBuffer.isView(v)) return new Uint8Array(v.buffer, v.byteOffset, v.byteLength);
            // Anything else under this key was not written by idbSetBytes. Refuse rather than hand
            // back something the caller would misread as save data.
            console.warn('idbGetBytes: unexpected value type for', key);
            return null;
        } catch (e) { console.warn('idbGetBytes failed', key, e); return null; }
    },
    async idbKeys(prefix) {
        try {
            const store = await this._tx('kv', 'readonly');
            return await new Promise((res, rej) => {
                const keys = [];
                const req = store.openCursor();
                req.onsuccess = (e) => {
                    const cur = e.target.result;
                    if (cur) {
                        if (!prefix || cur.key.startsWith(prefix)) keys.push(cur.key);
                        cur.continue();
                    } else res(keys);
                };
                req.onerror = () => rej(req.error);
            });
        } catch { return []; }
    },
    // State helpers mimic localStorage key pattern used previously
    async saveStateChunk(key, value){ await this.idbSetItem(key, value); },
    async getStateChunk(key){ return await this.idbGetItem(key); },
    async removeStateKey(key){ await this.idbRemoveItem(key); },
    async saveRom(name, base64) {
        try {
            const store = await this._tx('roms', 'readwrite');
            await new Promise((res, rej) => { const r = store.put({ name, base64 }); r.onsuccess = () => res(); r.onerror = () => rej(r.error); });
        } catch (e) { console.warn('saveRom failed', e); }
    },
    async getStoredRoms() {
        try {
            const store = await this._tx('roms', 'readonly');
            return await new Promise((res, rej) => {
                if ('getAll' in store) {
                    const r = store.getAll();
                    r.onsuccess = () => res(r.result || []);
                    r.onerror = () => rej(r.error);
                } else {
                    const out = [];
                    const cursorReq = store.openCursor();
                    cursorReq.onsuccess = (e) => {
                        const cur = e.target.result;
                        if (cur) { out.push(cur.value); cur.continue(); } else res(out); };
                    cursorReq.onerror = () => rej(cursorReq.error);
                }
            });
        } catch { return []; }
    },
    async removeStoredRom(name) {
        try {
            const store = await this._tx('roms', 'readwrite');
            await new Promise((res, rej) => { const r = store.delete(name); r.onsuccess = () => res(); r.onerror = () => rej(r.error); });
        } catch {}
    },

    ensureAudioContext(){
        try {
            if(!window.nesAudioCtx){
                window.nesAudioCtx = new (window.AudioContext || window.webkitAudioContext)();
            }
            const ctx = window.nesAudioCtx;
            if(ctx.state === 'suspended'){
                ctx.resume();
            }
            // Prime timeline so first buffer schedules slightly ahead
            window._nesAudioTimeline = ctx.currentTime + 0.02;
            // Track currently scheduled sources for optional flush
            if(!window._nesActiveSources) window._nesActiveSources = [];
            // Ensure global gain graph exists
            if(!window._nesMasterGain){
                try {
                    window._nesMasterGain = ctx.createGain();
                    window._nesMusicGain = ctx.createGain();
                    window._nesSfxGain = ctx.createGain();
                    // default values until persisted values applied
                    window._nesMasterGain.gain.value = this._effMaster();
                    window._nesMusicGain.gain.value = this._audioVolumes.music;
                    window._nesSfxGain.gain.value = this._audioVolumes.sfx;
                    // Route: music/sfx -> master -> destination
                    window._nesMusicGain.connect(window._nesMasterGain);
                    window._nesSfxGain.connect(window._nesMasterGain);
                    if(!window._nesMasterGain._nesConnected){ try { window._nesMasterGain.connect(ctx.destination); window._nesMasterGain._nesConnected = true; } catch{} }
                } catch(e){ console.warn('gain graph init failed', e); }
            }
            // Apply saved volumes once per session after gains exist
            if(!this._audioLoaded){ try { this.applySavedAudioVolumes(); } catch{} }
        } catch(e){ console.warn('ensureAudioContext failed', e); }
    },
    // Persist and apply audio volume settings
    async applySavedAudioVolumes(){
        try {
            // load from IDB (if present), else defaults remain
            const m = await this.idbGetItem('audio_master');
            const mu = await this.idbGetItem('audio_music');
            const s = await this.idbGetItem('audio_sfx');
            const clamp = (v)=>Math.max(0, Math.min(1, Number(v)));
            try {
                if(typeof m === 'number' && isFinite(m)) {
                    this._audioVolumes.master = clamp(m);
                } else {
                    // Persist defaults on first run so settings match code defaults
                    await this.idbSetItem('audio_master', this._audioVolumes.master);
                }
            } catch{}
            try {
                if(typeof mu === 'number' && isFinite(mu)) {
                    this._audioVolumes.music = clamp(mu);
                } else {
                    await this.idbSetItem('audio_music', this._audioVolumes.music);
                }
            } catch{}
            try {
                if(typeof s === 'number' && isFinite(s)) {
                    this._audioVolumes.sfx = clamp(s);
                } else {
                    await this.idbSetItem('audio_sfx', this._audioVolumes.sfx);
                }
            } catch{}
        } catch{}
        try {
            const ctx = window.nesAudioCtx || new (window.AudioContext||window.webkitAudioContext)();
            window.nesAudioCtx = ctx;
            // Ensure gains exist
            if(!window._nesMasterGain){
                window._nesMasterGain = ctx.createGain();
                window._nesMusicGain = ctx.createGain();
                window._nesSfxGain = ctx.createGain();
                window._nesMusicGain.connect(window._nesMasterGain);
                window._nesSfxGain.connect(window._nesMasterGain);
                window._nesMasterGain.connect(ctx.destination);
            }
            window._nesMasterGain.gain.value = this._effMaster();
            window._nesMusicGain.gain.value = this._audioVolumes.music;
            window._nesSfxGain.gain.value = this._audioVolumes.sfx;
            this._audioLoaded = true;
            return { ...this._audioVolumes };
        } catch(e){ console.warn('applySavedAudioVolumes failed', e); return { ...this._audioVolumes }; }
    },
    getAudioVolumes(){ return { ...this._audioVolumes }; },
    // Lite menu mute (lite.menu.muted) survives reloads: every place that (re)applies the master gain uses this
    _effMaster(){ try { if(localStorage.getItem('lite.menu.muted')==='1') return 0; } catch{} return this._audioVolumes.master; },
    getMasterVolume(){ return (this._audioVolumes && typeof this._audioVolumes.master==='number') ? this._audioVolumes.master : 1.0; },
    getMusicVolume(){ return (this._audioVolumes && typeof this._audioVolumes.music==='number') ? this._audioVolumes.music : 0.42; },
    getSfxVolume(){ return (this._audioVolumes && typeof this._audioVolumes.sfx==='number') ? this._audioVolumes.sfx : 0.8; },
    async setMasterVolume(v, persist){
        try {
            let val = Number(v); if(!isFinite(val)) return this._audioVolumes.master; val = Math.max(0, Math.min(1, val));
            this._audioVolumes.master = val;
            if(window._nesMasterGain){ try { window._nesMasterGain.gain.value = this._effMaster(); } catch{} }
            if(persist){ try { await this.idbSetItem('audio_master', val); } catch{} }
            return val;
        } catch { return this._audioVolumes.master; }
    },
    async setMusicVolume(v, persist){
        try {
            let val = Number(v); if(!isFinite(val)) return this._audioVolumes.music; val = Math.max(0, Math.min(1, val));
            this._audioVolumes.music = val;
            if(window._nesMusicGain){ try { window._nesMusicGain.gain.value = val; } catch{} }
            if(persist){ try { await this.idbSetItem('audio_music', val); } catch{} }
            return val;
        } catch { return this._audioVolumes.music; }
    },
    async setSfxVolume(v, persist){
        try {
            let val = Number(v); if(!isFinite(val)) return this._audioVolumes.sfx; val = Math.max(0, Math.min(1, val));
            this._audioVolumes.sfx = val;
            if(window._nesSfxGain){ try { window._nesSfxGain.gain.value = val; } catch{} }
            if(persist){ try { await this.idbSetItem('audio_sfx', val); } catch{} }
            return val;
        } catch { return this._audioVolumes.sfx; }
    },
    flushAudioOutput(){
        try {
            // Stop any scheduled sources and reset timeline to small lead
            const ctx = window.nesAudioCtx;
            if(ctx){
                const now = ctx.currentTime;
                if(window._nesActiveSources){
                    try { window._nesActiveSources.forEach(node=>{ try{ node.stop ? node.stop(now) : (node.disconnect && node.disconnect()); }catch{} }); } catch{}
                    window._nesActiveSources.length = 0;
                }
                window._nesAudioTimeline = now + 0.02;
                window._nesLastRate = 1.0;
                // Clear legacy mixer stash
                if(this._mixStash) this._mixStash.length = 0;
            }
        } catch(e){ console.warn('flushAudioOutput failed', e); }
    },
    resetAudioTimeline(){
        try{
            if(!window.nesAudioCtx){
                window.nesAudioCtx = new (window.AudioContext || window.webkitAudioContext)();
            }
            const ctx = window.nesAudioCtx;
            if(ctx.state === 'suspended'){
                ctx.resume();
            }
            // Reset scheduling to just ahead of current time to avoid gaps/overlaps after state loads
            window._nesAudioTimeline = ctx.currentTime + 0.02;
        }catch(e){ console.warn('resetAudioTimeline failed', e); }
    },
    // ================= Title Screen Music =================
    _titleMusicEl: null,
    _titleMusicGain: null,
    _titleMusicSrc: null,
    ensureTitleMusic(){
        try {
            this.ensureAudioContext();
            const ctx = window.nesAudioCtx;
            if(!this._titleMusicEl){
                const el = document.getElementById('titleMusic');
                if(!el){
                    // Fallback create (hidden)
                    const created = document.createElement('audio');
                    created.id='titleMusic';
                    created.src='music/TitleScreen.mp3';
                    created.loop=true; created.preload='auto';
                    created.style.display='none';
                    document.body.appendChild(created);
                    this._titleMusicEl = created;
                } else { this._titleMusicEl = el; }
            }
            if(!this._titleMusicGain){
                this._titleMusicGain = ctx.createGain();
                this._titleMusicGain.gain.value = 0; // will fade in
            }
            if(!this._titleMusicSrc){
                this._titleMusicSrc = ctx.createMediaElementSource(this._titleMusicEl);
                // Route title music through music -> master -> destination
                const musicOut = window._nesMusicGain || (window._nesMusicGain = ctx.createGain());
                const masterOut = window._nesMasterGain || (window._nesMasterGain = ctx.createGain());
                try {
                    musicOut.gain.value = this._audioVolumes.music;
                    masterOut.gain.value = this._effMaster();
                } catch{}
                    if(!masterOut._nesConnected){ try { masterOut.connect(ctx.destination); masterOut._nesConnected = true; } catch{} }
                try { musicOut.disconnect(); } catch{}
                try { musicOut.connect(masterOut); } catch{}
                this._titleMusicSrc.connect(this._titleMusicGain).connect(musicOut);
            }
        } catch(e){ console.warn('ensureTitleMusic failed', e); }
    },
    playTitleMusic(){
        try {
            this.ensureTitleMusic();
            const ctx = window.nesAudioCtx;
            const g = this._titleMusicGain;
            if(ctx.state==='suspended') ctx.resume();
            const el = this._titleMusicEl;
            if(el && el.paused){ el.currentTime=0; el.play().catch(()=>{}); }
            const now = ctx.currentTime;
            g.gain.cancelScheduledValues(now);
            g.gain.setValueAtTime(g.gain.value, now);
            // Fade the per-track gain to 1.0; absolute level is controlled by music bus gain
            g.gain.linearRampToValueAtTime(1.0, now + 1.0);
        } catch(e){ console.warn('playTitleMusic failed', e); }
    },
    fadeOutAndStopTitleMusic(){
        try {
            if(!this._titleMusicGain || !window.nesAudioCtx) return;
            const ctx = window.nesAudioCtx;
            const g = this._titleMusicGain;
            const el = this._titleMusicEl;
            const now = ctx.currentTime;
            g.gain.cancelScheduledValues(now);
            g.gain.setValueAtTime(g.gain.value, now);
            g.gain.linearRampToValueAtTime(0.0, now + 1.2);
            // After fade complete, pause element
            setTimeout(()=>{ try { if(el) el.pause(); } catch{} }, 1250);
        } catch(e){ console.warn('fadeOutAndStopTitleMusic failed', e); }
    },
    // Wire a DOM <audio> element's output through SFX->Master
    connectElementToSfx: function(elementId){
        try {
            this.ensureAudioContext();
            const el = document.getElementById(elementId);
            if(!el) return false;
            if(el._nesConnected) return true;
            const ctx = window.nesAudioCtx;
            const src = ctx.createMediaElementSource(el);
            const sfx = window._nesSfxGain || (window._nesSfxGain = ctx.createGain());
            const master = window._nesMasterGain || (window._nesMasterGain = ctx.createGain());
            try { sfx.gain.value = this._audioVolumes.sfx; master.gain.value = this._effMaster(); } catch{}
            try { master.disconnect(); } catch{}
            try { master.connect(ctx.destination); } catch{}
            src.connect(sfx).connect(master);
            el._nesConnected = true;
            // Fallback element volume multiplier so it also respects sfx without graph
            el.volume = Math.max(0, Math.min(1, this._audioVolumes.sfx));
            return true;
        } catch(e){ console.warn('connectElementToSfx failed', e); return false; }
    },
    playSfxElement: function(elementId){
        try { this.connectElementToSfx(elementId); const el=document.getElementById(elementId); if(el){ el.currentTime=0; el.volume=Math.max(0,Math.min(1,this._audioVolumes.sfx)); el.play().catch(()=>{}); return true; } } catch{}
        return false;
    },
    // ====== SharedArrayBuffer + AudioWorklet ring (HotPot HOTPOT-04) ======
    _awEnabled: false,
    _awFailed: false,
    _awCtrl: null, // Int32Array [read, write, capacity, dropped]
    _awBuf: null, // Float32Array ring
    _awCapacity: 0,
    _awPendingWorklet: false,
    _awFeatureFlagChecked: false,
    _awDisabled: false, // opt-out via ?disableAudioSAB=1
    _awMinLeadSamples: 2048, // attempt to keep at least this many queued (approx 46ms @44.1k)
    _awNode: null, // AudioWorkletNode for control messages
    _rbRate: 1.0, // external varispeed factor (TRB only)
    async _initAudioWorkletIfNeeded(sampleRate){
        if(this._awEnabled || this._awFailed || this._awPendingWorklet) return this._awEnabled;
        // Default ON (for TRB); allow opt-out via query (?disableAudioSAB=1)
        if(!this._awFeatureFlagChecked){
            try { this._awDisabled = await this.hasQueryFlag('disableAudioSAB'); } catch { this._awDisabled=false; }
            this._awFeatureFlagChecked = true;
        }
        if(this._awDisabled) return false;
        try {
            if(!window.crossOriginIsolated){
                console.warn('[NES] SharedArrayBuffer unavailable (missing COOP/COEP); falling back.');
                this._awFailed = true; return false;
            }
            if(!window.nesAudioCtx){
                window.nesAudioCtx = new (window.AudioContext || window.webkitAudioContext)({ sampleRate: sampleRate || 44100});
            }
            const ctx = window.nesAudioCtx;
            if(ctx.audioWorklet){
                this._awPendingWorklet = true;
                // Ring capacity: 0.25s of audio rounded to power-of-two
                const targetSamples = Math.ceil((sampleRate||44100) * 0.25);
                let cap = 1; while(cap < targetSamples) cap <<=1; // P2 for cheap wrap
                const sab = new SharedArrayBuffer(cap * 4); // Float32
                const ctrl = new SharedArrayBuffer(4*4); // 4 Int32 slots
                this._awBuf = new Float32Array(sab);
                this._awCtrl = new Int32Array(ctrl);
                this._awCapacity = cap;
                Atomics.store(this._awCtrl,0,0); // read
                Atomics.store(this._awCtrl,1,0); // write
                Atomics.store(this._awCtrl,2,cap); // capacity
                Atomics.store(this._awCtrl,3,0); // dropped
                try { await ctx.audioWorklet.addModule('lib/audio-worklet.js'); } catch(e){ console.warn('worklet addModule failed', e); throw e; }
                const node = new AudioWorkletNode(ctx, 'nes-ring-proc', { processorOptions: { sab, ctrl } });
                // Route worklet output through master gain
                const master = window._nesMasterGain || (window._nesMasterGain = ctx.createGain());
                try { master.gain.value = this._effMaster(); } catch{}
                try { master.disconnect(); } catch{}
                try { master.connect(ctx.destination); } catch{}
                node.connect(master);
                this._awNode = node;
                this._awEnabled = true;
                console.log('[NES] AudioWorklet ring enabled. Capacity', cap);
            } else {
                this._awFailed = true; return false;
            }
        } catch(e){
            console.warn('[NES] AudioWorklet init failed; fallback to buffer scheduling.', e);
            this._awFailed = true;
        } finally { this._awPendingWorklet = false; }
        return this._awEnabled;
    },
    _awWrite(samples){
        const ctrl = this._awCtrl; const buf = this._awBuf; if(!ctrl||!buf) return false;
        let r = Atomics.load(ctrl,0); let w = Atomics.load(ctrl,1); const cap = buf.length;
        for(let i=0;i<samples.length;i++){
            const nextW = (w+1) === cap ? 0 : (w+1);
            if(nextW === r){
                // Buffer full -> drop sample
                const dropped = Atomics.add(ctrl,3,1);
                break; // stop writing more to avoid spinning
            }
            buf[w] = samples[i];
            w = nextW;
        }
        Atomics.store(ctrl,1,w);
        return true;
    },
    // Public controls for TRB varispeed rubberbanding
    setRubberbandRate(rate){
        try {
            let r = Number(rate);
            if(!isFinite(r) || r<=0) r = 1.0;
            r = Math.max(0.25, Math.min(4.0, r));
            this._rbRate = r;
            if(this._awNode){ try{ this._awNode.port.postMessage({type:'rate', value:r}); } catch{} }
            return r;
        } catch{ return this._rbRate||1.0; }
    },
    setRubberbandBounds(minRel, maxRel){
        try {
            const minR = Math.max(0.5, Math.min(0.99, Number(minRel))); // sensible guards
            const maxR = Math.max(1.01, Math.min(2.0, Number(maxRel)));
            if(this._awNode){ try{ this._awNode.port.postMessage({type:'bounds', minRel:minR, maxRel:maxR}); } catch{} }
            return { minRel:minR, maxRel:maxR };
        } catch { return { minRel:0.9, maxRel:1.1 }; }
    },
    setRubberbandKp(kp){
        try { const v = Math.max(0.001, Math.min(0.5, Number(kp))); if(this._awNode){ try{ this._awNode.port.postMessage({type:'kp', value:v}); } catch{} } return v; } catch{ return 0.06; }
    },
    audioDiag(){
        const ctrl = this._awCtrl; return {
            enabled: this._awEnabled,
            failed: this._awFailed,
            capacity: this._awCapacity,
            dropped: ctrl? Atomics.load(ctrl,3):0,
            read: ctrl? Atomics.load(ctrl,0):0,
            write: ctrl? Atomics.load(ctrl,1):0
        };
    },
    // Unified presentFrame: canvas draw + optional audio buffer write
    // Policy: TRB uses modern rubberbanding pipeline (AudioWorklet ring if available; otherwise chunked+rate trim).
    //         FMC/CLR use legacy classic scheduling.
    presentFrame: async function(canvasId, framebuffer, audioBuffer, sampleRate, w, h, aw){
        try {
            const clk = this._activeClockId || '';
            const useWorklet = (clk === 'TRB');
            // Attempt worklet init (once) when TRB audio arrives
            if(useWorklet && audioBuffer && audioBuffer.length){
                await this._initAudioWorkletIfNeeded(sampleRate);
            }
            if(audioBuffer && audioBuffer.length){
                if(clk === 'TRB'){
                    if(this._awEnabled){
                        // TRB -> ring buffer with variable-rate read rubberbanding
                        this._awWrite(audioBuffer);
                    } else {
                        // TRB fallback -> modern chunked scheduler with varispeed applied via playbackRate
                        // Apply the external rate as a baseline; playAudio also trims for lead.
                        if(typeof window._nesRbRate !== 'number') window._nesRbRate = this._rbRate || 1.0;
                        window._nesRbRate = this._rbRate || 1.0;
                        this.playAudio(audioBuffer, sampleRate||44100);
                    }
                } else {
                    // FMC/CLR -> classic legacy scheduling (pre-rubberband)
                    this.playAudioClassic(audioBuffer, sampleRate||44100);
                }
            }
            if(framebuffer){ this.drawFrame(canvasId, framebuffer, w, h, aw); }
        } catch(e){ console.warn('presentFrame failed', e); }
    },

    _ensureCanvasCache(canvasId) {
        const c = document.getElementById(canvasId);
        if (!c) { console.error(`Canvas with id '${canvasId}' not found`); return null; }
        let cache = this._cache[canvasId];
        if (!cache) {
            const off = document.createElement('canvas');
            off.width = 256; off.height = 240;
            const offCtx = off.getContext('2d');
            const imageData = offCtx.createImageData(256, 240);
            cache = { canvas: c, off, offCtx, imageData, ctx: null, w: 256, h: 240 };
            this._cache[canvasId] = cache;
        }
        return cache;
    },

    // BrokenNes 2: the picture's size (w x h) and the width it is shown at (aw: a 512-wide SNES hi-res frame shows at
    // 256). NES callers pass nothing and get 256x240, as before.
    _setFrameSize: function (canvasId, cache, W, H, AW) {
        if (cache.w === W && cache.h === H && cache.aw === AW) return;
        cache.w = W; cache.h = H; cache.aw = AW;
        cache.off.width = W; cache.off.height = H;
        cache.imageData = cache.offCtx.createImageData(W, H);
        cache._cleared = false;
        const c = cache.canvas;
        c.width = AW * 2; c.height = H * 2;
        this._frameAW = AW; this._frameH = H;
        // Config > Display (Force Native Aspect Ratio / Force Pixel Perfect) decides the shown shape: liteMenu.applyDisplay, as the desktop's CalculateDestinationRect
        if (window.liteMenu && window.liteMenu.applyDisplay) { try { window.liteMenu.applyDisplay(); } catch {} }
        else {
            try { c.style.aspectRatio = AW + ' / ' + H; } catch {}
            try {
                const rs = document.documentElement.style;
                rs.setProperty('--screen-aspect', AW + ' / ' + H);
                rs.setProperty('--screen-ratio', String(AW / H));
            } catch {}
        }
        if (this._glObjects) {
            this._glObjects.initialized = false;
            if (this._gl && this._glObjects.prevFrameTexture) { try { this._gl.deleteTexture(this._glObjects.prevFrameTexture); } catch {} }
            this._glObjects.prevFrameTexture = null;
        }
        this._vpW = -1; this._vpH = -1;
        this._frameW = W; this._frameH = H;
    },

    drawFrame: function (canvasId, framebuffer, w, h, aw) {
        // Initialize fallback 2D cache (always keeps imageData for 2D blit)
        const cache = this._ensureCanvasCache(canvasId);
        if (!cache) return;
        const W = w || 256, H = h || 240;
        this._setFrameSize(canvasId, cache, W, H, aw || W);
        const { offCtx, off, imageData, canvas } = cache;

        // Initialize WebGL once; if unavailable we permanently fall back to 2D
        const webglAvailable = this._initWebGL(canvas);
        if (!webglAvailable) {
            // 2D path: mutate ImageData then blit (kept intact for non-WebGL contexts)
            if (framebuffer && framebuffer.length >= W * H * 4) {
                try { imageData.data.set(framebuffer); } catch {}
            } else if (!cache._cleared) {
                for (let i = 0; i < imageData.data.length; i += 4) {
                    imageData.data[i] = 0; imageData.data[i+1]=0; imageData.data[i+2]=0; imageData.data[i+3]=255;
                }
                cache._cleared = true;
            }
            if (!cache.ctx) cache.ctx = canvas.getContext('2d');
            const ctx = cache.ctx;
            offCtx.putImageData(imageData, 0, 0);
            ctx.imageSmoothingEnabled = false;
            ctx.clearRect(0,0,canvas.width,canvas.height);
            ctx.drawImage(off,0,0,canvas.width,canvas.height);
            return;
        }

        const gl = this._gl;
        const glRes = this._glObjects;
        const isMSH = this._activeShaderKey === 'MSH';

        // --- Previous frame texture setup (only for MSH shader) ---
        if (isMSH && !glRes.prevFrameTexture) {
            // Create previous frame texture and FBO
            glRes.prevFrameTexture = gl.createTexture();
            gl.bindTexture(gl.TEXTURE_2D, glRes.prevFrameTexture);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
            gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, W, H, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
            if (!glRes.prevFrameFBO) glRes.prevFrameFBO = gl.createFramebuffer();
        }

        // Upload/refresh main NES texture (direct from framebuffer; no ImageData copy)
        gl.bindTexture(gl.TEXTURE_2D, glRes.texture);
        // Coerce to Uint8Array view if needed
        let src = framebuffer;
        if (src && !(src instanceof Uint8Array)) {
            try {
                if (ArrayBuffer.isView(src)) {
                    // pass-through (avoid allocate)
                } else if (Array.isArray(src)) {
                    // reuse a scratch buffer to avoid per-frame allocation
                    const need = W*H*4;
                    if (!this._fbScratch || this._fbScratch.length !== need) this._fbScratch = new Uint8Array(need);
                    this._fbScratch.set(src);
                    src = this._fbScratch;
                }
            } catch {}
        }
        // Guard: if we still don't have a valid source, skip upload (keeps prior frame)
        if (src && src.length >= W*H*4) {
            if (!glRes.initialized) {
                gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
                if (this._perfMarksEnabled) { try { performance.mark('glUploadInit-start'); } catch {} }
                gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, W, H, 0, gl.RGBA, gl.UNSIGNED_BYTE, src);
                if (this._perfMarksEnabled) { try { performance.mark('glUploadInit-end'); performance.measure('glUploadInit', 'glUploadInit-start', 'glUploadInit-end'); } catch {} }
                glRes.initialized = true;
            } else {
                if (this._perfMarksEnabled) { try { performance.mark('glUploadSub-start'); } catch {} }
                gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, W, H, gl.RGBA, gl.UNSIGNED_BYTE, src);
                if (this._perfMarksEnabled) { try { performance.mark('glUploadSub-end'); performance.measure('glUploadSub', 'glUploadSub-start', 'glUploadSub-end'); } catch {} }
            }
        }
        if (this._vpW !== canvas.width || this._vpH !== canvas.height) {
            gl.viewport(0,0,canvas.width,canvas.height);
            this._vpW = canvas.width; this._vpH = canvas.height;
        }
        // Ensure all registered shaders compiled once WebGL is available
        if(Object.keys(this._shaderPrograms).length === 0){
            this._buildAllShaderPrograms();
        }
        const progInfo = this._shaderPrograms[this._activeShaderKey] || this._shaderPrograms['PX'];
        const program = progInfo ? progInfo.program : glRes.basicProgram;
        gl.useProgram(program);
        const bindVAO = this._vaoExt ? this._vaoExt.bindVertexArrayOES?.bind(this._vaoExt) : (this._gl.bindVertexArray ? this._gl.bindVertexArray.bind(this._gl) : null);
        if (bindVAO) {
            if (progInfo && progInfo.vao) { bindVAO(progInfo.vao); }
            else if (glRes.basicVao) { bindVAO(glRes.basicVao); }
        } else {
            gl.bindBuffer(gl.ARRAY_BUFFER, glRes.vbo);
            const aPos = progInfo ? progInfo.aPos : glRes.aPosBasic;
            const aTex = progInfo ? progInfo.aTex : glRes.aTexBasic;
            if (aPos>=0){ gl.enableVertexAttribArray(aPos); gl.vertexAttribPointer(aPos, 2, gl.FLOAT, false, 16, 0); }
            if (aTex>=0){ gl.enableVertexAttribArray(aTex); gl.vertexAttribPointer(aTex, 2, gl.FLOAT, false, 16, 8); }
        }

        // --- Bind uniforms ---
        if (progInfo) {
            if (progInfo.uTime) gl.uniform1f(progInfo.uTime, performance.now()/1000.0);
            if (progInfo.uTexSize) gl.uniform2f(progInfo.uTexSize, W, H);
            if (progInfo.uStrength) gl.uniform1f(progInfo.uStrength, this._rfStrength);
            if (progInfo.options && typeof progInfo.options.onBind === 'function') {
                try { progInfo.options.onBind(gl, progInfo, this); } catch(e){ /* ignore */ }
            }
        }

        // --- Bind previous frame texture for MSH shader ---
        if (isMSH && progInfo) {
            // uPrevTex is always texture unit 1
            // Cache uPrevTex location per program (stored on progInfo when built)
            const uPrevTexLoc = progInfo.uPrevTex || gl.getUniformLocation(program, 'uPrevTex');
            if (uPrevTexLoc && glRes.prevFrameTexture) {
                gl.activeTexture(gl.TEXTURE1);
                gl.bindTexture(gl.TEXTURE_2D, glRes.prevFrameTexture);
                gl.uniform1i(uPrevTexLoc, 1);
                gl.activeTexture(gl.TEXTURE0); // restore default
            }
        }

        // --- Draw to screen ---
        gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);

        // --- After drawing, update previous frame texture (only for MSH) ---
        if (isMSH && glRes.prevFrameFBO && glRes.prevFrameTexture) {
            gl.bindFramebuffer(gl.FRAMEBUFFER, glRes.prevFrameFBO);
            gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, glRes.prevFrameTexture, 0);
            // Copy the current NES texture to prevFrameTexture
            gl.bindTexture(gl.TEXTURE_2D, glRes.texture);
            gl.viewport(0,0,W,H);
            // Use a simple passthrough shader to blit
            const pxInfo = this._shaderPrograms['PX'];
            const pxProg = pxInfo?.program || glRes.basicProgram;
            gl.useProgram(pxProg);
            if (pxInfo && pxInfo.vao) {
                const bindVAO = this._vaoExt ? this._vaoExt.bindVertexArrayOES.bind(this._vaoExt) : (this._gl.bindVertexArray ? this._gl.bindVertexArray.bind(this._gl) : null);
                if (bindVAO) { bindVAO(pxInfo.vao); }
            } else if (glRes.basicVao) {
                const bindVAO = this._vaoExt ? this._vaoExt.bindVertexArrayOES.bind(this._vaoExt) : (this._gl.bindVertexArray ? this._gl.bindVertexArray.bind(this._gl) : null);
                if (bindVAO) { bindVAO(glRes.basicVao); }
            } else {
                gl.bindBuffer(gl.ARRAY_BUFFER, glRes.vbo);
                const aPos2 = pxInfo?.aPos || glRes.aPosBasic;
                const aTex2 = pxInfo?.aTex || glRes.aTexBasic;
                if (aPos2>=0){ gl.enableVertexAttribArray(aPos2); gl.vertexAttribPointer(aPos2, 2, gl.FLOAT, false, 16, 0); }
                if (aTex2>=0){ gl.enableVertexAttribArray(aTex2); gl.vertexAttribPointer(aTex2, 2, gl.FLOAT, false, 16, 8); }
            }
            gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
            gl.bindFramebuffer(gl.FRAMEBUFFER, null);
            if (this._vpW !== canvas.width || this._vpH !== canvas.height) {
                gl.viewport(0,0,canvas.width,canvas.height);
                this._vpW = canvas.width; this._vpH = canvas.height;
            }
        }
    },
    // Zero-copy framebuffer support removed (HOTPOT-05 rollback). Using legacy marshalled framebuffer path only.
    // Retained generic query flag helper (used by other feature gates like Audio SAB)
    hasQueryFlag: function(flag){
        try { const u=new URL(window.location.href); const v=u.searchParams.get(flag); return v==="1"||v==="true"||v==="yes"; } catch { return false; }
    },
    enablePerfMarks(on){ this._perfMarksEnabled = !!on; return this._perfMarksEnabled; },
    setFrameSkipOptions(opts){
        // opts: boolean | { enabled?:bool, maxSkips?:number, targetFps?:number }
        if (typeof opts === 'boolean') { this._frameSkipEnabled = opts; }
        else if (opts && typeof opts === 'object'){
            if ('enabled' in opts) this._frameSkipEnabled = !!opts.enabled;
            if (typeof opts.maxSkips === 'number') this._maxFrameSkips = Math.max(0, Math.min(3, Math.floor(opts.maxSkips)));
            if (typeof opts.targetFps === 'number' && opts.targetFps > 0) this._targetFps = Math.max(30, Math.min(120, Math.floor(opts.targetFps)));
        }
        return { enabled:this._frameSkipEnabled, maxSkips:this._maxFrameSkips, targetFps:this._targetFps };
    },
    getFrameSkipOptions(){ return { enabled:this._frameSkipEnabled, maxSkips:this._maxFrameSkips, targetFps:this._targetFps }; },
    // (toggleShader kept above for backwards compat via new implementation)

    setRfStrength: function (strength) {
        const s = Math.max(0.2, Math.min(strength, 3.0));
        this._rfStrength = s;
        if (this._glObjects && this._gl) {
            this._gl.useProgram(this._glObjects.program);
            if (this._glObjects.uStrength) this._gl.uniform1f(this._glObjects.uStrength, s);
        }
        return s;
    },

    _initWebGL: function (canvas) {
        // If already initialized for this canvas (programs created) just return
        if (this._gl && this._gl.canvas === canvas && this._glObjects && this._glObjects.basicProgram) return true;
        try {
            const gl = canvas.getContext('webgl', { premultipliedAlpha:false }) || canvas.getContext('experimental-webgl');
            if (!gl) return false;
            this._gl = gl;
            // VAO support detection (WebGL2 or OES extension)
            try {
                if (gl.createVertexArray) { this._hasVAO = true; this._vaoExt = null; }
                else {
                    this._vaoExt = gl.getExtension('OES_vertex_array_object') || null;
                    this._hasVAO = !!this._vaoExt;
                    if (this._hasVAO) { console.log('[NES] OES_vertex_array_object enabled'); }
                }
            } catch { this._hasVAO = false; this._vaoExt = null; }
            // Try enabling standard derivatives for shaders that use dFdx/dFdy (WebGL1)
            try {
                this._oesDerivatives = gl.getExtension('OES_standard_derivatives') || null;
                if (this._oesDerivatives) { console.log('[NES] OES_standard_derivatives enabled'); }
            } catch { this._oesDerivatives = null; }
            // Ensure built-in shaders registered before compile
            this._registerBuiltInShaders();
            const vs=this._compile(gl, gl.VERTEX_SHADER, this._sharedVertexSource);
            if(!vs){ console.warn('Vertex shader failed to compile'); return false; }
            // We'll lazily compile fragment shaders later, but need a basic program for fallback
            const basicFrag = `precision mediump float;varying vec2 vTex;uniform sampler2D uTex;void main(){vec2 uv=vec2(vTex.x,1.0-vTex.y);gl_FragColor=texture2D(uTex,uv);}`;
            const fsBasic=this._compile(gl, gl.FRAGMENT_SHADER, basicFrag);
            const basicProgram=gl.createProgram();
            gl.attachShader(basicProgram,vs);gl.attachShader(basicProgram,fsBasic);gl.linkProgram(basicProgram);
            if(!gl.getProgramParameter(basicProgram,gl.LINK_STATUS)){console.warn('Basic shader link fail',gl.getProgramInfoLog(basicProgram));return false;}
            const vbo=gl.createBuffer();
            gl.bindBuffer(gl.ARRAY_BUFFER,vbo);
            // x,y,u,v for 4 vertices (triangle strip)
            const data=new Float32Array([
                -1,-1, 0,0,
                 1,-1, 1,0,
                -1, 1, 0,1,
                 1, 1, 1,1
            ]);
            gl.bufferData(gl.ARRAY_BUFFER,data,gl.STATIC_DRAW);
            const tex=gl.createTexture();
            gl.bindTexture(gl.TEXTURE_2D,tex);
            gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.NEAREST);
            gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.NEAREST);
            gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);
            const aPosBasic=gl.getAttribLocation(basicProgram,'aPos');
            const aTexBasic=gl.getAttribLocation(basicProgram,'aTex');
            let basicVao=null;
            if (this._hasVAO) {
                const createVAO = this._vaoExt ? this._vaoExt.createVertexArrayOES.bind(this._vaoExt) : gl.createVertexArray.bind(gl);
                const bindVAO = this._vaoExt ? this._vaoExt.bindVertexArrayOES.bind(this._vaoExt) : gl.bindVertexArray.bind(gl);
                basicVao = createVAO();
                bindVAO(basicVao);
                gl.bindBuffer(gl.ARRAY_BUFFER,vbo);
                if (aPosBasic>=0){ gl.enableVertexAttribArray(aPosBasic); gl.vertexAttribPointer(aPosBasic, 2, gl.FLOAT, false, 16, 0); }
                if (aTexBasic>=0){ gl.enableVertexAttribArray(aTexBasic); gl.vertexAttribPointer(aTexBasic, 2, gl.FLOAT, false, 16, 8); }
                bindVAO(null);
            }
            this._glObjects={
                basicProgram:basicProgram,
                vbo:vbo,
                texture:tex,
                aPosBasic,
                aTexBasic,
                basicVao,
                initialized:false
            };
            // Build all shader programs now (could defer until first use)
            this._buildAllShaderPrograms(vs);
            if(!this._basicLogged){ console.log('[NES] Shader system initialized'); this._basicLogged=true; }
            return true;
        } catch(e) {
            console.warn('WebGL init failed, falling back to 2D', e);
            this._gl=null; this._glObjects=null; return false;
        }
    },

    _registerBuiltInShaders(){
        if(Object.keys(this._shaderRegistry).length>0) return; // already registered via C# bridge
        // Always ensure a safe passthrough exists.
        this.registerShader('PX', 'PX', `precision mediump float;varying vec2 vTex;uniform sampler2D uTex;void main(){vec2 uv=vec2(vTex.x,1.0-vTex.y);gl_FragColor=texture2D(uTex,uv);}`);
    },

    _buildAllShaderPrograms(vs){
        if(!this._gl) return;
        const gl=this._gl;
        if(!vs){ vs=this._compile(gl, gl.VERTEX_SHADER, this._sharedVertexSource); if(!vs) return; }
        for(const key of Object.keys(this._shaderRegistry)){
            if(this._shaderPrograms[key]) continue; // already built
            let fragSrc = this._shaderRegistry[key].fragment;
            // Inject a tiny prelude: enable extension and define HAS_DERIVATIVES when supported.
            // Guard the define to avoid redefinition warnings if the shader sets it.
            const hasDerivatives = !!this._oesDerivatives;
            const prelude = hasDerivatives
                ? `#extension GL_OES_standard_derivatives : enable\n#ifndef HAS_DERIVATIVES\n#define HAS_DERIVATIVES 1\n#endif\n`
                : `#ifndef HAS_DERIVATIVES\n#define HAS_DERIVATIVES 0\n#endif\n`;
            fragSrc = prelude + fragSrc;
            const fs = this._compile(gl, gl.FRAGMENT_SHADER, fragSrc);
            if(!fs){ console.warn('Fragment compile failed for', key); continue; }
            const prog = gl.createProgram();
            gl.attachShader(prog, vs); gl.attachShader(prog, fs); gl.linkProgram(prog);
            if(!gl.getProgramParameter(prog, gl.LINK_STATUS)){
                console.warn('Shader link fail', key, gl.getProgramInfoLog(prog));
                continue;
            }
            const info={
                key,
                program:prog,
                aPos:gl.getAttribLocation(prog,'aPos'),
                aTex:gl.getAttribLocation(prog,'aTex'),
                uTime:gl.getUniformLocation(prog,'uTime'),
                uTexSize:gl.getUniformLocation(prog,'uTexSize'),
                uStrength:gl.getUniformLocation(prog,'uStrength'),
                uPrevTex:gl.getUniformLocation(prog,'uPrevTex'),
                options:this._shaderRegistry[key].options||{}
            };
            gl.useProgram(prog);
            const uTexLoc = gl.getUniformLocation(prog,'uTex'); if(uTexLoc) gl.uniform1i(uTexLoc,0);
            if(info.uStrength) gl.uniform1f(info.uStrength, this._rfStrength);
            // Build VAO for this program if supported
            if (this._hasVAO) {
                const createVAO = this._vaoExt ? this._vaoExt.createVertexArrayOES.bind(this._vaoExt) : gl.createVertexArray.bind(gl);
                const bindVAO = this._vaoExt ? this._vaoExt.bindVertexArrayOES.bind(this._vaoExt) : gl.bindVertexArray.bind(gl);
                info.vao = createVAO();
                bindVAO(info.vao);
                gl.bindBuffer(gl.ARRAY_BUFFER, this._glObjects.vbo);
                if (info.aPos>=0){ gl.enableVertexAttribArray(info.aPos); gl.vertexAttribPointer(info.aPos, 2, gl.FLOAT, false, 16, 0); }
                if (info.aTex>=0){ gl.enableVertexAttribArray(info.aTex); gl.vertexAttribPointer(info.aTex, 2, gl.FLOAT, false, 16, 8); }
                bindVAO(null);
            }
            this._shaderPrograms[key]=info;
            if(!this._rfLogged && key==='RF'){ console.log('[NES] RF composite shader active'); this._rfLogged=true; }
        }
        // Ensure active key valid
        if(!this._shaderPrograms[this._activeShaderKey]){
            const keys=Object.keys(this._shaderPrograms); if(keys.length>0) this._activeShaderKey=keys[0];
        }
    },

    _compile: function(gl,type,src){
        const s=gl.createShader(type);
        gl.shaderSource(s,src);
        gl.compileShader(s);
        if(!gl.getShaderParameter(s,gl.COMPILE_STATUS)){
            console.warn('Shader compile error', gl.getShaderInfoLog(s));
            return null;
        }
        return s;
    },

    startEmulationLoop: function (dotNetRef) {
        // Always set the latest .NET ref
        this._dotNetRef = dotNetRef;
        // Invalidate any in-flight steps from previous loop and cancel pending rAF
        this._loopToken = (this._loopToken + 1) | 0;
        if (this._rafId != null) {
            try { cancelAnimationFrame(this._rafId); } catch {}
            this._rafId = null;
        }
        // (Re)start loop with fresh timing state
        this._loopActive = true;
        this._lastRafTs = 0;
        this._skipsThisBurst = 0;
        this._frameAccumMs = 0;
        const token = this._loopToken;
        if (this.fastLoopWanted()) this._armFastLoop(dotNetRef, token);
        const step = async (ts) => {
            // Abort if loop stopped or a newer loop superseded this one
            if (!this._loopActive || token !== this._loopToken) return;
            const targetMs = 1000 / ((this._targetFps || 60) * (this._speedMul || 1));   // _speedMul: Config > Emulation Speed (lib/liteMenu.js)
            const now = ts || performance.now();
            const dt = this._lastRafTs ? (now - this._lastRafTs) : targetMs;
            this._lastRafTs = now;

            // Pace emulation to _targetFps regardless of display refresh rate. rAF fires at
            // the display's own rate (90/120/144Hz on plenty of Android tablets), and without
            // this gate every callback ran a full emulated frame - harmless at 60Hz, but on a
            // faster display (or once a device is finally fast enough to keep up every tick)
            // the game ran proportionally too fast and audio desynced from being produced
            // faster than real time. Accumulate elapsed time and only emulate once a full
            // frame interval has passed; cap the accumulator so a long stall (backgrounded
            // tab, debugger pause) can't trigger a burst of catch-up frames on return. Ported
            // from the identical, already-verified fix in Web/wwwroot/lib/nesInterop.js
            // (commit 895ff3b) - WebLite keeps its own separate copy of this file and never
            // got it.
            this._frameAccumMs = Math.min(this._frameAccumMs + dt, targetMs * 4);
            if (this._frameAccumMs < targetMs) {
                this._rafId = requestAnimationFrame(step);
                return;
            }
            this._frameAccumMs -= targetMs;
            const behind = this._frameAccumMs > targetMs * 0.5;

            if (this._dotNetRef && this._fast && this._fast.ready && this._fast.token === token) {
                // the fast loop (Emulator.FastLoop.cs): one synchronous wasm call, picture and sound read in place from the heap
                try { this._fastStep(behind); } catch (e) { console.warn('[fast loop] off:', e); this._fast = null; }
            } else if (this._dotNetRef) {
                try {
                    // Single-crossing per frame: get payload from .NET and present locally
                    const r = await this._dotNetRef.invokeMethodAsync('FrameTick');
                    if (r && (token === this._loopToken) && this._loopActive) {
                        const fb = r.fb || r.Framebuffer;
                        let audio = r.audio || r.Audio;
                        // BrokenNes 2 console sessions send the samples as raw float32 bytes (the interop's binary path); view them in place when aligned
                        if (!audio && r.pcm && r.pcm.byteLength >= 4) {
                            const u8 = r.pcm, n4 = u8.byteLength >> 2;
                            audio = (u8.byteOffset & 3) === 0 ? new Float32Array(u8.buffer, u8.byteOffset, n4) : new Float32Array(u8.buffer.slice(u8.byteOffset, u8.byteOffset + (n4 << 2)));
                        }
                        const sr = r.sr || r.SampleRate || 44100;
                        const haveAudio = !!(audio && audio.length);
                        const canSkip = this._frameSkipEnabled && behind && (this._skipsThisBurst < this._maxFrameSkips);
                        // If behind and skipping allowed, suppress video present this tick but still feed audio
                        const fbToPresent = canSkip ? null : fb;
                        if (fbToPresent || haveAudio) {
                            // Fire-and-forget to avoid chaining microtasks on the RAF critical path
                            this.presentFrame('nes-canvas', fbToPresent, audio, sr, r.w, r.h, r.aw);
                        }
                        // Track skip burst window
                        if (canSkip) { this._skipsThisBurst++; } else { this._skipsThisBurst = 0; }
                    }
                } catch {}
            }
            // Schedule next only if still current
            if (!this._loopActive || token !== this._loopToken) return;
            this._rafId = requestAnimationFrame(step);
        };
        this._rafId = requestAnimationFrame(step);
    },

    // ---- the fast loop switch (2026-12-20, lane lite-lowpower): ?loop=fast or localStorage bn_fastLoop=1 (setFastLoop) ----
    _fast: null,
    fastLoopWanted: function () {
        try {
            const q = new URLSearchParams(location.search).get('loop');
            if (q === 'fast') return true; if (q === 'classic') return false;
            return localStorage.getItem('bn_fastLoop') === '1';
        } catch { return false; }
    },
    setFastLoop: function (on) { try { localStorage.setItem('bn_fastLoop', on ? '1' : '0'); } catch {} return on ? 1 : 0; },
    _armFastLoop: async function (dotNetRef, token) {
        try {
            const rt = (globalThis.Blazor && Blazor.runtime) || (globalThis.getDotnetRuntime && await globalThis.getDotnetRuntime(0));
            if (!rt || !rt.getAssemblyExports) throw new Error('no dotnet runtime API');
            const ex = await rt.getAssemblyExports('BrokenNesLite.dll');
            const L = ex.BrokenNes.LiteFastLoop;
            await dotNetRef.invokeMethodAsync('ArmFastLoop');
            if (token !== this._loopToken) return;
            this._fast = { ready: true, token, tick: L.Tick, info: L.Info, rt, skips: 0 };
            console.log('[NES] fast frame loop on');
        } catch (e) { console.warn('[fast loop] unavailable, classic loop kept:', e); this._fast = null; }
    },
    _fastStep: function (behind) {
        const f = this._fast;
        const flags = f.tick();
        if (flags <= 0) return;
        const heap = f.rt.localHeapViewU8();
        let audio = null, sr = 0;
        if (flags & 2) {
            const p = f.info(4), n = f.info(5); sr = f.info(6) || 44100;
            audio = new Float32Array(heap.buffer, p, n).slice();   // small (one frame), copied: playback keeps it past the next tick
        }
        const canSkip = this._frameSkipEnabled && behind && (f.skips < this._maxFrameSkips);
        if (audio) this.presentFrame('nes-canvas', null, audio, sr);
        if ((flags & 1) && !canSkip) {
            const w = f.info(1), h = f.info(2), aw = f.info(3);
            this.drawFrame('nes-canvas', new Uint8Array(heap.buffer, f.info(0), w * h * 4), w, h, aw);   // drawn now, while the view is valid
        }
        if (canSkip) f.skips++; else f.skips = 0;
    },

    stopEmulationLoop: function () {
        // Flip flag first so any in-flight step sees false
        this._loopActive = false;
        // Invalidate current loop so any in-flight step won't reschedule
        this._loopToken = (this._loopToken + 1) | 0;
        // Cancel pending animation frame if any
        if (this._rafId != null) {
            try { cancelAnimationFrame(this._rafId); } catch {}
            this._rafId = null;
        }
        // Clear reference to avoid stray calls on stale refs
        this._dotNetRef = null;
    },

    // D-pad protection: the ONE way the human input sources (keyboard, gamepad, touch controller) hand the pad to the emulator. The raw state stays in
    // window.nesInputState / nesInputStateP2 (so letting go of Right gives Left back); what is sent is a protected copy (dpadGuard.js) unless the player
    // switched the protection off (Input settings: "Allow opposite d-pad directions", cfg.allowOppositeDpad). `method` is the C# entry the caller always used.
    _allowOpposite: false,
    _sendPad: function (method, player, state) {
        const ref = this._mainRef; if (!ref) return;
        const out = window.dpadGuard ? window.dpadGuard.resolve(state, this._allowOpposite === true) : state;
        try {
            if (method === 'UpdateInputForPlayer') ref.invokeMethodAsync('UpdateInputForPlayer', player, out);
            else ref.invokeMethodAsync('UpdateInput', out);
        } catch (error) { console.error('Error invoking ' + method + ':', error); }
    },

    // The WideMess pointer port (docs/projects/widemess-spec.md section 10): the canvas's pointer events mapped to the frame's pixels (the canvas box, with
    // object-fit: contain's letterbox when the box is not the picture's shape); outside the picture = not present. No cursor is drawn: the system's shows
    // on a PC, nothing on touch. A touch is the left button; when the finger lifts the pointer is no longer present (a tap = hover + click).
    _ptrHooked: false, _ptrLast: '',
    _hookPointer: function () {
        if (this._ptrHooked) return;
        this._ptrHooked = true;
        const self = this;
        const send = (x, y, flags) => {
            const key = x + ',' + y + ',' + flags;
            if (key === self._ptrLast) return;
            self._ptrLast = key;
            const ref = self._mainRef; if (!ref) return;
            try { ref.invokeMethodAsync('UpdatePointer', x, y, flags); } catch { }
        };
        const map = (e, down) => {
            const c = e.target;
            const cache = self._cache && self._cache['nes-canvas'];
            if (!cache || !c || !c.getBoundingClientRect) return null;
            const r = c.getBoundingClientRect();
            const ar = (c.width || 1) / (c.height || 1);
            let w = r.width, h = r.height, ox = 0, oy = 0;
            if (w / h > ar) { w = h * ar; ox = (r.width - w) / 2; } else { h = w / ar; oy = (r.height - h) / 2; }
            const fx = (e.clientX - r.left - ox) / w * cache.w, fy = (e.clientY - r.top - oy) / h * cache.h;
            const inside = fx >= 0 && fy >= 0 && fx < cache.w && fy < cache.h;
            const dev = e.pointerType === 'touch' ? 1 : e.pointerType === 'pen' ? 2 : 0;
            const b = e.buttons | 0;
            const left = inside && (down !== undefined ? down : (b & 1) !== 0), right = inside && (b & 2) !== 0;
            return { x: Math.max(0, Math.min(cache.w - 1, Math.floor(fx))), y: Math.max(0, Math.min(cache.h - 1, Math.floor(fy))), flags: (inside ? 1 : 0) | (left ? 2 : 0) | (right ? 4 : 0) | (dev << 4), dev, wide: cache.w === 400 };
        };
        const on = (type, fn) => document.addEventListener(type, (e) => { if (e.target && e.target.id === 'nes-canvas') fn(e); }, { passive: false, capture: true });
        on('pointermove', (e) => { const p = map(e); if (p) send(p.x, p.y, p.flags); });
        on('pointerdown', (e) => {
            const p = map(e, e.button === 0 ? true : undefined); if (!p) return;
            if (p.wide && p.dev === 1) { try { e.preventDefault(); } catch { } }   // a WideMess picture: the finger is the game's, not the page's scroll
            send(p.x, p.y, p.flags);
        });
        on('pointerup', (e) => {
            const p = map(e, e.button === 0 ? false : undefined); if (!p) return;
            send(p.x, p.y, p.flags);
            if (p.dev === 1) setTimeout(() => send(p.x, p.y, p.flags & ~7), 34);   // the finger lifted: two frames later nothing points (the game saw the release first)
        });
        const away = (e) => { const p = map(e, false); if (p) send(p.x, p.y, (p.flags & ~7)); };
        on('pointerleave', away); on('pointercancel', away);
    },

    registerInput: function (dotNetRef) {
        if (!dotNetRef) {
            console.error('dotNetRef is null');
            return;
        }
        this._mainRef = dotNetRef;
        try { this._hookPointer(); } catch (e) { console.error('pointer port hook', e); }
        // Ensure canvas focusability and focused-state hooks for key handling
        try {
            this._ensureEmuFocusHooks && this._ensureEmuFocusHooks();
        } catch {}
        // Legacy single-player state (P1)
        window.nesInputState = new Array(12).fill(false);
        // New P2 state
        window.nesInputStateP2 = new Array(12).fill(false);
        
        const updateInput = (changed) => {
            if (changed) this._sendPad('UpdateInput', 1, window.nesInputState);
        };

    // If configureInput not used, fall back to legacy fixed keyboard mapping for P1
    if(!window._nesInputCfg){
    const legacyDown = function (e) {
            const active = document.activeElement;
            if (active && (active.tagName === 'INPUT' || active.tagName === 'TEXTAREA' || active.isContentEditable)) {
                // Allow regular typing when focusing an input field (e.g., ROM search)
                return;
            }
            // Index order must match NesEmulator.Input.SetInput: 0:A,1:B,2:Select,3:Start,
            // 4:Up,5:Down,6:Left,7:Right (real hardware shift-register order).
            let changed = false;
            switch (e.code) {
                case 'ArrowUp':
                    e.preventDefault();
                    window.nesInputState[4] = true;
                    changed = true;
                    break;
                case 'ArrowDown':
                    e.preventDefault();
                    window.nesInputState[5] = true;
                    changed = true;
                    break;
                case 'ArrowLeft':
                    e.preventDefault();
                    window.nesInputState[6] = true;
                    changed = true;
                    break;
                case 'ArrowRight':
                    e.preventDefault();
                    window.nesInputState[7] = true;
                    changed = true;
                    break;
                case 'KeyZ':
                    e.preventDefault();
                    window.nesInputState[1] = true;
                    changed = true;
                    break; // B
                case 'KeyX':
                    e.preventDefault();
                    window.nesInputState[0] = true;
                    changed = true;
                    break; // A
                case 'Space':
                    e.preventDefault();
                    window.nesInputState[2] = true;
                    changed = true;
                    break; // Select
                case 'Enter':
                    e.preventDefault();
                    window.nesInputState[3] = true;
                    changed = true;
                    break; // Start
            }
            updateInput(changed);
    };

    const legacyUp = function (e) {
            const active = document.activeElement;
            if (active && (active.tagName === 'INPUT' || active.tagName === 'TEXTAREA' || active.isContentEditable)) {
                return;
            }
            let changed = false;
            switch (e.code) {
                case 'ArrowUp':
                    window.nesInputState[4] = false;
                    changed = true;
                    break;
                case 'ArrowDown':
                    window.nesInputState[5] = false;
                    changed = true;
                    break;
                case 'ArrowLeft':
                    window.nesInputState[6] = false;
                    changed = true;
                    break;
                case 'ArrowRight':
                    window.nesInputState[7] = false;
                    changed = true;
                    break;
                case 'KeyZ':
                    window.nesInputState[1] = false;
                    changed = true;
                    break;
                case 'KeyX':
                    window.nesInputState[0] = false;
                    changed = true;
                    break;
                case 'Space':
                    window.nesInputState[2] = false;
                    changed = true;
                    break;
                case 'Enter':
                    window.nesInputState[3] = false;
                    changed = true;
                    break;
            }
            updateInput(changed);
    };
    document.addEventListener('keydown', legacyDown);
    document.addEventListener('keyup', legacyUp);
    this._legacyKeyDown = legacyDown; this._legacyKeyUp = legacyUp;
        }
    },

    // BrokenNes 2: a console session paces the page's frame loop at its own frame rate (a PAL Master System or Genesis game is 50 a second, not 60); 0 puts the NES's 60 back.
    setSessionFps: function(fps){
        this._targetFps = (typeof fps === 'number' && fps >= 20 && fps <= 120) ? fps : 60;
        return this._targetFps;
    },

    // BrokenNes 2: the touch controller's layout follows the running console ("nes", "snes", "gb", "gbc").
    setTouchLayout: function(consoleKey){
        this._touchLayout = consoleKey || 'nes';
        try { const tc = document.getElementById('touch-controller'); if (tc) tc.setAttribute('data-layout', this._touchLayout); } catch {}
        if (this._touchLayout !== 'x86') { try { if (document.querySelector('#touch-controller .x86-kbd')) this.toggleX86Keyboard(false); } catch {} }
    },

    // Configure input mapping for players and enable gamepad polling
    configureInput: function(dotNetRef, cfg){
        try{
            this._mainRef = dotNetRef || this._mainRef;
            // Remove legacy listeners if previously installed
            if(this._legacyKeyDown){ try{ document.removeEventListener('keydown', this._legacyKeyDown); }catch{} this._legacyKeyDown=null; }
            if(this._legacyKeyUp){ try{ document.removeEventListener('keyup', this._legacyKeyUp); }catch{} this._legacyKeyUp=null; }
            const mapKeyboard = (km)=>({
                up: (km?.Up)||'ArrowUp',
                down: (km?.Down)||'ArrowDown',
                left: (km?.Left)||'ArrowLeft',
                right: (km?.Right)||'ArrowRight',
                a: (km?.A)||'KeyX',
                b: (km?.B)||'KeyZ',
                select: (km?.Select)||'Space',
                start: (km?.Start)||'Enter',
                // BrokenNes 2: the SNES face / shoulder buttons
                x: (km?.X)||'KeyA',
                y: (km?.Y)||'KeyS',
                l: (km?.L)||'KeyQ',
                r: (km?.R)||'KeyW'
            });
            const mapGamepad = (gm)=>({
                dpadUp: (gm?.DpadUp)??12,
                dpadDown: (gm?.DpadDown)??13,
                dpadLeft: (gm?.DpadLeft)??14,
                dpadRight: (gm?.DpadRight)??15,
                axisX: (gm?.AxisX)??0,
                axisY: (gm?.AxisY)??1,
                axisThreshold: (gm?.AxisThreshold)??0.5,
                a: (gm?.A)??0,
                b: (gm?.B)??1,
                select: (gm?.Select)??8,
                start: (gm?.Start)??9,
                x: (gm?.X)??2,
                y: (gm?.Y)??3,
                l: (gm?.L)??4,
                r: (gm?.R)??5
            });
            const p1 = cfg?.player1||{}; const p2 = cfg?.player2||{};
            this._allowOpposite = cfg?.allowOppositeDpad === true;   // anything else (a missing field in an older save too) means protected
            window._nesInputCfg = {
                p1: { device:(p1.device||'Keyboard'), kbd: mapKeyboard(p1.keyboard), gp: mapGamepad(p1.gamepad), gpIndex: (typeof p1.gamepadIndex==='number'?p1.gamepadIndex:null) },
                p2: { device:(p2.device||'Touch'), kbd: mapKeyboard(p2.keyboard), gp: mapGamepad(p2.gamepad), gpIndex: (typeof p2.gamepadIndex==='number'?p2.gamepadIndex:null) }
            };
            // Build code->bindings for keyboard
            // Index order must match NesEmulator.Input.SetInput: 0:A,1:B,2:Select,3:Start,
            // 4:Up,5:Down,6:Left,7:Right (real hardware shift-register order).
            const buildKeyMap = (kbd, player)=>{
                const dict = {};
                const add = (code, idx)=>{ if(!code) return; (dict[code]||(dict[code]=[])).push({p:player,i:idx}); };
                add(kbd.a,0); add(kbd.b,1); add(kbd.select,2); add(kbd.start,3);
                add(kbd.up,4); add(kbd.down,5); add(kbd.left,6); add(kbd.right,7);
                add(kbd.x,8); add(kbd.y,9); add(kbd.l,10); add(kbd.r,11);
                return dict;
            };
            const keyMap = {};
            const merge = (src)=>{ for(const k in src){ keyMap[k] = (keyMap[k]||[]).concat(src[k]); } };
            // Both keyboard and touch always drive Player 1 for now, regardless of the configured
            // Device - two-player wiring is deferred, so P1's keyboard bindings are unconditional
            // and P2 is not bound to the keyboard at all here.
            merge(buildKeyMap(window._nesInputCfg.p1.kbd,1));
            // install unified keyboard listeners once
            if(!this._kbdInstalled){
                const onDown = (e)=>{
                    const active = document.activeElement;
                    if (active && (active.tagName==='INPUT' || active.tagName==='TEXTAREA' || active.isContentEditable)) return;
                    const binds = keyMap[e.code]; if(!binds) return;
                    // Prevent page scroll when emulator canvas is focused and arrow keys are pressed
                    if ((e.code==='ArrowUp'||e.code==='ArrowDown'||e.code==='ArrowLeft'||e.code==='ArrowRight') && (window._nesEmuFocus===true)){
                        try{ e.preventDefault(); }catch{}
                    }
                    let changed = false;
                    for(const b of binds){
                        const arr = (b.p===2)? window.nesInputStateP2 : window.nesInputState;
                        if(arr[b.i]!==true){ arr[b.i]=true; changed = true; }
                    }
                    if(changed && this._mainRef){
                        for(const b of binds){ const arr = (b.p===2)? window.nesInputStateP2 : window.nesInputState; this._sendPad('UpdateInputForPlayer', b.p, arr); }
                    }
                };
                const onUp = (e)=>{
                    const binds = keyMap[e.code]; if(!binds) return; let changed=false;
                    for(const b of binds){ const arr = (b.p===2)? window.nesInputStateP2 : window.nesInputState; if(arr[b.i]!==false){ arr[b.i]=false; changed=true; } }
                    if(changed && this._mainRef){ for(const b of binds){ const arr = (b.p===2)? window.nesInputStateP2 : window.nesInputState; this._sendPad('UpdateInputForPlayer', b.p, arr); } }
                };
                document.addEventListener('keydown', onDown);
                document.addEventListener('keyup', onUp);
                this._kbdInstalled = true;
            }
            // Global guard: if emulator canvas is focused, suppress default arrow key scrolling even when no binding matched
            if(!this._arrowSuppressInstalled){
                const suppress = (e)=>{
                    try{
                        const active = document.activeElement;
                        if (active && (active.tagName==='INPUT' || active.tagName==='TEXTAREA' || active.isContentEditable)) return;
                        if(window._nesEmuFocus===true && (e.code==='ArrowUp'||e.code==='ArrowDown'||e.code==='ArrowLeft'||e.code==='ArrowRight')){
                            e.preventDefault();
                        }
                    }catch{}
                };
                document.addEventListener('keydown', suppress, {capture:true});
                this._arrowSuppressInstalled = true;
            }
            // start/refresh gamepad polling (Player 1 only for now - see keyboard/touch note above)
            const poll = ()=>{
                try{
                    const pads = (navigator.getGamepads? Array.from(navigator.getGamepads()):[]).filter(Boolean);
                    const doPad = (cfgP, arr, player)=>{
                        if(cfgP.device!=='Gamepad' || cfgP.gpIndex==null) return false;
                        const gp = pads.find(g=>g.index===cfgP.gpIndex); if(!gp) return false;
                        const prev = arr.slice();
                        const g = cfgP.gp;
                        // reset
                        for(let i=0;i<12;i++) arr[i]=false;
                        const btn = (i)=>!!(gp.buttons && gp.buttons[i] && gp.buttons[i].pressed);
                        const ax = (i)=>{ const v=(gp.axes&&gp.axes[i])||0; return v; };
                        // Index order must match NesEmulator.Input.SetInput: 0:A,1:B,2:Select,
                        // 3:Start,4:Up,5:Down,6:Left,7:Right.
                        // D-pad buttons
                        if(btn(g.dpadUp)) arr[4]=true; if(btn(g.dpadDown)) arr[5]=true; if(btn(g.dpadLeft)) arr[6]=true; if(btn(g.dpadRight)) arr[7]=true;
                        // Left stick
                        const x = ax(g.axisX), y = ax(g.axisY), th = Math.max(0.01, g.axisThreshold||0.5);
                        if(y <= -th) arr[4]=true; if(y >= th) arr[5]=true; if(x <= -th) arr[6]=true; if(x >= th) arr[7]=true;
                        // AB + Select/Start
                        if(btn(g.a)) arr[0]=true; if(btn(g.b)) arr[1]=true; if(btn(g.select)) arr[2]=true; if(btn(g.start)) arr[3]=true;
                        if(btn(g.x)) arr[8]=true; if(btn(g.y)) arr[9]=true; if(btn(g.l)) arr[10]=true; if(btn(g.r)) arr[11]=true;
                        // If changed, notify
                        let changed=false; for(let i=0;i<12;i++){ if(arr[i]!==prev[i]){ changed=true; break; } }
                        if(changed && this._mainRef){ this._sendPad('UpdateInputForPlayer', player, arr); }
                        return true;
                    };
                    const any1 = doPad(window._nesInputCfg.p1, window.nesInputState, 1);
                    this._gpActive = any1;
                }catch{}
                this._gpRaf = requestAnimationFrame(poll);
            };
            if(this._gpRaf){ try{ cancelAnimationFrame(this._gpRaf); }catch{} this._gpRaf=null; }
            this._gpRaf = requestAnimationFrame(poll);
            return true;
        }catch(e){ console.warn('configureInput failed', e); return false; }
    },

    playAudio: function (audioBuffer, sampleRate) {
        try {
            if (!window.nesAudioCtx) {
                window.nesAudioCtx = new (window.AudioContext || window.webkitAudioContext)();
            }
            
            const ctx = window.nesAudioCtx;
            
            // Resume context if it's suspended (required for Chrome autoplay policy)
            if (ctx.state === 'suspended') {
                ctx.resume();
            }
            
            if (!audioBuffer || audioBuffer.length === 0) {
                return; // No audio data to play
            }
            // Resample input to AudioContext rate to avoid internal SRC artifacts
            const dstRate = ctx.sampleRate || sampleRate || 44100;
            const resampled = this._resampleLinear(audioBuffer, sampleRate||dstRate, dstRate);
            // Accumulate and schedule fixed chunks with equal-power overlap
            this._stashAppend(resampled);
            this._ensureFadeCurves();
            const fadeSec = Math.max(0.001, (this._fadeMs||5)/1000);
            const chunkSamples = Math.max(512, Math.floor((this._mixChunkMs/1000) * dstRate));
            // Init timeline a bit ahead to reduce scheduling pressure
            if (!window._nesAudioTimeline) window._nesAudioTimeline = ctx.currentTime + 0.06;
            if (window._nesAudioTimeline < ctx.currentTime) window._nesAudioTimeline = ctx.currentTime + 0.03;
            // Schedule as many chunks as available
            while(true){
                const samples = this._stashTake(chunkSamples);
                if(!samples) break;
                const buffer = ctx.createBuffer(1, samples.length, dstRate);
                buffer.copyToChannel(samples, 0, 0);
                const source = ctx.createBufferSource();
                source.buffer = buffer;
                // Very subtle drift trim via playbackRate (tight bounds)
                if(typeof window._nesLastRate !== 'number') window._nesLastRate = 1.0;
                const rbBase = (typeof window._nesRbRate === 'number' && isFinite(window._nesRbRate) && window._nesRbRate>0) ? window._nesRbRate : 1.0;
                const lead = (window._nesAudioTimeline - ctx.currentTime);
                const targetLead = 0.09;
                let rate = rbBase + (lead - targetLead) * 0.15;
                if(!isFinite(rate)) rate = 1.0;
                // Clamp around rbBase so pitch stays linked to speed, with light trim margins
                const minClamp = rbBase * 0.98;
                const maxClamp = rbBase * 1.02;
                rate = Math.max(minClamp, Math.min(maxClamp, rate));
                rate = 0.85 * window._nesLastRate + 0.15 * rate;
                window._nesLastRate = rate;
                try { source.playbackRate.value = rate; } catch{}
                const gain = ctx.createGain();
                // Route emulator audio through master gain
                const master = window._nesMasterGain || (window._nesMasterGain = ctx.createGain());
                try { master.gain.value = this._effMaster(); } catch{}
                // Ensure master connected
                try { master.disconnect(); } catch{}
                try { master.connect(ctx.destination); } catch{}
                source.connect(gain).connect(master);
                const now = ctx.currentTime;
                const prevEnd = window._nesAudioTimeline;
                let startT = prevEnd - fadeSec; // overlap
                startT = Math.max(startT, now + 0.0005);
                // Avoid runaway lead; cap start within ~0.25s ahead to reduce hangs on long stalls
                if (startT > now + 0.25) startT = now + 0.25;
                const endT = startT + buffer.duration;
                try {
                    if (this._fadeCurveIn && this._fadeCurveOut) {
                        gain.gain.setValueCurveAtTime(this._fadeCurveIn, startT, fadeSec);
                        const tailStart = endT - fadeSec;
                        if (tailStart > startT) gain.gain.setValueCurveAtTime(this._fadeCurveOut, tailStart, fadeSec);
                    } else {
                        gain.gain.setValueAtTime(0.0, startT);
                        gain.gain.linearRampToValueAtTime(1.0, startT + fadeSec);
                        const tailStart = endT - fadeSec;
                        if (tailStart > startT){ gain.gain.setValueAtTime(1.0, tailStart); gain.gain.linearRampToValueAtTime(0.0, endT); }
                    }
                } catch{}
                source.start(startT);
                if(window._nesActiveSources){ try { window._nesActiveSources.push(source); window._nesActiveSources.push(gain); } catch{} }
                // Advance timeline accounting for overlap
                if (prevEnd && startT <= prevEnd && (prevEnd - startT) >= fadeSec * 0.8){
                    window._nesAudioTimeline = prevEnd + (buffer.duration - fadeSec);
                } else {
                    window._nesAudioTimeline = endT;
                }
            }
        } catch (error) {
            console.warn('Audio playback error:', error);
        }
    },
    // Classic legacy path: exact pre-rubberband behavior
    playAudioClassic: function(audioBuffer, sampleRate){
        try {
            if (!window.nesAudioCtx) {
                window.nesAudioCtx = new (window.AudioContext || window.webkitAudioContext)();
            }
            const ctx = window.nesAudioCtx;
            if (ctx.state === 'suspended') { ctx.resume(); }
            if (!audioBuffer || audioBuffer.length === 0) return; // No audio data
            const sr = (typeof sampleRate === 'number' && isFinite(sampleRate) && sampleRate>0) ? sampleRate : 44100;
            const buffer = ctx.createBuffer(1, audioBuffer.length, sr);
            const channel = buffer.getChannelData(0);
            for (let i = 0; i < audioBuffer.length; i++) {
                channel[i] = audioBuffer[i] || 0;
            }
            const source = ctx.createBufferSource();
            source.buffer = buffer;
            // Route classic path through master gain
            const master = window._nesMasterGain || (window._nesMasterGain = ctx.createGain());
            try { master.gain.value = this._effMaster(); } catch{}
            try { master.disconnect(); } catch{}
            try { master.connect(ctx.destination); } catch{}
            source.connect(master);
            if (!window._nesAudioTimeline) {
                window._nesAudioTimeline = ctx.currentTime + 0.02; // small initial lead
            }
            if (window._nesAudioTimeline < ctx.currentTime) {
                window._nesAudioTimeline = ctx.currentTime + 0.01; // gentle catch-up reset
            }
            const when = window._nesAudioTimeline;
            try { source.start(when); } catch {}
            if(window._nesActiveSources){ try { window._nesActiveSources.push(source); } catch{} }
            window._nesAudioTimeline += buffer.duration;
        } catch (error) {
            console.warn('playAudioClassic error:', error);
        }
    },
    // Clock core routing control from C#
    setActiveClockId(id){ this._activeClockId = (id||'')+''; return this._activeClockId; },
    getActiveClockId(){ return this._activeClockId||''; }
    ,
    // Visibility bridge for C# clocks (CLR/TRB): forwards document.visibilityState to JsVisibilityChanged
    registerVisibility(dotNetRef){
        try {
            if(!dotNetRef) return false;
            if(this._visRef && this._visRef._target === dotNetRef) return true;
            this._visRef = dotNetRef;
            const handler = () => {
                try { dotNetRef.invokeMethodAsync('JsVisibilityChanged', document.visibilityState !== 'hidden'); } catch {}
            };
            if(this._visHandler){ try { document.removeEventListener('visibilitychange', this._visHandler); } catch {}
            }
            this._visHandler = handler;
            document.addEventListener('visibilitychange', this._visHandler);

            // pagehide is the second chance at flushing the cartridge battery save (JsVisibilityChanged
            // with visible=false forces one). It is deliberately NOT beforeunload: beforeunload does
            // not fire when a mobile browser kills a backgrounded tab - the case that actually loses
            // progress - and registering it disables the bfcache, making every back-navigation slower.
            // pagehide fires on both the freeze and the real unload, and keeps the bfcache.
            //
            // Treat this as best-effort only. IndexedDB writes are async and the page may be frozen
            // before the transaction commits; the periodic in-frame autosave is what actually
            // protects progress.
            if(this._pagehideHandler){ try { window.removeEventListener('pagehide', this._pagehideHandler); } catch {} }
            this._pagehideHandler = () => {
                try { dotNetRef.invokeMethodAsync('JsVisibilityChanged', false); } catch {}
            };
            window.addEventListener('pagehide', this._pagehideHandler);

            // Fire initial state
            handler();
            return true;
        } catch(e){ console.warn('registerVisibility failed', e); return false; }
    }
    ,
    // Install focus wiring for the emulator canvas so we know when to suppress arrow scrolling
    _ensureEmuFocusHooks(){
        try {
            if(this._emuFocusHooked) return true;
            const canvas = document.getElementById('nes-canvas');
            if(!canvas) return false;
            // Make focusable via keyboard/mouse
            if(!canvas.hasAttribute('tabindex')){ try { canvas.setAttribute('tabindex','0'); } catch{} }
            const setOn = ()=>{ window._nesEmuFocus = true; };
            const setOff = ()=>{ window._nesEmuFocus = false; };
            canvas.addEventListener('pointerdown', ()=>{ try{ canvas.focus(); }catch{} setOn(); });
            canvas.addEventListener('focus', setOn);
            canvas.addEventListener('blur', setOff);
            // Clicking outside should clear focus flag on capture phase
            document.addEventListener('pointerdown', (e)=>{
                try {
                    const t = e.target;
                    if (!canvas.contains(t)) { window._nesEmuFocus = false; }
                } catch{}
            }, true);
            this._emuFocusHooked = true;
            return true;
        } catch { return false; }
    }
    ,
    // ==== SoundFont note event bridge (APU_WF / APU_MNES SoundFontMode) ====
    noteEvent: function(channel, program, midiNote, velocity, on){
        try {
            const active = window._nesActiveSoundFontCore; // undefined => compatibility dual dispatch
            const layering = !!window._nesAllowLayering;
            const wantMnes = !active || active === 'MNES';
            const wantWf = !active || active === 'WF';
            // WF path
            if(window.nesSoundFont){
                if(wantWf){
                    if(on){ window.nesSoundFont.enable && window.nesSoundFont.enable(); }
                    window.nesSoundFont.handleNote && window.nesSoundFont.handleNote(channel, program, midiNote, velocity, !!on);
                    if(active === 'WF' || (!active && layering)){ this._sfCounters.wf++; }
                } else {
                    this._sfCounters.suppressedWf++;
                }
            }
            // MNES path
            if(window.mnesSf2){
                if(wantMnes){
                    if(on){ window.mnesSf2.enable && window.mnesSf2.enable(); }
                    window.mnesSf2.handleNote && window.mnesSf2.handleNote(channel, program, midiNote, velocity, !!on);
                    if(active === 'MNES' || (!active && layering)){ this._sfCounters.mnes++; }
                } else {
                    this._sfCounters.suppressedMnes++;
                }
            }
            // Warning if suppressed events accumulate (indicates potential mis-set active core)
            if(active){
                const { suppressedMnes, suppressedWf } = this._sfCounters;
                if(active === 'MNES' && suppressedWf >= this._sfWarnThreshold){
                    console.warn('[NES] WF events suppressed while MNES active (', suppressedWf, ')');
                    this._sfCounters.suppressedWf = 0; // avoid log spam
                }
                if(active === 'WF' && suppressedMnes >= this._sfWarnThreshold){
                    console.warn('[NES] MNES events suppressed while WF active (', suppressedMnes, ')');
                    this._sfCounters.suppressedMnes = 0;
                }
            }
        } catch(e){ console.warn('noteEvent failed', e); }
    }
    ,
    flushSoundFont: function(){
        try {
            if(window.nesSoundFont){
                window.nesSoundFont.disable && window.nesSoundFont.disable();
            }
            if(window.mnesSf2){
                window.mnesSf2.disable && window.mnesSf2.disable();
            }
        } catch(e){ console.warn('flushSoundFont failed', e); }
    }
    ,
    // === SoundFont active core management & telemetry ===
    // Global flag (also duplicated on window for defensive guards inside individual synth scripts)
    _sfCounters: { mnes:0, wf:0, suppressedMnes:0, suppressedWf:0 },
    _sfWarnThreshold: 3,
    setActiveSoundFontCore: function(coreId, options){
        // coreId: 'MNES' | 'WF' | null/undefined (dual dispatch compatibility mode)
        const prev = window._nesActiveSoundFontCore;
        if(coreId !== 'MNES' && coreId !== 'WF'){ coreId = undefined; }
        const now = performance.now();
        // Micro-throttle: ignore duplicate set within 900ms to reduce churn (unless options.force)
        if(prev === coreId){
            if(!this._sfLastSetCoreTs) this._sfLastSetCoreTs = 0;
            if(!options || !options.force){
                if(now - this._sfLastSetCoreTs < 900){
                    if(window._nesSfDevLogging){ console.log('[SF] setActiveSoundFontCore duplicate ignored:', coreId||'(compat)'); }
                    return coreId || '';
                }
            }
        }
        this._sfLastSetCoreTs = now;
        // Active time accounting: close out prev core time span
        if(!this._sfActiveTimeMs){ this._sfActiveTimeMs = { mnes:0, wf:0 }; }
        if(!this._sfActiveStart){ this._sfActiveStart = { mnes:0, wf:0 }; }
        const nowTs = performance.now();
        if(prev){
            if(prev === 'MNES' && this._sfActiveStart.mnes){ this._sfActiveTimeMs.mnes += (nowTs - this._sfActiveStart.mnes); this._sfActiveStart.mnes = 0; }
            if(prev === 'WF' && this._sfActiveStart.wf){ this._sfActiveTimeMs.wf += (nowTs - this._sfActiveStart.wf); this._sfActiveStart.wf = 0; }
        }
        // Disable previous core explicitly when switching (unless layering allowed and core unset)
        if(prev && coreId && prev !== coreId){
            try {
                if(prev === 'MNES' && window.mnesSf2){ window.mnesSf2.disable && window.mnesSf2.disable(); }
                if(prev === 'WF' && window.nesSoundFont){ window.nesSoundFont.disable && window.nesSoundFont.disable(); }
            } catch{}
        }
        window._nesActiveSoundFontCore = coreId; // public global
    if(window._nesSfDevLogging){ console.log('[SF] Core change', prev||'(none)','=>', coreId||'(compat)', 'flush=', options?.flush !== false, 'eager=', options?.eager !== false); }
        // Optionally enable new core eagerly (default true)
        const eager = options?.eager !== false;
        if(eager && coreId){
            try {
                if(coreId === 'MNES' && window.mnesSf2){ window.mnesSf2.enable && window.mnesSf2.enable(); }
                if(coreId === 'WF' && window.nesSoundFont){ window.nesSoundFont.enable && window.nesSoundFont.enable(); }
            } catch{}
        }
        // Flush inactive synth to avoid linger tails when switching (optional)
        if(options?.flush !== false && prev && prev !== coreId){
            try { this.flushSoundFont(); } catch{}
            // Re-enable chosen core if flush disabled it
            if(coreId){
                try {
                    if(coreId === 'MNES' && window.mnesSf2){ window.mnesSf2.enable && window.mnesSf2.enable(); }
                    if(coreId === 'WF' && window.nesSoundFont){ window.nesSoundFont.enable && window.nesSoundFont.enable(); }
                } catch{}
            }
        }
        // Start timing for new active core
        if(coreId === 'MNES'){ this._sfActiveStart.mnes = performance.now(); }
        if(coreId === 'WF'){ this._sfActiveStart.wf = performance.now(); }
        return coreId || '';
    },
    getActiveSoundFontCore(){ return window._nesActiveSoundFontCore || ''; },
    setSoundFontLayering(on){ window._nesAllowLayering = !!on; return window._nesAllowLayering; },
    debugReport(){
        const nowTs = performance.now();
        if(this._sfActiveStart){
            if(this._sfActiveStart.mnes){
                if(!this._sfActiveTimeMs) this._sfActiveTimeMs = { mnes:0, wf:0 };
                // Add a non-persisted live delta for report only
            }
        }
        const live = { mnes:0, wf:0 };
        if(this._sfActiveTimeMs){ live.mnes = this._sfActiveTimeMs.mnes; live.wf = this._sfActiveTimeMs.wf; }
        if(this._sfActiveStart){
            if(this._sfActiveStart.mnes){ live.mnes += (nowTs - this._sfActiveStart.mnes); }
            if(this._sfActiveStart.wf){ live.wf += (nowTs - this._sfActiveStart.wf); }
        }
        return {
            activeCore: window._nesActiveSoundFontCore || null,
            layering: !!window._nesAllowLayering,
            counters: { ...this._sfCounters },
            activeTimeMs: live,
            audioLeadMs: this.getAudioLeadMs ? this.getAudioLeadMs() : null
        };
    },
    resetSoundFontCounters(){ this._sfCounters = { mnes:0, wf:0, suppressedMnes:0, suppressedWf:0 }; },
    // === Dev diagnostics (ring buffer lead + overlay) ===
    getAudioLeadMs(){
        try {
            if(!window.nesAudioCtx || !window._nesAudioTimeline) return 0;
            const ctx = window.nesAudioCtx;
            const lead = (window._nesAudioTimeline - ctx.currentTime) * 1000.0;
            return Math.max(0, lead);
        } catch { return 0; }
    },
    _sfDiagTimer:null,
    _sfDiagOverlay:null,
    enableSoundFontDevLogging(on){ window._nesSfDevLogging = !!on; return window._nesSfDevLogging; },
    startSoundFontAudioOverlay(){
        if(this._sfDiagOverlay) return true; // already
        try {
            const div = document.createElement('div');
            div.id = 'sf-audio-overlay';
            div.style.position='fixed';
            div.style.bottom='4px';
            div.style.right='4px';
            div.style.font='11px monospace';
            div.style.background='rgba(0,0,0,0.55)';
            div.style.color='#fff';
            div.style.padding='4px 6px';
            div.style.borderRadius='4px';
            div.style.zIndex='9999';
            div.style.pointerEvents='none';
            div.textContent='SF diag…';
            document.body.appendChild(div);
            this._sfDiagOverlay = div;
            const update = ()=>{
                if(!this._sfDiagOverlay){ return; }
                const rep = this.debugReport();
                const lead = this.getAudioLeadMs();
                const core = rep.activeCore || 'DUAL';
                const m = Math.round(rep.counters.mnes);
                const w = Math.round(rep.counters.wf);
                let color = '#6cf';
                if(lead < 25) color = '#f66'; else if(lead < 45) color = '#fc6'; else if(lead > 120) color = '#6f6';
                this._sfDiagOverlay.style.border = '1px solid '+color;
                this._sfDiagOverlay.textContent = `SF ${core} L=${lead.toFixed(0)}ms M:${m} W:${w}`;
            };
            this._sfDiagTimer = setInterval(update, 500);
            update();
            return true;
        } catch(e){ console.warn('startSoundFontAudioOverlay failed', e); return false; }
    },
    stopSoundFontAudioOverlay(){
        try { if(this._sfDiagTimer){ clearInterval(this._sfDiagTimer); this._sfDiagTimer=null; } } catch{}
        if(this._sfDiagOverlay){ try { this._sfDiagOverlay.remove(); } catch{} this._sfDiagOverlay=null; }
    },
    // Which file names the ROM manager takes. The page's own file input is the single source of truth: its accept list is built from the consoles that are on
    // (the Sega extensions only appear when the Sega preview is), so a Sega file is neither cached nor offered while the preview is off.
    romNameAllowed: function (name) {
        const accept = (document.getElementById('rom-upload')?.accept || '.nes,.sfc,.smc,.gb,.gbc,.zip').toLowerCase();
        const lower = String(name).toLowerCase();
        return accept.split(',').some(x => { x = x.trim(); return x.startsWith('.') && lower.endsWith(x); });
    },
    // An archive format the browser build cannot open (no 7-Zip here): reported to the page by name, never dropped silently.
    unsupportedArchiveKind: function (name) {
        const lower = String(name).toLowerCase();
        return lower.endsWith('.7z') ? '7z' : lower.endsWith('.rar') ? 'RAR' : '';
    },
    // bytes -> base64 in chunks (a four megabyte Genesis ROM is a quarter of a second, not a string built a character at a time)
    bytesToBase64: function (bytes) {
        let binary = '';
        for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode.apply(null, bytes.subarray(i, Math.min(i + 0x8000, bytes.length)));
        return btoa(binary);
    },
    readSelectedRoms: async function (inputElement) {
        try {
            const el = inputElement instanceof Element ? inputElement : (inputElement && inputElement.id ? document.getElementById(inputElement.id) : null);
            const files = el && el.files ? Array.from(el.files) : [];
            const results = [];
            for (const f of files) {
                const archive = this.unsupportedArchiveKind(f.name);
                if (archive) { results.push({ name: f.name, base64: '', unsupported: archive }); continue; }
                if (!this.romNameAllowed(f.name)) continue;
                const data = await f.arrayBuffer();
                // size guard (4MB)
                if (data.byteLength > 16 * 1024 * 1024) continue;
                const bytes = new Uint8Array(data);
                const base64 = this.bytesToBase64(bytes);
                results.push({ name: f.name, base64 });
                // Persist in IndexedDB for later session recall (simple cache)
                try { await this.saveRom(f.name, base64); } catch { /* ignore */ }
            }
            return results;
        } catch (e) {
            console.warn('readSelectedRoms error', e);
            return [];
        }
    },
    // ===== Migration from legacy localStorage (one-time) =====
    async migrateLocalStorageRoms(){
        try {
            // Only run if localStorage exists and there are rom_ keys
            if (!window.localStorage) return;
            const keys = [];
            for (let i=0;i<localStorage.length;i++){
                const k = localStorage.key(i);
                if (k && k.startsWith('rom_')) keys.push(k);
            }
            if (!keys.length) return;
            // For each, move to IDB if not already there
            const current = await this.getStoredRoms();
            const existingNames = new Set(current.map(r=>r.name));
            for (const k of keys){
                const base64 = localStorage.getItem(k);
                if (!base64) continue;
                const name = k.substring(4);
                if (!existingNames.has(name)){
                    await this.saveRom(name, base64);
                }
                try { localStorage.removeItem(k); } catch {}
            }
            console.log('[NES] Migrated', keys.length, 'legacy ROM(s) from localStorage to IndexedDB');
        } catch (e){ console.warn('ROM migration failed', e); }
    },
    // elementId: an id or an element (liteMenu passes document.body: a drop anywhere, like the desktop window); dotNetRef null = the Emulator (setMainRef)
    initRomDragDrop: function(elementId, dotNetRef){
        const el = typeof elementId === 'string' ? document.getElementById(elementId) : elementId;
        if (!el || el._bnRomDrop) return;
        el._bnRomDrop = true;
        const isFiles = e => !!(e.dataTransfer && [...(e.dataTransfer.types || [])].includes('Files'));
        const highlight = (on)=>{ el.classList.toggle('drag-over', !!on); };
        ['dragenter','dragover'].forEach(evt=>el.addEventListener(evt, e=>{ if (!isFiles(e)) return; e.preventDefault(); e.stopPropagation(); highlight(true);}));
        ['dragleave','drop'].forEach(evt=>el.addEventListener(evt, e=>{ if (!isFiles(e)) return; e.preventDefault(); e.stopPropagation(); if(evt==='dragleave') highlight(false);}));
        el.addEventListener('drop', async (e)=>{
            if (!isFiles(e)) return;
            const ref = dotNetRef || window.nesInterop._mainRef;
            highlight(false);
            const dt = e.dataTransfer;
            if (!dt || !dt.files) return;
            const files = Array.from(dt.files).filter(f=>window.nesInterop.romNameAllowed(f.name) || window.nesInterop.unsupportedArchiveKind(f.name));
            const results=[];
            for (const f of files){
                try {
                    const archive = window.nesInterop.unsupportedArchiveKind(f.name);
                    if (archive) { results.push({name:f.name, base64:'', unsupported:archive}); continue; }
                    const buf = await f.arrayBuffer();
                    if (buf.byteLength>16*1024*1024) continue;
                    const bytes = new Uint8Array(buf);
                    const base64=window.nesInterop.bytesToBase64(bytes);
                    results.push({name:f.name, base64});
                    try { await window.nesInterop.saveRom(f.name, base64); } catch {}
                } catch {}
            }
            if (results.length && ref){
                try { ref.invokeMethodAsync('OnRomsDropped', results); } catch(e){ console.warn('OnRomsDropped invoke fail', e);}        
            }
        });
    },

    // ===== Fullscreen + scaling support =====
    setMainRef(dotNetRef){ this._mainRef = dotNetRef; },
    _isFullscreen:false,
    _mobileBar:null,
    _fsWasPortrait:false,
    _origShellClasses:null,
    _prevScaleClass:null,
    _applyMobileFullscreen(on){
        const rootShell = document.getElementById('screen-shell');
        if(!rootShell) return;
        const portraitQuery = MOBILE_FS_QUERY;
        const stillPortrait = window.matchMedia(portraitQuery).matches;
        if(on && !stillPortrait){
            // Prevent accidental activation if orientation changed between toggle & application
            return;
        }
        if(on){
            rootShell.classList.add('mobile-fs-active');
            document.documentElement.classList.add('mobile-no-scroll');
            document.body.classList.add('mobile-no-scroll');
            // Bottom bar now part of Razor markup; just wire events once
            if(!this._viewBar){
                const bar = document.getElementById('mobile-fs-view-bar');
                if(bar){
                    this._viewBar = bar;
                    bar.addEventListener('click', (e)=>{
                        const btn = e.target.closest('button[data-view]'); if(!btn) return;
                        const view = btn.getAttribute('data-view');
                        bar.querySelectorAll('button').forEach(b=>b.classList.toggle('active', b===btn));
                        if(this._mainRef){ try{ this._mainRef.invokeMethodAsync('JsSetMobileFsView', view); }catch{} }
                        this._syncMobileViews(view);
                    });
                }
            }
                        // controller markup now rendered server-side; init only when requested elsewhere
            // initial view sync (CSS controls visibility)
            this._syncMobileViews('controller');
            // Ensure touch controller is bound after the DOM is in its fullscreen layout
            try { this.initTouchController('touch-controller'); } catch {}
        } else {
            rootShell.classList.remove('mobile-fs-active');
            document.documentElement.classList.remove('mobile-no-scroll');
            document.body.classList.remove('mobile-no-scroll');
            if(this._mobileBar){ this._mobileBar.remove(); this._mobileBar=null; }
            if(this._viewBar){
                // Do not remove; it's part of markup. Just deactivate buttons state.
                this._viewBar.querySelectorAll('button').forEach(b=>b.classList.remove('active'));
                this._viewBar=null; // will be re-hooked next enter
            }
                        if(this._touchCtl){ /* controller lives in Razor; just detach handlers */ this._touchCtl=null; }
            // CSS hides bar outside fullscreen portrait
        }
    },
    _syncMobileViews(active){
        // All views (including controller) now reside inside .mobile-fs-extra-views via Razor conditional rendering.
        // Nothing to toggle at container level; controller visibility driven by Blazor diff.
        // Kept for compatibility with existing calls.
    },
    syncMobileView(view){
        // Called from .NET when Razor buttons clicked
        if(this._viewBar){
            this._viewBar.querySelectorAll('button').forEach(b=>{
                const v = b.getAttribute('data-view');
                b.classList.toggle('active', v===view);
            });
        }
        this._syncMobileViews(view);
    },
    initTouchController(containerId){
        try {
            const ctl = document.getElementById(containerId);
            if(!ctl) return;
            // Avoid re-binding
            this._touchCtl = ctl;   // the pad the shell's pointer handler serves (set again on every fullscreen entry)
            if(ctl._nesBound) return; ctl._nesBound = true;
            // Must match NesEmulator.Input.SetInput's real hardware shift-register order
            // (0:A, 1:B, 2:Select, 3:Start, 4:Up, 5:Down, 6:Left, 7:Right), NOT UI reading order -
            // this was previously up:0,down:1,... which silently fired the wrong button for every
            // single input (e.g. Down landed on index 1, which the engine reads as B).
            const map = { a:0, b:1, select:2, start:3, up:4, down:5, left:6, right:7, x:8, y:9, l:10, r:11 };
            const activeTouches = new Map();
            const updateBtnVisual = (btnEl, pressed)=>{ if(!btnEl) return; btnEl.classList.toggle('pressed', !!pressed); };
            const setState = (btnKey, val)=>{ const idx = map[btnKey]; if(typeof idx!== 'number') return; if(!window.nesInputState) window.nesInputState=new Array(12).fill(false); window.nesInputState[idx]=val; this._sendPad('UpdateInput', 1, window.nesInputState); };
            // Which pad button a point lands on. A round or tilted button is hit-tested by its shape, so a press near its box corner falls through: the nearest
            // button whose box, grown by a few pixels, holds the point takes it then (the UAT's 15%-in corner presses missed A on NES and the GB's round / tilted buttons).
            const SLOP = 12;
            const elementFromTouch = (touch)=>{
                const el = document.elementFromPoint(touch.clientX, touch.clientY);
                const hit = el && el.closest ? el.closest('[data-btn]') : null;
                if (hit && ctl.contains(hit)) return hit;
                if (el && el.closest && el.closest('[data-act],[data-key],.x86-kbd')) return null;   // a system / keyboard button is not a near-miss of a pad button
                // a button whose own box holds the point first, then one within SLOP of it; the nearest centre wins within each pass
                for (const grow of [0, SLOP]) {
                    let best = null, bestD = Infinity;
                    for (const b of ctl.querySelectorAll('[data-btn]')) {
                        const r = b.getBoundingClientRect(); if (r.width === 0 || r.height === 0) continue;
                        if (touch.clientX < r.left - grow || touch.clientX > r.right + grow || touch.clientY < r.top - grow || touch.clientY > r.bottom + grow) continue;
                        const d = Math.hypot(touch.clientX - (r.left + r.right) / 2, touch.clientY - (r.top + r.bottom) / 2);
                        if (d < bestD) { bestD = d; best = b; }
                    }
                    if (best) return best;
                }
                return null;
            };
            const beginTouch = (touch)=>{ const target = elementFromTouch(touch); if(!target) return; const key = target.dataset.btn; if(!key) return; activeTouches.set(touch.identifier,key); setState(key,true); updateBtnVisual(target,true); };
            const moveTouch = (touch)=>{ const prevKey = activeTouches.get(touch.identifier); const currentEl = elementFromTouch(touch); const newKey = currentEl?.dataset.btn; if(prevKey && prevKey!==newKey){ setState(prevKey,false); const prevEl = ctl.querySelector(`[data-btn="${prevKey}"]`); updateBtnVisual(prevEl,false); activeTouches.delete(touch.identifier);} if(newKey && newKey!==prevKey){ activeTouches.set(touch.identifier,newKey); setState(newKey,true); updateBtnVisual(currentEl,true);} };
            const endTouch = (touch)=>{ const key = activeTouches.get(touch.identifier); if(key){ const still = [...activeTouches.entries()].some(([id,k])=>id!==touch.identifier && k===key); if(!still) setState(key,false); const el = ctl.querySelector(`[data-btn="${key}"]`); if(!still) updateBtnVisual(el,false); activeTouches.delete(touch.identifier);} };
            const invokeSystemAction = (act)=>{ switch(act){ case 'exit': this.toggleFullscreen(); break; case 'load': if(this._mainRef) try{ this._mainRef.invokeMethodAsync('JsLoadState'); }catch{} break; case 'save': if(this._mainRef) try{ this._mainRef.invokeMethodAsync('JsSaveState'); }catch{} break; case 'kbd': this.toggleX86Keyboard(); break; case 'turbo': if(this._mainRef) try{ this._mainRef.invokeMethodAsync('PcTurboKey'); }catch{} break; } };
            // Pointer events: a finger, a pen and a mouse all press the pad (each pointer is its own press, so multi-touch stays). A touch pointer keeps sliding
            // between buttons (Right to Up); a mouse or pen presses only while its button is down. System buttons answer the click that follows a tap.
            const asTouch = (e)=>({ identifier: e.pointerId, clientX: e.clientX, clientY: e.clientY });
            const liveFingers = new Set();   // touch pointers down in the pad, on a button or not: a finger can slide onto a button
            // Bound on the screen shell, not the pad alone: sideways, the pad is see-through (pointer-events none around its buttons), so a near-miss beside a
            // button lands on the shell; it is taken only when it is within reach of a pad button, anything else (the picture's own pointer) is left alone.
            const zone = ctl.closest('#screen-shell') || ctl;
            if (!zone._nesPadDown) {
                zone._nesPadDown = true;
                zone.addEventListener('pointerdown',(e)=>{
                    const pad = this._touchCtl; if (!pad || !pad.isConnected) return;
                    if (e.pointerType === 'mouse' && e.button !== 0) return;
                    if (e.target.closest('[data-act],[data-key],.x86-kbd,#mobile-fs-view-bar,.overlay-status')) return;   // a system / keyboard / view button: its click handles it
                    const inPad = pad.contains(e.target);
                    if (!inPad && !pad._padDown(asTouch(e), true)) return;
                    e.preventDefault();
                    try { if (e.target.hasPointerCapture && e.target.hasPointerCapture(e.pointerId)) e.target.releasePointerCapture(e.pointerId); } catch {}
                    pad._padDown(asTouch(e), false, e.pointerType === 'touch');
                });
            }
            ctl._padDown = (t, probeOnly, finger)=>{ if (probeOnly) return !!elementFromTouch(t); if (finger) liveFingers.add(t.identifier); beginTouch(t); return true; };
            zone.addEventListener('pointermove',(e)=>{ if(activeTouches.has(e.pointerId) || liveFingers.has(e.pointerId)) { e.preventDefault(); moveTouch(asTouch(e)); } });
            const up = (e)=>{ liveFingers.delete(e.pointerId); endTouch(asTouch(e)); };
            zone.addEventListener('pointerup', up); zone.addEventListener('pointercancel', up);
            window.addEventListener('pointerup', up); window.addEventListener('pointercancel', up);   // a mouse let go outside the pad
            // The touch events themselves only stop the browser scrolling, zooming or long-press selecting under the pad; the pointer events above do the pressing.
            ctl.addEventListener('touchstart',(e)=>{ if(!e.target.closest('[data-act],[data-key],.x86-kbd,select,input,button')) e.preventDefault(); }, {passive:false});
            ctl.addEventListener('touchmove',(e)=>{ e.preventDefault(); }, {passive:false});
            ctl.addEventListener('contextmenu',(e)=>e.preventDefault());
            ctl.addEventListener('click',(e)=>{ const act = e.target.closest('[data-act]')?.dataset.act; if(!act) return; invokeSystemAction(act); });
            this._bindX86Keyboard(ctl);
        } catch(e){ console.warn('initTouchController error', e); }
    },
    // ===== x86 / DOS in Lite: the pop-up keyboard (touch layout data-layout=x86). Each key sends the PC's own scan code (set 1) to PcSession.HostKey through
    // Emulator.PcKey: down on press, up on release, as a real keyboard. Shift / Ctrl / Alt latch until the next key is let go (one-finger Shift+A, Ctrl+C).
    _x86Rows: [
        [['Esc',0x01],['F1',0x3b],['F2',0x3c],['F3',0x3d],['F4',0x3e],['F5',0x3f],['F6',0x40],['F7',0x41],['F8',0x42],['F9',0x43],['F10',0x44]],
        [['1',0x02],['2',0x03],['3',0x04],['4',0x05],['5',0x06],['6',0x07],['7',0x08],['8',0x09],['9',0x0a],['0',0x0b],['-',0x0c],['=',0x0d],['Bksp',0x0e,0,1.5]],
        [['Tab',0x0f,0,1.3],['Q',0x10],['W',0x11],['E',0x12],['R',0x13],['T',0x14],['Y',0x15],['U',0x16],['I',0x17],['O',0x18],['P',0x19],['[',0x1a],[']',0x1b],['\\',0x2b]],
        [['Caps',0x3a,0,1.5],['A',0x1e],['S',0x1f],['D',0x20],['F',0x21],['G',0x22],['H',0x23],['J',0x24],['K',0x25],['L',0x26],[';',0x27],["'",0x28],['Enter',0x1c,0,1.8]],
        [['Shift',0x2a,0,2,1],['Z',0x2c],['X',0x2d],['C',0x2e],['V',0x2f],['B',0x30],['N',0x31],['M',0x32],[',',0x33],['.',0x34],['/',0x35],['`',0x29]],
        [['Ctrl',0x1d,0,1.4,1],['Alt',0x38,0,1.4,1],['Space',0x39,0,4],['←',0x4b,1],['↑',0x48,1],['↓',0x50,1],['→',0x4d,1],['Del',0x53,1],['Hide',-1,0,1.4]],
    ],
    _pcKey(scan, ext, down){ const ref = this._mainRef; if(!ref || scan < 0) return; try { ref.invokeMethodAsync('PcKey', scan, !!ext, !!down); } catch {} },
    toggleX86Keyboard(force){
        const ctl = document.getElementById('touch-controller'); if(!ctl) return false;
        let kb = ctl.querySelector('.x86-kbd');
        const open = typeof force === 'boolean' ? force : !kb || kb.hidden;
        if(open && !kb){
            kb = document.createElement('div'); kb.className = 'x86-kbd'; kb.setAttribute('role','group'); kb.setAttribute('aria-label','DOS keyboard');
            for(const row of this._x86Rows){
                const r = document.createElement('div'); r.className = 'x86-kbd-row';
                for(const [label, scan, ext, grow, sticky] of row){
                    const k = document.createElement('button'); k.type = 'button'; k.className = 'x86-key'; k.textContent = label;
                    k.dataset.key = String(scan); if(ext) k.dataset.ext = '1'; if(sticky) k.dataset.sticky = '1';
                    if(grow) k.style.flexGrow = String(grow);
                    r.appendChild(k);
                }
                kb.appendChild(r);
            }
            ctl.appendChild(kb);
        }
        if(kb) kb.hidden = !open;
        const shell = document.getElementById('screen-shell'); if(shell) shell.classList.toggle('x86-kbd-open', open);
        const t = ctl.querySelector('[data-act=kbd]'); if(t) t.classList.toggle('active', open);
        if(!open){ for(const k of (kb ? kb.querySelectorAll('.x86-key.latched,.x86-key.pressed') : [])){ this._pcKey(+k.dataset.key, k.dataset.ext, false); k.classList.remove('latched','pressed'); } }
        return open;
    },
    _bindX86Keyboard(ctl){
        const held = new Map();   // pointerId -> key element
        const release = (pid)=>{
            const k = held.get(pid); if(!k) return; held.delete(pid);
            if(k.dataset.sticky) return;   // a modifier latches; the next key's release lets it go
            this._pcKey(+k.dataset.key, k.dataset.ext, false); k.classList.remove('pressed');
            for(const m of ctl.querySelectorAll('.x86-key.latched')){ this._pcKey(+m.dataset.key, m.dataset.ext, false); m.classList.remove('latched'); }
        };
        ctl.addEventListener('pointerdown',(e)=>{
            const k = e.target.closest('.x86-key'); if(!k) return;
            e.preventDefault();
            const scan = +k.dataset.key;
            if(scan < 0){ this.toggleX86Keyboard(false); return; }
            if(k.dataset.sticky){
                const on = !k.classList.contains('latched'); k.classList.toggle('latched', on); this._pcKey(scan, k.dataset.ext, on); return;
            }
            k.classList.add('pressed'); held.set(e.pointerId, k); this._pcKey(scan, k.dataset.ext, true);
        });
        ctl.addEventListener('pointerup',(e)=>release(e.pointerId));
        ctl.addEventListener('pointercancel',(e)=>release(e.pointerId));
    },
    toggleFullscreen(){
        const shell = document.getElementById('screen-shell');
        if(!shell) return this._isFullscreen;
        const isMobilePortrait = window.matchMedia(MOBILE_FS_QUERY).matches;
        if(!this._isFullscreen){
                        if(this._origShellClasses==null && shell){ this._origShellClasses = shell.className; }
            // Record and strip scale classes so fullscreen always maximizes
            if(shell.classList.contains('scale-50')){ this._prevScaleClass='scale-50'; shell.classList.remove('scale-50'); }
            else if(shell.classList.contains('scale-100')){ this._prevScaleClass='scale-100'; shell.classList.remove('scale-100'); }
            // entering
            // Config > Display > Hide Menu Bar in Full Screen (on by default, as the desktop): off = the whole page goes full screen and the menu bar stays above the picture
            const keepMenu = !!(window.liteMenu && window.liteMenu.display && !window.liteMenu.display().hideMenuFs);
            if(!document.fullscreenElement && !isMobilePortrait){
                const target = keepMenu ? document.documentElement : shell;
                if(target.requestFullscreen){ target.requestFullscreen().catch(()=>{}); }
            }
            if(keepMenu){ const bar = document.getElementById('app-menu'); document.documentElement.style.setProperty('--lite-bar-h', ((bar && bar.offsetHeight) || 0) + 'px'); }
            document.documentElement.classList.toggle('lite-fs-menu', keepMenu && !isMobilePortrait);
            if(isMobilePortrait){
                this._applyMobileFullscreen(true);
                this._fsWasPortrait = true;
            } else {
                shell.classList.add('fs-desktop-active');
            }
            this._isFullscreen = true;
        } else {
            // exiting
            if(document.fullscreenElement){ document.exitFullscreen().catch(()=>{}); }
            shell.classList.remove('fs-desktop-active');
            document.documentElement.classList.remove('lite-fs-menu');
            if(this._fsWasPortrait){ this._applyMobileFullscreen(false); this._fsWasPortrait=false; }
            this._isFullscreen = false;
            if(this._mainRef){ try{ this._mainRef.invokeMethodAsync('JsExitFullscreen'); }catch{} }
            // ensure shell baseline classes restored
            shell.classList.remove('mobile-fs-active');
                        if(this._origShellClasses!=null){ shell.className = this._origShellClasses; }
                        // Restore previous scaling if still on page
                        if(this._prevScaleClass && !shell.classList.contains(this._prevScaleClass)){
                            shell.classList.add(this._prevScaleClass);
                        }
        }
        return this._isFullscreen;
    }
    ,
    // Exit fullscreen if currently in desktop fullscreen (no-op in mobile portrait)
    exitDesktopFullscreenIfActive(){
        try{
            const isMobilePortrait = window.matchMedia(MOBILE_FS_QUERY).matches;
            if(isMobilePortrait) return false;
            if(this._isFullscreen){ this.toggleFullscreen(); return true; }
            return false;
        }catch(e){ return false; }
    }
    ,
    focusCorruptorPanel(){
        try {
            const rom = document.getElementById('rom-manager-panel');
            const cor = document.getElementById('corruptor-panel');
            if (rom && rom.hasAttribute('open')) rom.removeAttribute('open');
            if (cor && !cor.hasAttribute('open')) cor.setAttribute('open','');
            // Optionally scroll into view if panels overflow
            if (cor) {
                cor.scrollIntoView({behavior:'smooth', block:'nearest'});
            }
        } catch(e){ console.warn('focusCorruptorPanel error', e); }
    }
    ,
    // ===== Layout fallback: inject minimal styles if scoped CSS bundle failed to load (rebrand cache issue) =====
    ensureLayoutStyles(){
        try {
            const test = document.querySelector('.nes-grid');
            if(!test) return;
            const cs = getComputedStyle(test);
            if(cs.display !== 'grid'){
                if(!document.getElementById('nes-fallback-styles')){
                    const style = document.createElement('style');
                    style.id = 'nes-fallback-styles';
                    style.textContent = `/* Injected fallback because BrokenNes.styles.css appears missing */\n.nes-grid{display:grid;gap:1rem;}@media (min-width:900px){.nes-grid{grid-template-columns:minmax(0,1fr) minmax(440px,560px);} .side-panels{position:sticky;top:0.75rem;align-self:start;max-height:calc(100dvh - 2rem);overflow:auto;}}@media (min-width:1300px){.nes-grid{grid-template-columns:minmax(0,1fr) minmax(520px,640px);}}`;
                    document.head.appendChild(style);
                    console.warn('[NES] Fallback layout styles applied (scoped CSS bundle likely not loaded).');
                }
            }
        } catch(e){ console.warn('ensureLayoutStyles error', e); }
    }
};

// Responsive guard: if user rotates or resizes such that portrait condition no longer holds while in mobile fullscreen, exit gracefully.
window.addEventListener('resize', ()=>{
    try {
        if(window.nesInterop && window.nesInterop._isFullscreen){
            const portrait = window.matchMedia(MOBILE_FS_QUERY).matches;
            if(!portrait && window.nesInterop._fsWasPortrait){
                // Leave mobile fullscreen and attempt desktop fullscreen if width allows
                window.nesInterop._applyMobileFullscreen(false);
                const shell = document.getElementById('screen-shell');
                if(shell){ shell.classList.remove('mobile-fs-active'); }
                window.nesInterop._fsWasPortrait=false;
                // If real fullscreen API active keep; else ensure buttons hidden
                // CSS handles hiding bar when not in portrait mobile fullscreen
            }
            if(portrait && !window.nesInterop._fsWasPortrait && !document.fullscreenElement){
                // We are in fullscreen state (tracked) but not portraying mobile-fs; re-enter mobile layout
                window.nesInterop._applyMobileFullscreen(true);
                window.nesInterop._fsWasPortrait=true;
            }
        } else {
            // Not fullscreen: ensure mobile bar hidden (avoids stray state)
            // CSS handles hiding bar when exiting fullscreen
        }
    } catch(e){ console.warn('resize handler err', e); }
});

// Global fullscreenchange listener to keep state in sync (e.g., ESC key)
document.addEventListener('fullscreenchange', ()=>{
    try {
        const shell = document.getElementById('screen-shell');
        const active = !!document.fullscreenElement;
        if(!active && window.nesInterop && window.nesInterop._isFullscreen){
            // Desktop exit
            if(shell){ shell.classList.remove('fs-desktop-active','mobile-fs-active');
                        if(window.nesInterop._origShellClasses!=null) shell.className = window.nesInterop._origShellClasses; 
                        if(window.nesInterop._prevScaleClass && !shell.classList.contains(window.nesInterop._prevScaleClass)) shell.classList.add(window.nesInterop._prevScaleClass);
                    }
            if(window.nesInterop._fsWasPortrait){ window.nesInterop._applyMobileFullscreen(false); window.nesInterop._fsWasPortrait=false; }
            window.nesInterop._isFullscreen=false;
            if(window.nesInterop._mainRef){ try{ window.nesInterop._mainRef.invokeMethodAsync('JsExitFullscreen'); }catch{} }
        }
    } catch(e){ console.warn('fullscreenchange handler error', e); }
});

// BrokenDev D8 (docs/projects/brokendev-debugging-plan.md, "D8 spec: the pages on Lite and on a phone"): the BrokenDev pages' read-only routes answered
// in this page. get(path) returns the same JSON the desktop's HTTP API gives for that GET path. Nothing runs until a page calls it.
window.brokenNesDebug = {
    get: async function (path) {
        const ref = window.nesInterop && window.nesInterop._debugRef;
        if (!ref) return { success: false, error: 'the Lite debug bridge is not ready (the emulator has not started)' };
        return JSON.parse(await ref.invokeMethodAsync('DebugJson', String(path)));
    }
};
