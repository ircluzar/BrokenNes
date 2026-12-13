// The desktop's backgrounds in Lite (Config > Backgrounds). C# (Shared/IdleBackground.razor) runs the SAME generators the
// desktop draws through Direct2D (Windows/NesEmulator/backgrounds/*Pixels.cs) and hands us their BGRA pixels; we scale them
// into the #bn-bg canvas behind the game picture, over black at the generator's opacity, like the desktop.
window.liteBg = (function () {
  let small = null, sctx = null, img = null;
  function draw(bytes, w, h, opacity) {
    const c = document.getElementById('bn-bg');
    if (!c || !bytes) return false;
    if (!small || small.width !== w || small.height !== h) {
      small = document.createElement('canvas'); small.width = w; small.height = h;
      sctx = small.getContext('2d'); img = sctx.createImageData(w, h);
    }
    const d = img.data, n = w * h * 4;
    for (let i = 0; i < n; i += 4) { d[i] = bytes[i + 2]; d[i + 1] = bytes[i + 1]; d[i + 2] = bytes[i]; d[i + 3] = 255; }   // BGRA -> RGBA
    sctx.putImageData(img, 0, 0);
    const r = c.getBoundingClientRect();
    const cw = Math.max(1, Math.round(r.width)), ch = Math.max(1, Math.round(r.height));
    if (c.width !== cw || c.height !== ch) { c.width = cw; c.height = ch; }
    const ctx = c.getContext('2d');
    ctx.imageSmoothingEnabled = false;
    ctx.globalAlpha = 1; ctx.fillStyle = '#000'; ctx.fillRect(0, 0, cw, ch);
    ctx.globalAlpha = opacity; ctx.drawImage(small, 0, 0, cw, ch); ctx.globalAlpha = 1;
    c.dataset.bg = c.dataset.shown || c.dataset.want || '';
    return true;
  }
  function get(key, def) { try { return localStorage.getItem(key) ?? def; } catch { return def; } }
  function set(key, v) { try { localStorage.setItem(key, v); } catch { } return v; }
  return { draw, get, set };
})();
