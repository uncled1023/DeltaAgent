// Delta's look: the orb from docs/design/delta-shapes.html, which changes shape (docs/design/README.md, "Its shapes"). Drawn
// by the website (orb.js) and the desktop app, which carries a copy of this file; the phone has a port (DeltaNetwork.cs).
//
// Delta as a network that rebuilds itself. A shape is a graph: neurons and the links between them. To change shape,
// neurons already there travel to the nearest place that needs one, missing ones split off a neighbor, spare ones are
// absorbed, and links are cut and grown one by one. Nothing is masked or bent: a gap is a place with no neurons or links.
//
// size: 'full' (170 px and up), 'corner' (70 to 170), 'watch' (34 to 70) or 'taskbar' (below that). Each has a network of its
// own, with fewer neurons and heavier lines; nothing is scaled down. paint: share one painter between several networks.
export function createNetwork(canvas, { size = 'full', paint = null } = {}) {
  const LOOK = {   // neurons in the shell, middle and core; radius; line core and halo (width, strength); neuron size; whiteness
    full:    { shell: 96, mid: 36, core: 28, R: .3,  line: [.0016, .38], halo: [.007, .11], dot: .0055, white: .25, bloom: 1, rings: 7, tube: .215, step: .15 },
    corner:  { shell: 52, mid: 14, core: 12, R: .35, line: [.0044, .5],  halo: [.014, .13], dot: .0095, white: .32, bloom: 1, rings: 6, tube: .235, step: .21 },
    watch:   { shell: 20, mid: 0,  core: 4,  R: .41, line: [.017, .85],  halo: [.045, .16], dot: .024,  white: .42, bloom: .3 },
    taskbar: { shell: 9,  mid: 0,  core: 1,  R: .43, line: [.042, 1],    halo: [.09, .16],  dot: .042,  white: .48, bloom: .5 },
  }[size], few = size === 'watch' || size === 'taskbar', flat = size === 'taskbar';
  const PAL = {
    rest:      ['#3b5bdb', '#7048e8', '#1098ad', '#ae3ec9'], ready: ['#3b5bdb', '#7048e8', '#1098ad', '#ae3ec9'],
    listening: ['#0b7285', '#1098ad', '#3b5bdb', '#0ca678'], thinking: ['#6741d9', '#9c36b5', '#d6336c', '#4263eb'],
    speaking:  ['#364fc7', '#1c7ed6', '#7048e8', '#0c8599'], done: ['#087f5b', '#0ca678', '#1098ad', '#5c940d'],
    needs:     ['#d9480f', '#f08c00', '#fab005', '#e8590c'], offline: ['#495057', '#868e96', '#adb5bd', '#6c757d'],
  };
  const WHITE = [255, 255, 255];
  const hex = c => [1, 3, 5].map(i => parseInt(c.substr(i, 2), 16));
  const mix = (a, b, k) => a.map((v, i) => v + (b[i] - v) * k);
  const rgba = (c, a) => `rgba(${c[0] | 0},${c[1] | 0},${c[2] | 0},${a})`;
  const seeded = s => () => (s = (s * 16807) % 2147483647) / 2147483647;
  const rand = seeded(11);
  const clamp = (x, a, b) => Math.max(a, Math.min(b, x));
  const smooth = f => f * f * (3 - 2 * f);
  const len = v => Math.hypot(v[0], v[1], v[2]);
  const dist = (a, b) => Math.hypot(a[0] - b[0], a[1] - b[1], a[2] - b[2]);
  const unit = v => { const l = len(v) || 1; return [v[0] / l, v[1] / l, v[2] / l]; };
  const lerp = (a, b, f) => [a[0] + (b[0] - a[0]) * f, a[1] + (b[1] - a[1]) * f, a[2] + (b[2] - a[2]) * f];

  // ---------- shapes: { pts, edges: [a, b], order: 0..1 when each neuron moves, lid } ----------
  // Today's orb is where everything starts: an outer shell, a middle one, and a loose core.
  const fib = (n, r) => Array.from({ length: n }, (_, i) => { const y = 1 - i / (n - 1) * 2, q = Math.sqrt(1 - y * y), t = Math.PI * (3 - Math.sqrt(5)) * i; return [Math.cos(t) * q * r, y * r, Math.sin(t) * q * r]; });
  const ball = (rnd, n, r0, r1) => { const p = []; while (p.length < n) { const v = [rnd() * 2 - 1, rnd() * 2 - 1, rnd() * 2 - 1], d = len(v); if (d > 1 || d < .05) continue; const r = r0 + (r1 - r0) * Math.cbrt(rnd()); p.push(v.map(x => x / d * r)); } return p; };
  /** Each neuron links to its nearest three, as in today's orb, unless something is in the way. */
  function nearest(pts, reach = .62 * Math.sqrt(96 / LOOK.shell), ok = () => true) {
    const edges = [];
    pts.forEach((p, i) => pts.map((q, j) => [dist(p, q), j]).filter(([d, j]) => j !== i && d < reach && d > .001).sort((a, b) => a[0] - b[0]).slice(0, 3).forEach(([, j]) => { if (ok(p, pts[j])) edges.push([i, j]); }));
    return edges;
  }
  /** One network, always: any piece that isn't joined to the rest gets a link to its nearest neighbor outside the piece. */
  function join(pts, edges) {
    const up = pts.map((_, i) => i), root = i => { while (up[i] !== i) i = up[i] = up[up[i]]; return i; };
    edges.forEach(([a, b]) => { up[root(a)] = root(b); });
    for (;;) {
      const home = root(0); let best = null;
      for (let i = 0; i < pts.length; i++) if (root(i) === home) for (let j = 0; j < pts.length; j++) if (root(j) !== home) { const d = dist(pts[i], pts[j]); if (!best || d < best[0]) best = [d, i, j]; }
      if (!best) return edges;
      edges.push([best[1], best[2]]); up[root(best[2])] = home;
    }
  }
  const layered = (pts, edges, more) => ({ ...tidy(pts, join(pts, edges), p => (1 - p[1]) / 2), turn: true, ...more });
  const orb = () => { const pts = [...fib(LOOK.shell, 1), ...(LOOK.mid ? fib(LOOK.mid, .62) : []), ...ball(seeded(7), LOOK.core, .1, .4)]; return layered(pts, nearest(pts)); };
  const broken = () => { const s = orb(), rnd = seeded(4); return { ...s, edges: s.edges.filter(() => rnd() < .6) }; };

  /**
   * The same orb with its front opened. The outer shell draws back to a ring; from each neuron on the ring a branch runs
   * inward, forks, and ends on the middle shell; some go on to the core, which you see through the opening.
   */
  function eye(seed, wide, count) {
    const rnd = seeded(seed), at = (th, a, r) => [Math.sin(th) * Math.cos(a) * r, Math.sin(th) * Math.sin(a) * r, Math.cos(th) * r], theta = p => Math.acos(clamp(p[2] / (len(p) || 1), -1, 1));
    const lip = wide + .3, inner = wide + .06, pts = [], edges = [], lid = new Map(), add = (p, f) => { if (f !== undefined) lid.set(pts.length, f); return pts.push(p) - 1; };
    const outer = fib(LOOK.shell, 1).filter(p => theta(p) > lip + .1).map(p => add(p)), mid = fib(LOOK.mid, .62).filter(p => theta(p) > inner + .12).map(p => add(p)), core = ball(seeded(7), LOOK.core, .1, .4).map(p => add([p[0] * .5, p[1] * .5, p[2] * .6 - .12]));
    const block = (a, b) => ![.2, .4, .6, .8].some(f => { const m = lerp(a, b, f), r = len(m); return r > .5 && m[2] > 0 && theta(m) < inner + (r - .62) / .38 * (lip - inner) - .02; });
    edges.push(...nearest(pts, undefined, block));
    const closest = (i, list, n) => [...list].sort((a, b) => dist(pts[a], pts[i]) - dist(pts[b], pts[i])).slice(0, n);
    const ring = [], tips = [];
    for (let i = 0; i < count; i++) {
      const a = (i + (rnd() - .5) * .55) / count * 6.2832, root = add(at(lip + (rnd() - .5) * .09, a, 1), 0); ring.push(root);
      closest(root, outer, 2).forEach(j => edges.push([root, j]));
      const bend = (rnd() - .5) * .12, knee = .35 + rnd() * .2, down = (f, w) => at(lip + (inner - lip) * f, a + bend * f + w, 1 - .38 * f), j = add(down(knee, 0), knee); edges.push([root, j]);
      for (const way of rnd() < .6 ? [-1, 1] : [0]) {
        const end = rnd() < .25 ? .78 : 1, w = way * 6.2832 / count * .27; let from = j;
        for (const f of [knee + (end - knee) * .5, end]) { const me = add(down(f, w * Math.min(1, f * 1.3) + (rnd() - .5) * .03), f); edges.push([from, me]); from = me; }
        tips.push(from); closest(from, mid, 1).forEach(k => edges.push([from, k]));
        if (rnd() < .07) edges.push([from, closest(from, core, 1)[0]]);
      }
    }
    ring.forEach((a, i) => { if (rnd() < .75) edges.push([a, ring[(i + 1) % count]]); });
    const s = layered(pts, edges, { eyes: true, pupil: inner });
    s.order = pts.map(p => clamp(dist(p, [0, 0, 1]) / 2, 0, 1)); s.lid = pts.map((p, i) => lid.has(i) ? { th: 1, f: lid.get(i) } : null);
    return s;
  }
  /** Sound: the shell stays as it is, and what's inside strings itself into strands across the middle, tied to the shell at both ends. */
  function sound() {
    const full = size === 'full', pts = fib(LOOK.shell, 1), shell = pts.length, edges = nearest(pts), wave = new Map(), L = full ? 27 : 21, rows = [];
    for (let s = 0; s < (full ? 4 : 3); s++) {
      rows.push(Array.from({ length: L }, (_, i) => { const x = (i / (L - 1) * 2 - 1) * .84, me = pts.push([x, 0, (s - 1.5) * .13 * (1 - x * x)]) - 1; wave.set(me, { x: x / .84, s }); if (i) edges.push([me, me - 1]); return me; }));
      for (const end of [rows[s][0], rows[s][L - 1]]) [...Array(shell).keys()].sort((a, b) => dist(pts[a], pts[end]) - dist(pts[b], pts[end])).slice(s, s + 2).forEach(j => edges.push([end, j]));
      if (s) for (let i = s % 2 + 1; i < L; i += 3) edges.push([rows[s][i], rows[s - 1][i]]);
    }
    const out = layered(pts, edges, { sound: true });
    out.wave = pts.map((_, i) => wave.get(i) ?? null); out.order = pts.map((p, i) => wave.has(i) ? Math.abs(p[0]) * .5 : .3 + (p[1] + 1) * .2);
    return out;
  }
  /** Today's two crystals. */
  function crystal(cube) {
    const rnd = seeded(7), p = [], E = size === 'full' ? 8 : 5, all = size === 'full' ? 160 : 78;
    if (cube) { for (let i = 0; i < 5; i++) for (let j = 0; j < 5; j++) for (let k = 0; k < 5; k++) if ([i, j, k].filter(x => x === 0 || x === 4).length >= 2 || (i + j + k) % 3 === 0) p.push([i, j, k].map(x => (x / 2 - 1) * .68)); p.push(...ball(rnd, Math.max(0, all - p.length), .05, .45)); }
    else { const V = [[1, 0, 0], [-1, 0, 0], [0, 1, 0], [0, -1, 0], [0, 0, 1], [0, 0, -1]]; V.forEach((a, i) => V.slice(i + 1).forEach(b => { if (Math.abs(a[0] * b[0] + a[1] * b[1] + a[2] * b[2]) < .1) for (let k = 0; k < E; k++) p.push(lerp(a, b, k / E)); })); V.forEach(v => { for (let k = 1; k <= E - 2; k++) p.push(v.map(x => x * k / (E - 1))); }); p.push(...ball(rnd, Math.max(0, all - p.length), .1, .55)); }
    return { ...layered(p, nearest(p, .62)), turn: false };
  }
  function tidy(pts, edges, order) {
    const seen = new Set(), e = edges.filter(([a, b]) => { const k = Math.min(a, b) + '-' + Math.max(a, b); return a !== b && !seen.has(k) && seen.add(k); });
    return { pts, edges: e, order: pts.map((p, i) => clamp(order(p, i), 0, 1)), lid: pts.map(() => null) };
  }
  function walk(path) {
    const seg = path.slice(1).map((b, i) => Math.hypot(b[0] - path[i][0], b[1] - path[i][1])), total = seg.reduce((a, b) => a + b, 0);
    const at = d => { d = clamp(d, 0, total); let j = 0; while (j < seg.length - 1 && d > seg[j]) d -= seg[j++]; const f = d / seg[j], a = path[j], b = path[j + 1]; return [a[0] + (b[0] - a[0]) * f, a[1] + (b[1] - a[1]) * f]; };
    return { total, at, side: d => { const a = at(d - .13), b = at(d + .13), l = Math.hypot(b[0] - a[0], b[1] - a[1]) || 1; return [-(b[1] - a[1]) / l, (b[0] - a[0]) / l]; } };
  }
  /** A stroke grown along a path: a tube of linked rings, so a sign is still a piece of network. */
  function stroke(path, r, step, dot) {
    const pts = [], edges = [], S = LOOK.rings, way = walk(path), n = Math.round(way.total / step);
    for (let i = 0; i <= n; i++) {
      const d = i / n * way.total, [x, y] = way.at(d), [nx, ny] = way.side(d), w = r * (i === 0 || i === n ? .6 : 1);
      for (let k = 0; k < S; k++) { const t = (k + (i % 2) / 2) / S * 6.2832; pts.push([x + nx * Math.cos(t) * w, y + ny * Math.cos(t) * w, Math.sin(t) * w]); const me = i * S + k; edges.push([me, i * S + (k + 1) % S]); if (i) edges.push([me, me - S], [me, (i - 1) * S + (k + (i % 2 ? 1 : S - 1)) % S]); }
    }
    const spine = [], walls = pts.length;
    for (let i = 1; i < n; i += 2) { const m = [0, 0, 0]; for (let k = 0; k < S; k++) for (let c = 0; c < 3; c++) m[c] += pts[i * S + k][c] / S; const me = pts.push(m) - 1; if (spine.length) edges.push([me, spine.at(-1)]); edges.push([me, i * S + i % S], [me, i * S + (i + 2) % S]); spine.push(me); }
    const main = pts.length;
    if (dot) { const b = [...fib(size === 'full' ? 18 : 10, dot.r), ...fib(size === 'full' ? 6 : 3, dot.r * .4)].map(p => [p[0] + dot.x, p[1] + dot.y, p[2]]), at = pts.length; pts.push(...b); nearest(b, .5).forEach(([x, y]) => edges.push([x + at, y + at])); }
    return { ...tidy(pts, edges, (p, i) => i < walls ? i / walls * .85 : i < main ? (i - walls) / (main - walls) * .85 : 1), sign: true };
  }
  // ---------- the two smallest sizes: every neuron placed by hand ----------
  /** The globe becomes a ring of neurons facing you in the taskbar; on the watch it's still round. */
  const ring = (n, r, turn = 0) => Array.from({ length: n }, (_, i) => { const a = (i / n + turn) * 6.2832 - 1.5708; return [Math.cos(a) * r, Math.sin(a) * r, 0]; });
  const loop = (from, n) => Array.from({ length: n }, (_, i) => [from + i, from + (i + 1) % n]);
  const small = {
    orb: () => { if (!flat) return orb(); const n = LOOK.shell; return { ...tidy([...ring(n, 1), [.2, .14, 0], [-.3, -.22, 0]], [...loop(0, n), [n, n + 1], [2, n], [4, n], [6, n + 1], [8, n + 1], [0, n]], p => (1 - p[1]) / 2), front: true }; },
    eye: () => {
      const n = flat ? 9 : 12, lip = flat ? 1 : .86, pts = [...ring(n, lip), ...ring(n, flat ? .58 : .5)], edges = [...loop(0, n), ...ring(n, 1).map((_, i) => [i, i + n])];
      if (!flat) { pts.forEach((p, i) => { p[2] = i < n ? .5 : .3; }); const back = fib(LOOK.shell, 1).filter(p => p[2] < .3), at = pts.length; pts.push(...back); nearest(back).forEach(([a, b]) => edges.push([a + at, b + at])); for (let i = 0; i < n; i++) edges.push([i, at + back.map((p, j) => [dist(p, pts[i]), j]).sort((a, b) => a[0] - b[0])[0][1]]); }
      const c = pts.push([0, 0, 0]) - 1; edges.push([c, n + 4]);
      const s = { ...tidy(pts, edges, p => Math.hypot(p[0], p[1]) / 1.2), eyes: true, pupil: .4, front: true }; s.lid = pts.map((_, i) => i >= n && i < 2 * n ? { f: flat ? .5 : .8 } : null); return s;
    },
    sound: () => {
      const base = flat ? ring(LOOK.shell, 1, .25) : fib(LOOK.shell, 1), m = base.length, pts = [...base], edges = flat ? loop(0, m) : nearest(base), L = flat ? 9 : 15, wave = new Map();
      for (let i = 0; i < L; i++) { const x = (i / (L - 1) * 2 - 1) * (flat ? .8 : .86), me = pts.push([x, 0, 0]) - 1; wave.set(me, { x: x / .86, s: 0 }); if (i) edges.push([me, me - 1]); }
      for (const e of [m, m + L - 1]) edges.push([e, base.map((p, j) => [dist(p, pts[e]), j]).sort((a, b) => a[0] - b[0])[0][1]]);
      const s = { ...tidy(pts, edges, p => Math.abs(p[0])), sound: true, front: true }; s.wave = pts.map((_, i) => wave.get(i) ?? null); return s;
    },
    crystal: cube => {
      if (flat) return cube ? { ...tidy([...ring(6, .95), [0, 0, 0]], [...loop(0, 6), [1, 6], [3, 6], [5, 6]], p => (p[1] + 1) / 2), front: true } : { ...tidy([[0, -1.05, 0], [.86, 0, 0], [0, 1.05, 0], [-.86, 0, 0], [.26, 0, 0]], [[0, 1], [1, 2], [2, 3], [3, 0], [0, 4], [2, 4], [1, 4], [3, 4]], p => (p[1] + 1) / 2), front: true };
      const V = cube ? [-1, 1].flatMap(x => [-1, 1].flatMap(y => [-1, 1].map(z => [x * .62, y * .62, z * .62]))) : [[1, 0, 0], [-1, 0, 0], [0, 1.08, 0], [0, -1.08, 0], [0, 0, 1], [0, 0, -1]], pts = [...V], edges = [], side = cube ? 1.3 : 1.5;
      V.forEach((a, i) => V.forEach((b, j) => { if (j > i && dist(a, b) < side) { const m = pts.push(lerp(a, b, .5)) - 1; edges.push([i, m], [m, j]); } })); const c = pts.push([0, 0, 0]) - 1; V.forEach((_, i) => { if (!cube || i % 3 === 0) edges.push([i, c]); });
      return { ...tidy(pts, edges, p => (p[1] + 1.1) / 2.2) };
    },
    /** A sign: two rails of neurons laced together on the watch, one heavy line of them in the taskbar. */
    sign: (path, n, dot) => {
      const way = walk(path), pts = [], edges = [];
      for (let i = 0; i < n; i++) {
        const d = i / (n - 1) * way.total, [x, y] = way.at(d), [nx, ny] = way.side(d);
        if (flat) { pts.push([x, y, 0]); if (i) edges.push([i, i - 1]); continue; }
        for (const s of [-1, 1]) pts.push([x + nx * s * .155, y + ny * s * .155, 0]);
        edges.push([2 * i, 2 * i + 1]); if (i) edges.push([2 * i, 2 * i - 2], [2 * i + 1, 2 * i - 1], i % 2 ? [2 * i, 2 * i - 1] : [2 * i + 1, 2 * i - 2]);
      }
      if (dot) { const at = pts.length; if (flat) pts.push(dot); else { pts.push(...ring(4, .17).map(p => [p[0] + dot[0], p[1] + dot[1], 0])); edges.push(...loop(at, 4), [at, at + 2]); } }
      return { ...tidy(pts, edges, (p, i) => i / pts.length), sign: true, bold: true };
    },
    broken: () => { if (!flat) return broken(); const s = small.orb(); return { ...s, edges: s.edges.filter(([a, b]) => ![1, 4, 5, 8].includes(a) && b !== 10) }; },
  };
  const arc = Array.from({ length: 20 }, (_, i) => { const t = -Math.PI * 1.03 + i / 19 * Math.PI * 1.4; return [Math.cos(t) * .5, Math.sin(t) * .46 - .42]; });
  const MAKE = few ? {
    rest: small.orb, ready: small.eye, sound: small.sound, thinking: () => small.crystal(false), thinking2: () => small.crystal(true), offline: small.broken,
    done:  () => small.sign([[-.82, .08], [-.26, .64], [.86, -.6]], flat ? 6 : 10),
    needs: () => small.sign([...arc.map(([x, y]) => [x * 1.16, y * 1.06]), [.04, .14], [0, .36]], flat ? 9 : 13, [0, .92, 0]),
  } : {
    rest:      orb,
    ready:     () => eye(3, .5, size === 'full' ? 26 : 16),
    sound,
    thinking:  () => crystal(false),
    thinking2: () => crystal(true),
    done:      () => stroke([[-.8, .06], [-.24, .62], [.84, -.6]], LOOK.tube, LOOK.step),
    needs:     () => stroke([...arc, [.04, .16], [0, .4]], LOOK.tube - .01, LOOK.step, { x: 0, y: .95, r: .225 }),
    offline:   broken,
  };
  const SH = {}, shapeOf = n => SH[n] ??= MAKE[n]();

  // ---------- the living network ----------
  let now = 0, state = 'rest', shape = null, cols = PAL.rest.map(hex), yaw = 0, pitch = .3, crystalAt = 0, env = 0, inflow = 0, heard = null, syl = { next: 0, to: 0 }, gaze = [0, 0], blink = 0, settled = 0;
  const hist = new Array(60).fill(0);
  let nodes = [], links = [], pulses = [], twigs = [];
  const node = (p, hue) => ({ p: [...p], v: p, from: p, to: p, t0: -9, dur: 1, size: few ? 1 : .65 + rand() * .7, hue: hue ?? (rand() * 4) | 0, grow: 1, born: -9, parent: null, gone: false, wave: null, amp: 0, inward: 0, flash: 0, rim: 0, lid: null, phase: rand() * 6.28, depth: .6 + rand() * .6 });

  function become(name) {
    if (name === shape) return;
    const first = !shape, S = shapeOf(name), wasGlobe = !!SH[shape]?.turn; shape = name;
    if (first) { nodes = S.pts.map(p => node(p)); links = S.edges.map(([a, b]) => ({ a: nodes[a], b: nodes[b], g: 1, t0: -9, cut: 0 })); nodes.forEach((n, i) => { n.lid = S.lid[i]; n.rim = 0; }); return; }
    const alive = nodes.filter(n => !n.gone), free = new Set(alive), took = new Array(S.pts.length), long = S.sign ? 1.5 : 1.15;
    // 1. whoever is nearest goes: the outline of an opening picks first, because it matters most
    const turnOrder = S.pts.map((_, i) => i).sort((a, b) => (S.lid[a] ? 0 : 1) - (S.lid[b] ? 0 : 1) || S.order[a] - S.order[b]);
    for (const i of turnOrder) {
      let best = null, bd = S.turn && wasGlobe ? .5 : 9; for (const n of free) { const d = dist(n.p, S.pts[i]); if (d < bd) { bd = d; best = n; } }
      if (best) { took[i] = best; free.delete(best); best.from = [...best.p]; best.to = S.pts[i]; best.t0 = now + S.order[i] * long * .8 + rand() * .12; best.dur = .55 + Math.min(1, bd) * .4 + rand() * .2; best.parent = null; }
    }
    // 2. places nobody reached: a neighbor splits, and the new neuron pushes out along the link between them
    const beside = S.pts.map(() => []); S.edges.forEach(([a, b]) => { beside[a].push(b); beside[b].push(a); });
    let left = S.pts.map((_, i) => i).filter(i => !took[i]);
    while (left.length) {
      const next = []; let grew = false;
      const ready = left.map(i => [i, beside[i].find(j => took[j])]);
      for (const [i, j] of ready) {
        if (j === undefined) { next.push(i); continue; }
        const from = took[j], n = node(from.p, from.hue); n.parent = from; n.from = from.to; n.to = S.pts[i]; n.t0 = Math.min(from.t0 + from.dur * .7, now + long + .5) + rand() * .12; n.dur = .4 + rand() * .25; n.grow = 0; n.born = n.t0; took[i] = n; nodes.push(n); grew = true;
      }
      if (!grew) { const i = next.shift(), from = alive[(rand() * alive.length) | 0], n = node(from.p, from.hue); n.to = S.pts[i]; n.t0 = now + .3; n.dur = .7; n.grow = 0; n.born = n.t0; took[i] = n; nodes.push(n); }
      left = next;
    }
    took.forEach((n, i) => { n.lid = S.lid[i]; n.isRim = !!S.lid[i]; n.waving = !!S.wave?.[i]; if (n.waving) n.wave = S.wave[i]; });
    // 3. neurons with nowhere to go are taken in by the nearest one that stays
    const stay = took.filter(n => n.grow === 1);
    for (const n of free) { let best = stay[0], bd = 99; for (const o of stay) { const d = dist(o.p, n.p); if (d < bd) { bd = d; best = o; } } n.gone = true; n.from = [...n.p]; n.into = best; n.t0 = now + rand() * .55; n.dur = .4 + rand() * .3; n.lid = null; n.isRim = false; n.waving = false; }
    // 4. links: the ones in both shapes stay, the rest are cut, new ones grow once both ends are nearly there
    const want = new Map(); S.edges.forEach(([a, b]) => want.set(took[a], (want.get(took[a]) ?? new Set()).add(took[b])));
    for (const l of links) { const w = want.get(l.a)?.has(l.b) ? [l.a, l.b] : want.get(l.b)?.has(l.a) ? [l.b, l.a] : null; if (w && !l.cut) want.get(w[0]).delete(w[1]); else if (!l.cut) l.cut = Math.max(now + .05, Math.max(l.a.t0 + l.a.dur * .6, l.b.t0 + l.b.dur * .6) - .1 + rand() * .3); }
    for (const [a, set] of want) for (const b of set) { const [x, y] = a.t0 + a.dur < b.t0 + b.dur ? [a, b] : [b, a], split = y.parent === x; links.push({ a: x, b: y, g: split ? 1 : 0, t0: split ? y.t0 : Math.max(x.t0 + x.dur, y.t0 + y.dur) - .5 + rand() * .3, cut: 0, dur: .22 + rand() * .2, split }); }
    settled = now + long + 1.4;
  }

  function fire(from, depth) {
    const out = links.filter(l => l.g > .95 && !l.cut && (l.a === from || l.b === from)); if (!out.length || pulses.length > 60) return;
    const l = out[(rand() * out.length) | 0]; pulses.push({ l, from, to: l.a === from ? l.b : l.a, t: 0, dur: .16 + rand() * .2, depth });
  }
  /** A feeler: a short new branch that grows out of the surface, forks, and is drawn back in. */
  function sprout(reach, toward) {
    const all = nodes.filter(n => !n.gone && n.grow > .9 && !n.isRim); if (!all.length || twigs.length > 46) return;
    let n = all[(rand() * all.length) | 0];
    if (toward) for (let i = 0; i < 7; i++) { const o = all[(rand() * all.length) | 0]; if (Math.abs(o.v[2] - .1) + Math.abs(o.v[1] + .1) * .3 < Math.abs(n.v[2] - .1) + Math.abs(n.v[1] + .1) * .3) n = o; }
    const j = () => (rand() - .5) * .9;
    twigs.push({ n, t: 0, dur: 1 + rand() * 1.1, len: reach * (.6 + rand() * .8), bend: [j(), j(), j()], fork: [[j(), j(), j()], [j(), j(), j()]] });
  }

  function step(dt) {
    if (state === 'speaking' || state === 'listening') { if (now >= syl.next) { if (rand() < .14) { syl.to = 0; syl.next = now + .22 + rand() * .25; } else { syl.to = .35 + .65 * rand(); syl.next = now + .12 + rand() * .16; } } } else syl.to = 0;
    const to = heard === null || (state !== 'speaking' && state !== 'listening') ? syl.to : heard;
    env += (to - env) * (to > env ? .4 : .16); hist.push(env); hist.shift();
    inflow += ((state === 'listening' ? 1 : 0) - inflow) * (1 - Math.exp(-5 * dt));
    const pal = PAL[state].map(hex); cols = cols.map((c, i) => mix(c, pal[i], .04));
    // it looks at you by turning: the openings are part of it, so all of it has to come round
    const S = SH[shape], faces = S.eyes || S.sign || S.sound || S.front;
    if (faces) { const want = gaze[0] * (S.sign || S.sound ? .3 : .62) + (S.sign ? .16 * Math.sin(now * .7) : 0), off = Math.atan2(Math.sin(want - yaw), Math.cos(want - yaw)); yaw += off * (1 - Math.exp(-4.5 * dt)); pitch += (gaze[1] * (S.sound ? -.25 : -.45) - pitch) * (1 - Math.exp(-4.5 * dt)); }
    else { yaw += dt * ({ rest: .2, thinking: .5, offline: .04 }[state] ?? .2); pitch += ((state === 'thinking' ? .56 : .38) - pitch) * (1 - Math.exp(-2 * dt)); }
    if (state === 'thinking' && now > crystalAt) { crystalAt = now + 3.6; become(shape === 'thinking' ? 'thinking2' : 'thinking'); }
    if (flat) { yaw = 0; pitch = 0; }
    const breath = 1 + (state === 'rest' ? .02 * Math.sin(now * 1.1) - .05 : .012 * Math.sin(now * 1.1));
    const cy = Math.cos(yaw), sy = Math.sin(yaw), cp = Math.cos(pitch), sp = Math.sin(pitch);
    for (const n of nodes) {
      let f = clamp((now - n.t0) / n.dur, 0, 1); const e = smooth(f);
      if (n.gone) { n.to = n.into.p; n.grow = 1 - e; }
      else if (n.grow < 1) { if (n.parent && f < 1) n.from = n.parent.p; n.grow = clamp((now - n.born) / .3, 0, 1); }
      const p = lerp(n.from, n.to, e);
      if (S.turn && f < 1) { const a = len(n.from), b = len(n.to); if (a > .6 && b > .6) { const l = len(p) || 1, r = (a + (b - a) * e) / l; p[0] *= r; p[1] *= r; p[2] *= r; } }   // crawl over the surface, not through it
      n.p = p; n.flash = Math.max(0, n.flash - dt * 1.8);
      let [x, y, z] = p;
      if (n.lid && S.pupil) {   // the branches draw in and let go, a little all the time, and almost shut to blink
        const r = len(p) || 1, th = Math.acos(clamp(z / r, -1, 1)), by = S.pupil * n.lid.f * (blink * .85 + .1 * Math.sin(now * .83) * Math.sin(now * .37 + 1) - .22 * env), to = Math.max(.01, th - by), q = Math.sin(to) / (Math.sin(th) || 1); x *= q; y *= q; z = Math.cos(to) * r;
      }
      n.amp += ((n.waving ? e : 0) - n.amp) * (1 - Math.exp(-6 * dt));
      if (n.wave && n.amp > .01) {   // your voice comes in from the edges, Delta's goes out from the middle
        const { x: at, s } = n.wave, far = Math.abs(at), back = hist.length - 1, out = hist[back - Math.round(far * 26)], inn = hist[back - Math.round((1 - far) * 26)], level = .1 + out * (1 - inflow) + inn * inflow * .8;
        const run = now * (9 * (1 - inflow) - 7 * inflow), shape = Math.sin(far * 8.5 - run + s * .9) * .72 + Math.sin(far * 17 - run * 1.6 + s * 2.1) * .36;
        y += shape * level * Math.pow(Math.cos(at * Math.PI / 2), .6) * (few ? .8 : .62 - s * .07) * n.amp;
      }
      const r = len([x, y, z]) || 1e-6, lat = Math.asin(clamp(y / r, -1, 1)), lon = Math.atan2(z, x), loud = S.turn && !few && state === 'speaking' ? hist[hist.length - 1 - Math.min(40, Math.round(r * 13))] : 0;
      const k = breath + (S.sign ? 0 : .022 * Math.sin(lon * 3 + lat * 2 - now * 1.4) * r) + (state === 'listening' ? .03 * Math.sin(now * 2.1 - (1 - r) * 2.4) : 0) + (n.isRim ? .35 : 1) * Math.pow(r, .8) * n.depth * (size === 'full' ? .17 : .08) * Math.pow(loud, .6);
      const drift = few ? .003 : .008; x = x * k + drift * Math.sin(now * .9 + n.phase); y = y * k + drift * Math.sin(now * 1.1 + n.phase * 2); z *= k;
      const X = x * cy + z * sy, Z = -x * sy + z * cy; n.v = [X, y * cp - Z * sp, y * sp + Z * cp];
    }
    nodes = nodes.filter(n => !(n.gone && n.grow <= 0));
    for (const l of links) {
      if (l.split) { if (now > l.b.t0 + l.b.dur) l.split = false; }
      if (l.cut && now > l.cut) l.g -= dt / .24; else if (!l.cut && l.g < 1 && now > l.t0) l.g = Math.min(1, l.g + dt / l.dur);
    }
    links = links.filter(l => l.g > 0 || (!l.cut && now < l.t0 + 1)); links = links.filter(l => !(l.a.gone && l.a.grow <= 0) && !(l.b.gone && l.b.grow <= 0));
    const rate = few ? (state === 'offline' ? 0 : 1.2) : { rest: .6, ready: 3, listening: 7, thinking: 14, speaking: 6, done: 6, needs: 5, offline: 0 }[state];
    if (nodes.length && rand() < rate * dt) fire(nodes[(rand() * nodes.length) | 0], 0);
    const grow = few ? 0 : { ready: 1.2, listening: 7, speaking: 4 + env * 22, rest: .3 }[state] ?? 0;
    if (S.turn && now > settled - 1 && rand() < grow * dt) sprout(state === 'listening' ? .34 : state === 'speaking' ? .14 + env * .2 : .16, state === 'listening');
    for (const t of twigs) t.t += dt / t.dur; twigs = twigs.filter(t => t.t < 1 && !t.n.gone);
    for (let i = pulses.length - 1; i >= 0; i--) { const p = pulses[i]; p.t += dt / p.dur; if (p.l.cut || p.t >= 1) { pulses.splice(i, 1); if (!p.l.cut) { p.to.flash = 1; if (p.depth < 7 && rand() < .8) fire(p.to, p.depth + 1); } } }
  }

  // ---------- drawing ----------
  const painter = paint ?? createGlPainter(canvas) ?? create2dPainter(canvas);
  const MOTES = Array.from({ length: 34 }, () => ({ a: rand() * 6.283, r: 1.05 + rand() * .7, y: rand() * 1.6 - .8, v: .05 + rand() * .12, s: .4 + rand() * .8 }));
  let heart = 1, iris = 0;
  function render(bare = false) {
    const s = canvas.width, c = s / 2, R = s * LOOK.R, S = SH[shape];
    const at = v => { const k = 2.8 / (2.8 - v[2]); return [c + v[0] * R * k, c + v[1] * R * k, v[2], k]; };
    if (!bare) heart += ((S.sign ? 0 : S.sound ? .4 : 1) - heart) * .04;
    if (!bare) iris += ((S.eyes ? 1 : 0) - iris) * .05;
    const busy = env + (state === 'thinking' ? .4 : 0) + (state === 'listening' ? .25 + .25 * Math.sin(now * 2.1) : 0);
    painter.begin(state === 'offline' ? .5 : 1);
    if (!bare) painter.glow(c, c, R * 1.35, cols[0], (.35 + .2 * busy) * LOOK.bloom, cols[0], .1 * LOOK.bloom, .5);
    const deep = at([.12 * Math.sin(yaw), -.12 * Math.sin(pitch), 0].map(x => -x * iris));
    if (heart > .02 && !bare) painter.glow(deep[0], deep[1], R * (.32 - .12 * iris + .04 * Math.sin(now * 1.7) + .08 * busy), WHITE, (.55 + .3 * busy) * heart, mix(cols[1], WHITE, .5), .3 * heart, .35);
    const near = flat || (few && S.sign) ? () => 1 : few ? z => .12 + .88 * smooth(clamp((z + .7) / 1.2, 0, 1)) : z => .3 + .7 * clamp((z + 1) / 2, 0, 1);
    if (size === 'full') for (const m of MOTES) { const a = m.a + now * m.v, q = at([Math.cos(a) * m.r, m.y + .05 * Math.sin(now * .5 + m.a), Math.sin(a) * m.r]); painter.disc(q[0], q[1], s * .0018 * m.s, mix(cols[2], WHITE, .5), (.35 + .35 * Math.sin(now * 2 + m.a * 5)) * near(q[2]) * .7); }
    const line = (a, b, w, col, alpha) => { if (!bare) painter.line(a[0], a[1], b[0], b[1], s * LOOK.halo[0] * w * (S.bold ? 1.5 : 1), col, alpha * LOOK.halo[1]); painter.line(a[0], a[1], b[0], b[1], s * LOOK.line[0] * w * (S.bold ? (flat ? 3 : 1.9) : 1), col, Math.min(1, alpha * LOOK.line[1])); };
    const hot = new Set(pulses.map(p => p.l));
    for (const l of links) {
      if (l.g <= 0) continue;
      const a = at(l.a.v), b0 = at(l.b.v), g = smooth(clamp(l.g, 0, 1)), b = g < 1 ? lerp(a, b0, g) : b0, young = g < 1 ? 1 : 0, h = hot.has(l) ? 1 : l.a.amp * l.b.amp * .45;
      line(a, b, 1 + h * .6, mix(cols[1], WHITE, Math.min(.9, (S.bold ? .12 : LOOK.white) + h * (S.bold ? .25 : .45) + young * .3)), near((a[2] + b[2]) / 2) * Math.min(1, l.a.grow + .2) * (1 + h * 1.1 + young * .6));
      if (young && !l.cut) painter.glow(b[0], b[1], s * .006, WHITE, .6, cols[1], .3, .35);   // the growing tip
    }
    nodes.forEach((n, i) => {
      const [x, y, z, k] = at(n.v), a = near(z) * clamp(n.grow * 1.5, 0, 1), fresh = n.grow > 0 ? clamp(1 - (now - n.born - .1) / .9, 0, 1) : 0, f = Math.max(n.flash, fresh * .4), col = mix(cols[n.hue], WHITE, .15 + f * .4);
      const r = s * LOOK.dot * (S.bold ? (flat ? 2.5 : 1.25) : 1) * n.size * (n.isRim ? .72 : n.waving ? .9 : 1) * k * (.4 + .6 * n.grow) * (1 + f * .7) * (1 + .15 * Math.sin(now * 3 + n.phase));
      const solid = flat && S.bold; if (!bare && !solid) painter.glow(x, y, r * (few ? 2.4 : 4.5), col, (.45 + .4 * f) * a, col, (.16 + .2 * f) * a, .3); painter.disc(x, y, r * .6, mix(col, WHITE, solid ? .1 : .7), clamp((.75 + .25 * f) * a, 0, 1));
    });
    for (const t of twigs) {
      const out = Math.sin(Math.min(1, t.t * 1.15) * Math.PI) * t.len, u = unit(t.n.v), a = at(t.n.v), mid = t.n.v.map((v, i) => v + (u[i] + t.bend[i] * .4) * out * .6), m = at(mid), al = Math.max(.25, near(mid[2])), col = mix(cols[2], WHITE, .35);
      line(a, m, .9, col, al);
      for (const f of t.fork) { const e = at(mid.map((v, i) => v + (u[i] + f[i]) * out * .42)); line(m, e, .8, col, al * .85); painter.glow(e[0], e[1], s * .007, WHITE, .75 * al, col, .35 * al, .35); }
      painter.disc(m[0], m[1], s * .0026, WHITE, al * .8);
    }
    if (!bare) for (const p of pulses) { const a = at(p.from.v), b = at(p.to.v), al = near((a[2] + b[2]) / 2); for (let k = 0; k < 4; k++) { const f = Math.max(0, p.t - k * .12); painter.glow(a[0] + (b[0] - a[0]) * f, a[1] + (b[1] - a[1]) * f, s * (few ? .05 : .0095) * (1 - k * .18), WHITE, (.85 - k * .18) * al, cols[2], (.45 - k * .1) * al, .35); } }
    painter.end();
  }
  // ---------- painters ----------

  /** The mockup's 2D canvas drawing: gradients, arcs and round-capped strokes, added together. */
  function create2dPainter(cv) {
    const ctx = cv.getContext('2d');
    return {
      kind: '2d',
      begin(dim) {
        ctx.globalCompositeOperation = 'source-over';
        ctx.globalAlpha = 1;
        ctx.clearRect(0, 0, cv.width, cv.height);
        ctx.globalAlpha = dim;
        ctx.globalCompositeOperation = 'lighter';
        ctx.lineCap = 'round';
      },
      glow(x, y, r, col0, a0, col1, a1, stop) {
        const g = ctx.createRadialGradient(x, y, 0, x, y, r);
        g.addColorStop(0, rgba(col0, a0)); g.addColorStop(stop, rgba(col1, a1)); g.addColorStop(1, rgba(col1, 0));
        ctx.fillStyle = g; ctx.beginPath(); ctx.arc(x, y, r, 0, 7); ctx.fill();
      },
      disc(x, y, r, col, a) { ctx.fillStyle = rgba(col, a); ctx.beginPath(); ctx.arc(x, y, r, 0, 7); ctx.fill(); },
      line(x1, y1, x2, y2, w, col, a) { ctx.strokeStyle = rgba(col, a); ctx.lineWidth = w; ctx.beginPath(); ctx.moveTo(x1, y1); ctx.lineTo(x2, y2); ctx.stroke(); },
      end() { ctx.globalCompositeOperation = 'source-over'; ctx.globalAlpha = 1; },
    };
  }

  /**
   * The same shapes with WebGL: every glow, disc and beam of a frame becomes a quad in one vertex buffer,
   * drawn in a single call with additive blending (premultiplied colours, ONE + ONE: what 'lighter' does).
   * The fragment shader gives each quad its shape: a three-stop radial gradient, an antialiased disc, or a
   * beam with soft edges. Null if the browser has no WebGL.
   */
  function createGlPainter(cv) {
    const gl = cv.getContext('webgl', { alpha: true, premultipliedAlpha: true, antialias: false, depth: false, stencil: false, preserveDrawingBuffer: false });
    if (!gl) return null;
    const VS = `
      attribute vec2 aPos; attribute vec2 aUv; attribute vec4 aC0; attribute vec4 aC1; attribute vec2 aSK;
      uniform vec2 uSize;
      varying vec2 vUv; varying vec4 vC0; varying vec4 vC1; varying vec2 vSK;
      void main() {
        vUv = aUv; vC0 = aC0; vC1 = aC1; vSK = aSK;
        gl_Position = vec4(aPos.x / uSize.x * 2.0 - 1.0, 1.0 - aPos.y / uSize.y * 2.0, 0.0, 1.0);
      }`;
    const FS = `
      precision mediump float;
      varying vec2 vUv; varying vec4 vC0; varying vec4 vC1; varying vec2 vSK;
      uniform float uDim;
      void main() {
        vec4 p;
        if (vSK.y < 0.5) {
          // radial gradient: colour 0 at the centre, colour 1 at the stop, transparent at the rim
          float d = length(vUv);
          if (d >= 1.0) discard;
          vec4 p0 = vec4(vC0.rgb * vC0.a, vC0.a), p1 = vec4(vC1.rgb * vC1.a, vC1.a);
          p = d < vSK.x ? mix(p0, p1, d / vSK.x) : mix(p1, vec4(0.0), (d - vSK.x) / (1.0 - vSK.x));
        } else if (vSK.y < 1.5) {
          // beam: full strength across its width, a pixel of soft edge (vC1.x: half-width, vC1.y: one pixel, in uv)
          float cover = 1.0 - smoothstep(vC1.x - vC1.y, vC1.x + vC1.y, abs(vUv.y));
          p = vec4(vC0.rgb * vC0.a, vC0.a) * cover;
        } else {
          // disc with an antialiased rim (vC1.x: radius, vC1.y: one pixel, in uv)
          float cover = 1.0 - smoothstep(vC1.x - vC1.y, vC1.x + vC1.y, length(vUv));
          p = vec4(vC0.rgb * vC0.a, vC0.a) * cover;
        }
        gl_FragColor = p * uDim;
      }`;
    const shader = (type, src) => { const sh = gl.createShader(type); gl.shaderSource(sh, src); gl.compileShader(sh); return gl.getShaderParameter(sh, gl.COMPILE_STATUS) ? sh : null; };
    const vs = shader(gl.VERTEX_SHADER, VS), fs = shader(gl.FRAGMENT_SHADER, FS);
    if (!vs || !fs) return null;
    const program = gl.createProgram();
    gl.attachShader(program, vs); gl.attachShader(program, fs); gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) return null;
    gl.useProgram(program);

    const FLOATS = 16;  // per vertex: pos 2, uv 2, colour 0 (rgba) 4, colour 1 (rgba) 4, stop + kind 2, padding 2
    const buffer = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
    const attrib = (name, size, offset) => { const loc = gl.getAttribLocation(program, name); gl.enableVertexAttribArray(loc); gl.vertexAttribPointer(loc, size, gl.FLOAT, false, FLOATS * 4, offset * 4); };
    attrib('aPos', 2, 0); attrib('aUv', 2, 2); attrib('aC0', 4, 4); attrib('aC1', 4, 8); attrib('aSK', 2, 12);
    const uSize = gl.getUniformLocation(program, 'uSize'), uDim = gl.getUniformLocation(program, 'uDim');
    gl.enable(gl.BLEND);
    gl.blendFunc(gl.ONE, gl.ONE);

    let data = new Float32Array(FLOATS * 6 * 2048), count = 0;
    function vertex(x, y, u, v, c0, a0, c1, a1, stop, kind) {
      if ((count + 1) * FLOATS > data.length) { const bigger = new Float32Array(data.length * 2); bigger.set(data); data = bigger; }
      const o = count++ * FLOATS;
      data[o] = x; data[o + 1] = y; data[o + 2] = u; data[o + 3] = v;
      data[o + 4] = c0[0] / 255; data[o + 5] = c0[1] / 255; data[o + 6] = c0[2] / 255; data[o + 7] = a0;
      // colour 1 is a colour for glows; beams and discs carry their shape in it instead (already 0..1)
      const k1 = kind === 0 ? 1 / 255 : 1;
      data[o + 8] = c1[0] * k1; data[o + 9] = c1[1] * k1; data[o + 10] = c1[2] * k1; data[o + 11] = a1;
      data[o + 12] = stop; data[o + 13] = kind;
    }
    /** A quad from four corners (p, with uv) as two triangles. */
    function quad(px, py, uv, c0, a0, c1, a1, stop, kind) {
      for (const i of [0, 1, 2, 0, 2, 3]) vertex(px[i], py[i], uv[i][0], uv[i][1], c0, a0, c1, a1, stop, kind);
    }
    const SQUARE = [[-1, -1], [1, -1], [1, 1], [-1, 1]];
    let lost = false;
    cv.addEventListener('webglcontextlost', e => { e.preventDefault(); lost = true; });
    cv.addEventListener('webglcontextrestored', () => location.reload());

    return {
      kind: 'webgl',
      begin(dim) {
        count = 0;
        gl.viewport(0, 0, cv.width, cv.height);
        gl.uniform2f(uSize, cv.width, cv.height);
        gl.uniform1f(uDim, dim);
        gl.clearColor(0, 0, 0, 0);
        gl.clear(gl.COLOR_BUFFER_BIT);
      },
      glow(x, y, r, col0, a0, col1, a1, stop) {
        if (r <= 0 || a0 + a1 <= 0) return;
        quad([x - r, x + r, x + r, x - r], [y - r, y - r, y + r, y + r], SQUARE, col0, a0, col1, a1, stop, 0);
      },
      disc(x, y, r, col, a) {
        if (a <= 0) return;
        // under a pixel across, a disc is drawn a pixel wide and fainter, as a 2D canvas covers it
        const shown = Math.max(r, .5), alpha = a * Math.min(1, (r * r) / (shown * shown));
        const h = shown + 1;
        quad([x - h, x + h, x + h, x - h], [y - h, y - h, y + h, y + h], SQUARE, col, alpha, [shown / h, 1 / h, 0], 0, 0, 2);
      },
      line(x1, y1, x2, y2, w, col, a) {
        if (a <= 0) return;
        const dx = x2 - x1, dy = y2 - y1, len = Math.hypot(dx, dy) || 1e-6;
        // round caps: carry the beam half its width past each end
        const half = Math.max(w, 1) / 2, alpha = a * Math.min(1, w), h = half + 1;
        const ux = dx / len, uy = dy / len, nx = -uy * h, ny = ux * h, ex = ux * half, ey = uy * half;
        quad([x1 - ex + nx, x2 + ex + nx, x2 + ex - nx, x1 - ex - nx], [y1 - ey + ny, y2 + ey + ny, y2 + ey - ny, y1 - ey - ny],
          [[0, 1], [0, 1], [0, -1], [0, -1]], col, alpha, [half / h, 1 / h, 0], 0, 0, 1);
      },
      end() {
        if (lost || count === 0) return;
        gl.bufferData(gl.ARRAY_BUFFER, data.subarray(0, count * FLOATS), gl.STREAM_DRAW);
        gl.drawArrays(gl.TRIANGLES, 0, count);
      },
    };
  }


  become('rest');
  return {
    painter,
    setState(s) { state = s; if (s === 'thinking') crystalAt = now + 4.2; become(s === 'listening' || s === 'speaking' ? 'sound' : s); },
    input(g, b) { gaze = g; blink = b; },
    /** How loud it is, 0 to 1: a microphone or Delta's voice. null: none to go by, so it makes one up. */
    hear(level) { heard = level === null ? null : clamp(level, 0, 1); },
    advance(dt) { now += dt; step(dt); },
    render,
    get count() { return nodes.filter(n => !n.gone).length; },
    get level() { return env; },
  };
}
