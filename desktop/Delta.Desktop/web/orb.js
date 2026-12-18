// Delta itself, in its own see-through window: draws the shapes (shapes.js, the website's file), and the small one by the
// clock. The app says what Delta is doing, where the mouse is and how loud it is; this says when it's clicked or dragged.
import { createNetwork } from './shapes.js';

const host = chrome.webview;
const tell = message => host.postMessage(message);
const canvas = document.getElementById('delta'), view = canvas.getContext('2d');
const GROUND = [12, 16, 36];   // the website's dark

const source = document.createElement('canvas');
source.width = source.height = 256;
const net = createNetwork(source, { size: 'corner' });
const small = document.createElement('canvas');
small.width = small.height = 96;
const icon = createNetwork(small, { size: 'taskbar' });
const shade = document.createElement('canvas'), tray = document.createElement('canvas');

let state = 'rest', settings = { background: false, move: false, lightTaskbar: false, icon: 16 };
let now = 0, last = 0, visible = true, running = 0, later = 0, edge = 0;
let look = [0, 0], aim = [0, 0], lookedAt = -9, blinkAt = -9, nextBlink = 3;

const reduced = matchMedia('(prefers-reduced-motion: reduce)');
const still = () => reduced.matches && !settings.move;

// ---- drawing ------------------------------------------------------------------------------------------------

function ground(c, px, from, solid) {
  const g = c.createRadialGradient(px / 2, px / 2, px * .3, px / 2, px / 2, px * .5);
  g.addColorStop(0, `rgba(${GROUND},${solid})`);
  g.addColorStop(from, `rgba(${GROUND},${solid})`);
  g.addColorStop(1, `rgba(${GROUND},0)`);
  c.fillStyle = g;
  c.fillRect(0, 0, px, px);
}

function draw() {
  const px = Math.round(canvas.clientWidth * devicePixelRatio);
  if (!px) return;
  if (canvas.width !== px) canvas.width = canvas.height = px;
  // Only "can't connect" gets an edge, a thin one: its gray would be lost on a white window.
  const want = state === 'offline' && !settings.background ? 1 : 0;
  edge = still() ? want : edge + (want - edge) * .06;
  if (edge > .02) {
    net.render(true);
    if (shade.width !== source.width) shade.width = shade.height = source.width;
    const s = shade.getContext('2d');
    s.globalCompositeOperation = 'copy';
    s.drawImage(source, 0, 0);
    s.globalCompositeOperation = 'source-in';
    s.fillStyle = `rgb(${GROUND})`;
    s.fillRect(0, 0, shade.width, shade.width);
  }
  net.render();
  view.clearRect(0, 0, px, px);
  view.imageSmoothingQuality = 'high';
  if (settings.background) ground(view, px, .86, .93);
  if (edge > .02) {
    view.globalAlpha = edge * .8;
    for (let i = 0; i < 8; i++) view.drawImage(shade, Math.cos(i * Math.PI / 4) * px * .0042, Math.sin(i * Math.PI / 4) * px * .0042, px, px);
    view.globalAlpha = 1;
  }
  view.drawImage(source, 0, 0, px, px);
}

function advance(dt) {
  now += dt;
  if (now > nextBlink) { blinkAt = now; nextBlink = now + 2.6 + Math.random() * 3.6; }
  // It watches the mouse, and looks around by itself when that's been lying still.
  if (state !== 'ready') aim = [0, 0];
  else if (now - lookedAt > 5) { const t = Math.floor(now / 2.6); aim = [Math.sin(t * 2.4) * .5, Math.sin(t * 4.1) * .3]; }
  look = aim;
  net.input(look, still() ? 0 : Math.max(0, 1 - Math.abs(now - blinkAt - .11) / .11));
  net.advance(dt);
}

/** The next picture: at once, or later when little moves. (Asking for every frame would keep the computer at it 60 times a second.) */
function next() {
  const wait = { rest: 60, offline: 60, ready: 18 }[state] ?? 0;
  if (wait) later = setTimeout(() => { running = requestAnimationFrame(frame); }, wait);
  else running = requestAnimationFrame(frame);
}

function frame(ms) {
  next();
  let dt = Math.min(.1, (ms - last) / 1000);
  last = ms;
  for (; dt > 0; dt -= 1 / 60) advance(Math.min(dt, 1 / 60));
  draw();
}

/** Moving, or one picture of where it would have ended up. */
function run() {
  cancelAnimationFrame(running);
  clearTimeout(later);
  if (!visible) return;
  if (still()) {
    for (let i = 0; i < 260; i++) advance(1 / 60);
    draw();
  } else {
    last = performance.now();
    next();
  }
}

/** The one by the clock: a still picture, drawn again when the state changes. */
function drawIcon() {
  icon.setState(state);
  for (let i = 0; i < 260; i++) { icon.input([0, 0], 0); icon.advance(1 / 60); }
  icon.render();
  const px = settings.icon;
  tray.width = tray.height = px;
  const c = tray.getContext('2d');
  c.imageSmoothingQuality = 'high';
  if (settings.lightTaskbar) ground(c, px, .8, .95);
  c.drawImage(small, 0, 0, px, px);
  tell({ type: 'icon', png: tray.toDataURL('image/png').split(',')[1] });
}

// ---- the app says ----------------------------------------------------------------------------------------------

host.addEventListener('message', ({ data: m }) => {
  if (m.type === 'state') {
    state = m.state;
    net.hear(null);
    net.setState(state);
    nextBlink = now + 3;
    run();
    drawIcon();
  } else if (m.type === 'level') net.hear(m.value);
  else if (m.type === 'look') {
    const far = Math.hypot(m.x, m.y) || 1, reach = Math.min(1, far / .55);
    aim = [m.x / far * reach, m.y / far * reach];
    lookedAt = now;
  } else if (m.type === 'visible') { visible = m.on; run(); }
  else if (m.type === 'settings') { settings = m; run(); drawIcon(); }
});
reduced.addEventListener('change', run);
addEventListener('resize', () => { if (visible) draw(); });

// ---- the mouse ----------------------------------------------------------------------------------------------------

let pressed = null;
addEventListener('pointerdown', e => { if (e.button === 0) pressed = { x: e.screenX, y: e.screenY }; });
addEventListener('pointermove', e => {
  if (!pressed || Math.hypot(e.screenX - pressed.x, e.screenY - pressed.y) < 5) return;
  pressed = null;
  tell({ type: 'grab' });   // the app moves the window until the button is up
});
addEventListener('pointerup', e => { if (e.button === 0 && pressed) { pressed = null; tell({ type: 'click' }); } });
addEventListener('pointercancel', () => { pressed = null; });
addEventListener('contextmenu', e => { e.preventDefault(); tell({ type: 'menu' }); });

net.setState(state);
tell({ type: 'loaded' });
