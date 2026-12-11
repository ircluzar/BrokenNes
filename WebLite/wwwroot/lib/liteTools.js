// liteTools.js - BrokenNes Lite's half of the in-browser webapi transport (docs/projects/lite-align-plan.md, track T).
// The desktop tool pages (Windows/Webmodules/<Module>, linked into wwwroot/Webmodules by the Lite build) open in an overlay iframe.
// Their shared/webapi.js finds window.parent.brokenNesLiteTools and sends every request here instead of over HTTP; the request
// runs the shared C# endpoint handlers in-process (Services/ToolApiHost.cs -> NesEmulator/toolapi).
(function () {
  'use strict';
  let hostRef = null;
  let overlay = null;
  const TITLES = { GlitchHarvester: 'Glitch Harvester', CorruptionSlop: 'Corruption Slop', ButcheringMode: 'Butchering Mode', HexEditor: 'Hex Editor' };

  async function call(verb, path, query, body) {
    if (!hostRef) return { status: 503, body: JSON.stringify({ success: false, notReady: true, error: 'Lite is still starting' }) };
    const s = await hostRef.invokeMethodAsync('Call', verb, path, query || '', body ?? null);
    return JSON.parse(s);
  }

  function close() {
    if (!overlay) return;
    overlay.remove();
    overlay = null;
    document.body.classList.remove('tool-open');
    if (hostRef) hostRef.invokeMethodAsync('OverlayClosed').catch(() => {});
  }

  function open(name) {
    if (!/^[A-Za-z]+$/.test(name || '')) return;
    close();
    overlay = document.createElement('div');
    overlay.className = 'tool-overlay';
    overlay.dataset.module = name;
    overlay.innerHTML = `<div class="tool-overlay-bar"><span class="tool-overlay-title"></span><button type="button" class="tool-overlay-close" aria-label="Close tool">✕</button></div><iframe class="tool-overlay-frame" title=""></iframe>`;
    overlay.querySelector('.tool-overlay-title').textContent = TITLES[name] || name;
    overlay.querySelector('.tool-overlay-close').addEventListener('click', close);
    const frame = overlay.querySelector('iframe');
    frame.title = TITLES[name] || name;
    frame.src = `Webmodules/${name}/index.html`;
    document.body.appendChild(overlay);
    document.body.classList.add('tool-open');
  }

  window.brokenNesLiteTools = {
    register(ref) { hostRef = ref; },
    call, open, close,
    // small JSON files the shared handlers write (Butchering presets and tags), kept across reloads
    loadFiles(group) { try { return JSON.parse(localStorage.getItem(`bnlite.files.${group}`) || '{}'); } catch { return {}; } },
    saveFiles(group, files) { try { localStorage.setItem(`bnlite.files.${group}`, JSON.stringify(files || {})); } catch { /* storage full or private */ } },
    get openModule() { return overlay?.dataset.module || null; },
  };
})();
