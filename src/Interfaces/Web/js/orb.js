// Delta on the website: the orb from docs/design/delta-shapes.html, which changes shape (docs/design/README.md, "Its
// shapes"), drawn by shapes.js as the desktop app draws it. Wrapped so a page can make one and tell it what Delta is doing in
// the chat's words: createOrb(canvas).setState('thinking'). Each size has a network of its own, so fit() picks the one for the
// size it's shown at.
import { createNetwork } from './shapes.js';

/** The chat's states, in the shapes Delta has: the same as the desktop app's panel (panel.js). */
const SHAPE = { idle: 'ready', listening: 'listening', thinking: 'thinking', speaking: 'speaking', happy: 'done', asking: 'needs', concerned: 'needs', error: 'needs', offline: 'offline' };
/** The network for a size on screen (CSS pixels): 'full' 170 and up, 'corner' 70 to 170, 'watch' 34 to 70, 'taskbar' below. */
const sizeFor = px => px >= 170 ? 'full' : px >= 70 ? 'corner' : px >= 34 ? 'watch' : 'taskbar';

export function createOrb(canvas) {
  const still = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const nets = {};
  let painter = null, size = 'full', net = null, state = 'idle', back = 0;
  let now = 0, seen = { x: 0, y: 0, at: -99 }, nextBlink = 3, blinkAt = -9;

  /** This size's network, made the first time it's needed, all drawing with the canvas's one painter. */
  function use(want) {
    size = want;
    const fresh = !nets[want];
    net = nets[want] ??= createNetwork(canvas, { size: want, paint: painter });
    painter ??= net.painter;
    net.hear(null);
    net.setState(SHAPE[state] ?? 'ready');
    // A network seen for the first time arrives already in its shape, not building it from the resting orb.
    if (fresh) for (let i = 0; i < 150; i++) advance(1 / 60);
  }

  // ---- motion ---------------------------------------------------------------------------------------------------------

  /** Where it looks: at the pointer while that's moving, otherwise around by itself while it's looking at you. */
  function gaze() {
    if (now - seen.at < 5) {
      const r = canvas.getBoundingClientRect(), dx = seen.x - r.left - r.width / 2, dy = seen.y - r.top - r.height / 2, d = Math.hypot(dx, dy) || 1, f = Math.min(1, d / ((r.width || 1) * .55));
      return [dx / d * f, dy / d * f];
    }
    if (SHAPE[state] !== 'ready') return [0, 0];
    const t = Math.floor(now / 2.6);
    return [Math.sin(t * 2.4) * .5, Math.sin(t * 4.1) * .3];
  }
  function advance(dt) {
    now += dt;
    if (now > nextBlink) { blinkAt = now; nextBlink = now + 2.6 + Math.random() * 3.6; }
    net.input(gaze(), still ? 0 : Math.max(0, 1 - Math.abs(now - blinkAt - .11) / .11));
    net.advance(dt);
  }
  addEventListener('pointermove', e => { if (running) seen = { x: e.clientX, y: e.clientY, at: now }; }, { passive: true });

  /** Reduced motion: one picture of where it would have ended up. */
  function hold() {
    for (let i = 0; i < 260; i++) advance(1 / 60);
    net.render();
  }

  // ---- running ----------------------------------------------------------------------------------------------------------
  // wanted: the page wants it animating (it's on screen); running: a frame loop is going. 60 frames a second when it's big,
  // 30 when it's small (a 120 Hz screen would otherwise draw it twice as often for nothing). chain: which frame loop is the
  // live one (an older loop still waiting on its frame ends there), so a stalled loop can be restarted without ever drawing
  // twice a frame.
  let last = 0, running = false, wanted = false, cost = 0, chain = 0, drawnAt = 0;
  function frame(ms, id) {
    if (!running || id !== chain) return;
    requestAnimationFrame(t => frame(t, id));
    drawnAt = performance.now();
    if (ms - last < (size === 'full' ? 1000 / 60 : 1000 / 30) - 2) return;
    let dt = Math.min(.1, (ms - last) / 1000);
    last = ms;
    const began = performance.now();
    for (; dt > 0; dt -= 1 / 60) advance(Math.min(dt, 1 / 60));
    net.render();
    cost += (performance.now() - began - cost) * .1;
  }
  function run() {
    if (running || !wanted || document.hidden) return;
    if (still) { hold(); return; }
    running = true;
    last = performance.now();
    drawnAt = performance.now();
    const id = ++chain;
    requestAnimationFrame(t => frame(t, id));
  }
  document.addEventListener('visibilitychange', () => { if (document.hidden) running = false; else run(); });
  // Off screen (scrolled away): no drawing. Reports come in batches: the last one is how it is now.
  new IntersectionObserver(entries => { if (entries.at(-1).isIntersecting) run(); else running = false; }).observe(canvas);

  // Asked to start while it thinks it's running but no frame has come for a while (the page was moved or resized under
  // it): start a fresh loop.
  function start() {
    wanted = true;
    if (running && performance.now() - drawnAt > 400) running = false;
    run();
  }

  use(size);
  start();

  return {
    /** It asks: a reply that ends in a question shows "needs you". */
    asks: true,
    setState(s) {
      clearTimeout(back);
      if (s !== state) { state = s; net.hear(null); net.setState(SHAPE[s] ?? 'ready'); nextBlink = now + 3; }
      // Done is a moment; then it's back to looking at you.
      if (s === 'happy') back = setTimeout(() => this.setState('idle'), 3500);
      if (still) hold();
    },
    get state() { return state; },
    /** A few more words written: the wave moves with them, since there's no voice to go by. */
    piece() { net.hear(.45 + Math.random() * .55); },
    /** Average script time of a frame (ms) and how it's drawn ("webgl" or "2d"). */
    get cost() { return { ms: +cost.toFixed(2), painter: painter.kind }; },
    stop() { wanted = false; running = false; },
    start,
    /**
     * Draws at the size it's shown (CSS pixels, ×2 at most for sharp screens), with that size's network. Resizing a canvas
     * wipes it, so a still one (reduced motion) is drawn again at once.
     */
    fit(cssPx) {
      if (cssPx <= 0) return;
      if (sizeFor(cssPx) !== size) use(sizeFor(cssPx));
      const px = Math.min(400, Math.round(cssPx * Math.min(2, devicePixelRatio || 1)));
      if (canvas.width !== px || canvas.height !== px) { canvas.width = canvas.height = px; }
      if (still && wanted) hold();
      else if (!running) net.render();
    },
  };
}
