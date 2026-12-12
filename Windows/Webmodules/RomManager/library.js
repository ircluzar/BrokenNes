// Homebrew Library (desktop): series cards -> game cards with inline platform buttons from library/library.json (Homebrew/library.json in the repo),
// plus "My ROMs" from the recent list. Play goes through /api/homebrew/play: cartridges and DOS disks open in the
// emulator, a Windows 95 build starts as its own program.
(function () {
  const api = window.webapi;
  const $ = (id) => document.getElementById(id);
  let manifest = null, present = {}, recent = [];
  const status = (t) => { $('hb-status').textContent = t || ''; };
  const esc = (s) => String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const size = (n) => n >= 1048576 ? (n / 1048576).toFixed(1) + ' MB' : Math.max(1, Math.round(n / 1024)) + ' KB';

  // schema 2: series[] -> games[] -> builds[] (one build per platform). The view is the series list, or one series' games.
  let view = null; // null = the series list, else a series id
  const consoleOf = (key) => manifest.consoles.find(c => c.key === key) || { key, label: key, short: key };
  const allGames = () => manifest.series.flatMap(s => s.games.map(g => ({ ...g, series: s })));
  const findBuild = (id) => { for (const g of allGames()) { const b = g.builds.find(x => x.id === id); if (b) return { b, g }; } return null; };
  const shot = (path, alt, alt2) => path
    ? `<img src="library/${esc(path)}" alt="${esc(alt)}" loading="lazy">` + (alt2 ? `<img class="hb-alt" src="library/${esc(alt2)}" alt="" loading="lazy">` : '')
    : `<div class="hb-noshot">${esc(alt)}</div>`;

  // one platform button: greyed with its reason when the build cannot run here
  function platformButton(b, g, single) {
    const c = consoleOf(b.console);
    let why = '';
    if (b.status === 'planned' || !b.file) why = 'coming soon';
    else if (present[b.id] === false) why = 'not in this build';
    const verb = b.desktop === 'exe' ? 'Run' : b.desktop === 'disk' ? 'Boot' : 'Play';
    const text = single && !why ? `${verb} · ${c.short}` : c.short;
    const warn = b.status === 'untested' || b.status === 'wip' ? ` <span class="hb-plat-note">${b.status === 'wip' ? 'WIP' : 'untested'}</span>` : b.variant && !why ? ` <span class="hb-plat-note">${esc(b.variant)}</span>` : '';
    return `<button type="button" class="hb-btn hb-plat ${why ? '' : 'hb-btn-primary'}" data-play="${esc(b.id)}" ${why ? 'disabled' : ''}
      title="${esc(c.label)} · ${esc(b.version)}${b.statusNote ? ' · ' + esc(b.statusNote) : ''}"
      aria-label="${esc(why ? `${g.title} on ${c.label}: ${why}` : `${verb} ${g.title} on ${c.label}`)}">${esc(text)}${why ? ` <span class="hb-plat-note">${why}</span>` : ''}${warn}</button>`;
  }

  function gameCard(g) {
    const first = g.builds.find(b => b.title_png) || g.builds[0];
    const cover = g.cover || (first && first.title_png ? `${first.id}/${first.title_png}` : null);
    const alt2 = first && first.gameplay_png ? `${first.id}/${first.gameplay_png}` : null;
    return `<li class="hb-card hb-game" data-game="${esc(g.id)}">
      <div class="hb-shot">${shot(cover, g.title + ' title screen', alt2)}</div>
      <div class="hb-body">
        <div class="hb-badges">${g.builds.length} platform${g.builds.length > 1 ? 's' : ''}</div>
        <h3 class="hb-card-title">${esc(g.title)}</h3>
        <p class="hb-desc">${esc(g.description)}</p>
        <div class="hb-plats" role="group" aria-label="Platforms for ${esc(g.title)}">${g.builds.map(b => platformButton(b, g, g.builds.length === 1)).join('')}</div>
      </div>
    </li>`;
  }

  function seriesCard(s) {
    const n = s.games.reduce((a, g) => a + g.builds.length, 0);
    return `<li class="hb-card hb-series" data-series="${esc(s.id)}">
      <button type="button" class="hb-series-open" data-series-open="${esc(s.id)}" aria-label="Open the ${esc(s.title)} series">
        <div class="hb-shot">${shot(s.cover, s.title)}</div>
        <div class="hb-body">
          <div class="hb-badges"><span class="hb-badge">${esc(s.developer || '')}</span></div>
          <h3 class="hb-card-title">${esc(s.title)}</h3>
          <p class="hb-desc">${esc(s.description || '')}</p>
          <span class="hb-my-path">${s.games.length} game${s.games.length > 1 ? 's' : ''} · ${n} builds</span>
        </div>
      </button>
    </li>`;
  }

  function render() {
    const q = $('hb-search').value.trim().toLowerCase();
    const match = (...s) => !q || s.some(x => String(x || '').toLowerCase().includes(q));
    let html = '';
    if (q) {
      // a search looks through every series' games and platforms at once
      const games = allGames().filter(g => match(g.title, g.description, g.series.title, ...g.builds.flatMap(b => [b.title, consoleOf(b.console).label])));
      html = games.length ? `<section class="hb-shelf"><div class="hb-shelf-head"><h2 class="hb-shelf-title">Games<span class="hb-count">${games.length}</span></h2></div><ul class="hb-cards">${games.map(gameCard).join('')}</ul></section>` : '';
    } else if (view && manifest.series.some(s => s.id === view)) {
      const s = manifest.series.find(x => x.id === view);
      html = `<section class="hb-shelf hb-wide" aria-labelledby="hb-s-${esc(s.id)}"><div class="hb-shelf-head"><h2 class="hb-shelf-title" id="hb-s-${esc(s.id)}"><button type="button" class="hb-btn hb-crumb" data-series-back="1">Series</button> › ${esc(s.title)}<span class="hb-count">${s.games.length} games</span></h2></div><ul class="hb-cards">${s.games.map(gameCard).join('')}</ul></section>`;
    } else {
      view = null;
      html = `<section class="hb-shelf hb-wide" aria-labelledby="hb-s-series"><div class="hb-shelf-head"><h2 class="hb-shelf-title" id="hb-s-series">Series<span class="hb-count">${manifest.series.length}</span></h2></div><ul class="hb-cards">${manifest.series.map(seriesCard).join('')}</ul></section>`;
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
    if (b.dataset.seriesOpen) { view = b.dataset.seriesOpen; render(); const h = document.querySelector('.hb-crumb'); if (h) h.focus(); }
    else if (b.dataset.seriesBack) { const was = view; view = null; render(); const o = document.querySelector(`[data-series-open="${was}"]`); if (o) o.focus(); }
    else if (b.dataset.play) {
      const { b: g } = findBuild(b.dataset.play);
      status(`Starting ${g.title} (${consoleOf(g.console).label})…`); b.disabled = true;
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
  document.addEventListener('keydown', (e) => { if (e.key === 'Escape') { if (view && !$('hb-search').value) { view = null; render(); } else goToGame(); } if (e.key === '/' && document.activeElement !== $('hb-search')) { e.preventDefault(); $('hb-search').focus(); } });

  (async () => {
    try { manifest = await (await fetch('library/library.json', { cache: 'no-cache' })).json(); }
    catch { status('The library list is missing from this build.'); return; }
    render(); await refresh();
  })();
})();
