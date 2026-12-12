// Homebrew Library (desktop): shelves of game cards from library/library.json (Homebrew/library.json in the repo),
// plus "My ROMs" from the recent list. Play goes through /api/homebrew/play: cartridges and DOS disks open in the
// emulator, a Windows 95 build starts as its own program.
(function () {
  const api = window.webapi;
  const $ = (id) => document.getElementById(id);
  let manifest = null, present = {}, recent = [];
  const status = (t) => { $('hb-status').textContent = t || ''; };
  const esc = (s) => String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const size = (n) => n >= 1048576 ? (n / 1048576).toFixed(1) + ' MB' : Math.max(1, Math.round(n / 1024)) + ' KB';

  function playLabel(g) {
    if (g.desktop === 'exe') return 'Run on Windows';
    if (g.desktop === 'disk') return 'Boot disk';
    return 'Play';
  }

  function card(g, consoleLabel) {
    const has = present[g.id] !== false;
    const shot = g.title_png
      ? `<img src="library/${esc(g.id)}/${esc(g.title_png)}" alt="${esc(g.title)} title screen" loading="lazy">` +
        (g.gameplay_png ? `<img class="hb-alt" src="library/${esc(g.id)}/${esc(g.gameplay_png)}" alt="" loading="lazy">` : '')
      : `<div class="hb-noshot">${esc(g.title)}</div>`;
    const warn = g.status && g.status !== 'ready' ? `<span class="hb-badge hb-badge-warn" title="${esc(g.statusNote || '')}">${g.status === 'wip' ? 'Work in progress' : 'Untested'}</span>` : '';
    const missing = has ? '' : '<span class="hb-badge hb-badge-warn">Not in this build</span>';
    return `<li class="hb-card" data-id="${esc(g.id)}">
      <div class="hb-shot">${shot}</div>
      <div class="hb-body">
        <div class="hb-badges"><span class="hb-badge hb-badge-console">${esc(consoleLabel)}</span><span class="hb-badge">${esc(g.version)}</span>${warn}${missing}</div>
        <h3 class="hb-card-title">${esc(g.title)}</h3>
        <p class="hb-desc">${esc(g.description)}${g.statusNote ? ' ' + esc(g.statusNote) : ''}</p>
        <div class="hb-actions"><button type="button" class="hb-btn hb-btn-primary" data-play="${esc(g.id)}" ${has ? '' : 'disabled'} aria-label="${esc(playLabel(g))}: ${esc(g.title)} (${esc(consoleLabel)})">${esc(playLabel(g))}</button><span class="hb-my-path">${size(g.size)}</span></div>
      </div>
    </li>`;
  }

  function render() {
    const q = $('hb-search').value.trim().toLowerCase();
    const match = (...s) => !q || s.some(x => String(x || '').toLowerCase().includes(q));
    let html = '';
    for (const c of manifest.consoles) {
      const games = manifest.games.filter(g => g.console === c.key && match(g.title, c.label, g.description));
      if (!games.length) continue;
      html += `<section class="hb-shelf" aria-labelledby="hb-s-${c.key}"><div class="hb-shelf-head"><h2 class="hb-shelf-title" id="hb-s-${c.key}">${esc(c.label)}<span class="hb-count">${games.length} game${games.length > 1 ? 's' : ''}</span></h2></div><ul class="hb-cards">${games.map(g => card(g, c.label)).join('')}</ul></section>`;
    }
    $('hb-shelves').innerHTML = html || '<p class="hb-empty">No homebrew matches the search.</p>';
    const mine = recent.filter(r => match(r.name, r.path));
    $('hb-my').innerHTML = mine.length ? mine.map((r, i) => `<li><span class="hb-my-name" title="${esc(r.path)}">${esc(r.name)} <span class="hb-my-path">${r.exists ? size(r.size) : 'file missing'}</span></span>
      <button type="button" class="hb-btn hb-btn-primary" data-open="${i}" ${r.exists ? '' : 'disabled'} aria-label="Play ${esc(r.name)}">Play</button>
      <button type="button" class="hb-btn" data-forget="${i}" aria-label="Remove ${esc(r.name)} from My ROMs">Remove</button></li>`).join('')
      : `<li class="hb-empty">${q ? 'No ROM matches the search.' : 'No ROMs yet: open one and it shows up here.'}</li>`;
    $('hb-my').dataset.list = JSON.stringify(mine.map(r => r.path));
  }

  async function refresh() {
    const s = await api.requestJson('/api/homebrew/status', { cacheBust: true }).catch(() => null);
    if (s && s.success) { present = s.present || {}; recent = s.recent || []; }
    render();
  }

  async function goToGame() { try { await api.navigation.goToEmulator(); } catch { /* the view switch may drop the call */ } }

  document.addEventListener('click', async (e) => {
    const b = e.target.closest('button'); if (!b || b.disabled) return;
    if (b.dataset.play) {
      const g = manifest.games.find(x => x.id === b.dataset.play);
      status(`Starting ${g.title}…`); b.disabled = true;
      const r = await api.request('/api/homebrew/play', { method: 'POST', json: { id: g.id }, timeoutMs: 60000 }).catch(err => ({ error: String(err) }));
      b.disabled = false;
      if (r && r.success) { status(''); if (r.mode !== 'exe') await goToGame(); else status(`${g.title} started in its own window.`); }
      else status(`Could not start ${g.title}: ${(r && r.error) || 'unknown error'}`);
    } else if (b.dataset.open !== undefined || b.dataset.forget !== undefined) {
      const list = JSON.parse($('hb-my').dataset.list || '[]');
      const path = list[Number(b.dataset.open ?? b.dataset.forget)];
      if (b.dataset.open !== undefined) {
        const r = await api.request('/api/homebrew/open-recent', { method: 'POST', json: { path } }).catch(() => null);
        if (r && r.success) await goToGame(); else status('Could not open that ROM.');
      } else { await api.request('/api/homebrew/forget', { method: 'POST', json: { path } }).catch(() => null); await refresh(); }
    } else if (b.id === 'hb-import') {
      const r = await api.request('/api/homebrew/import', { method: 'POST', timeoutMs: 0 }).catch(() => null);
      if (r && r.success) await goToGame(); else await refresh();
    } else if (b.id === 'hb-back') await goToGame();
  });
  $('hb-search').addEventListener('input', render);
  document.addEventListener('keydown', (e) => { if (e.key === 'Escape') goToGame(); if (e.key === '/' && document.activeElement !== $('hb-search')) { e.preventDefault(); $('hb-search').focus(); } });

  (async () => {
    try { manifest = await (await fetch('library/library.json', { cache: 'no-cache' })).json(); }
    catch { status('The library list is missing from this build.'); return; }
    render(); await refresh();
  })();
})();
