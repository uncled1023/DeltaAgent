// Delta's orb: a neural network of light. The same drawing as docs/design/orb-network.html (and the phone's
// DeltaOrb.cs port): seeded randomness, shapes, wiring, motion and 'lighter' compositing. Wrapped so a page
// can make one: createOrb(canvas).setState('thinking'). Extra states, as on the phone: concerned, offline, error.
export function createOrb(canvas, { detail = true } = {}) {
  const PAL = {
    idle:      ['#3b5bdb', '#7048e8', '#1098ad', '#ae3ec9'],
    listening: ['#0b7285', '#1098ad', '#3b5bdb', '#0ca678'],
    thinking:  ['#6741d9', '#9c36b5', '#d6336c', '#4263eb'],
    speaking:  ['#364fc7', '#1c7ed6', '#7048e8', '#0c8599'],
    happy:     ['#087f5b', '#0ca678', '#1098ad', '#5c940d'],
    concerned: ['#d9480f', '#f08c00', '#fab005', '#e8590c'],
    offline:   ['#495057', '#868e96', '#adb5bd', '#6c757d'],
    error:     ['#c92a2a', '#e03131', '#f76707', '#d6336c'],
  };
  const hex = c => [1, 3, 5].map(i => parseInt(c.substr(i, 2), 16));
  const mix = (a, b, k) => a.map((v, i) => v + (b[i] - v) * k);
  const rgba = (c, a) => `rgba(${c[0] | 0},${c[1] | 0},${c[2] | 0},${a})`;
  const rand = (() => { let s = 7; return () => (s = (s * 16807) % 2147483647) / 2147483647; })();
  const len = v => Math.hypot(v[0], v[1], v[2]);
  const ease = f => f < .5 ? 4 * f * f * f : 1 - Math.pow(-2 * f + 2, 3) / 2;

  // ---------- shapes ----------
  const N = 160;
  function fib(n, r) { const p = [], g = Math.PI * (3 - Math.sqrt(5)); for (let i = 0; i < n; i++) { const y = 1 - (i / (n - 1)) * 2, rr = Math.sqrt(1 - y * y), th = g * i; p.push([Math.cos(th) * rr * r, y * r, Math.sin(th) * rr * r]); } return p; }
  function inBall(n, r0, r1) { const p = []; while (p.length < n) { const v = [rand() * 2 - 1, rand() * 2 - 1, rand() * 2 - 1], d = len(v); if (d > 1 || d < .05) continue; const r = r0 + (r1 - r0) * Math.cbrt(rand()); p.push(v.map(x => x / d * r)); } return p; }
  const SHAPES = {
    sphere: () => [...fib(96, 1), ...fib(36, .62), ...inBall(28, .1, .4)],
    octahedron: () => { const V = [[1,0,0],[-1,0,0],[0,1,0],[0,-1,0],[0,0,1],[0,0,-1]], p = [], E = [];
      for (let a = 0; a < 6; a++) for (let b = a + 1; b < 6; b++) if (Math.abs(V[a].reduce((s, x, i) => s + x * V[b][i], 0)) < .1) E.push([a, b]);
      E.forEach(([a, b]) => { for (let k = 0; k < 8; k++) { const f = k / 8; p.push(V[a].map((x, i) => x + (V[b][i] - x) * f)); } });
      for (let i = 0; i < 6; i++) for (let k = 1; k <= 6; k++) p.push(V[i].map(x => x * k / 7));
      while (p.length < N) p.push(inBall(1, .1, .55)[0]); return p.slice(0, N); },
    cube: () => { const p = [], g = 5; for (let i = 0; i < g; i++) for (let j = 0; j < g; j++) for (let k = 0; k < g; k++) { const onEdge = [i, j, k].filter(x => x === 0 || x === g - 1).length >= 2; if (onEdge || (i + j + k) % 3 === 0) p.push([i, j, k].map(x => (x / (g - 1) * 2 - 1) * .68)); }
      while (p.length < N) p.push(inBall(1, .05, .45)[0]); return p.slice(0, N); },
  };
  const SH = {};
  for (const k in SHAPES) {
    const pts = SHAPES[k](); while (pts.length < N) pts.push(inBall(1, .1, .5)[0]); pts.length = N;
    pts.sort((a, b) => (Math.atan2(a[2], a[0]) - Math.atan2(b[2], b[0])) || (a[1] - b[1]));
    const edges = new Set();
    for (let i = 0; i < N; i++) {
      const d = []; for (let j = 0; j < N; j++) if (j !== i) d.push([len([pts[i][0] - pts[j][0], pts[i][1] - pts[j][1], pts[i][2] - pts[j][2]]), j]);
      d.sort((a, b) => a[0] - b[0]); d.slice(0, 3).forEach(([dist, j]) => { if (dist < .62) edges.add(i < j ? `${i}-${j}` : `${j}-${i}`); });
    }
    SH[k] = { pts, edges };
  }

  // ---------- the network ----------
  let now = 0;
  const nodes = SH.sphere.pts.map((p, i) => ({ base: [...p], from: [...p], to: [...p], t0: 0, dur: 1, size: .65 + rand() * .7, hue: i % 4, flash: 0, phase: rand() * 6.283, depth: .6 + rand() * .6, ex: 0, exv: 0, grav: .75 + rand() * .45, freq: rand() }));
  const edges = new Map();
  let shape = 'sphere';
  function setShape(name) {
    if (name === shape) return;
    shape = name;
    const pts = SH[name].pts;
    nodes.forEach((n, i) => {
      n.from = [...n.base]; n.to = pts[i];
      const sweep = (Math.atan2(pts[i][2], pts[i][0]) + Math.PI) / (2 * Math.PI);  // a wave around the shape
      n.t0 = now + sweep * .7 + rand() * .15; n.dur = 1.5 + rand() * .5;
    });
    for (const e of edges.values()) e.target = 0;
    for (const k of SH[name].edges) { const [a, b] = k.split('-').map(Number); const e = edges.get(k) ?? { a, b, s: 0, heat: 0 }; e.target = 1; edges.set(k, e); }
  }
  for (const k of SH.sphere.edges) { const [a, b] = k.split('-').map(Number); edges.set(k, { a, b, s: 1, target: 1, heat: 0 }); }

  const pulses = [];
  function fire(from, depth, speed = 1, dir = 0) {
    const out = []; for (const e of edges.values()) if (e.s > .5 && (e.a === from || e.b === from)) out.push(e);
    if (!out.length) return;
    let e = out[(rand() * out.length) | 0];
    if (dir) { const alt = out[(rand() * out.length) | 0], other = x => x.a === from ? x.b : x.a, gain = x => dir * (len(nodes[other(x)].base) - len(nodes[from].base)); if (gain(alt) > gain(e)) e = alt; }
    pulses.push({ e, from, to: e.a === from ? e.b : e.a, t: 0, dur: (.32 + rand() * .3) / speed, depth, dir });
  }

  // ---------- state ----------
  let state = 'idle', since = 0, cols = PAL.idle.map(hex), tilt = .38, spin = .22, angle = 0;
  const W = { listen: 0, speak: 0 };
  const envHist = [];
  let voice = 0, env = 0, syl = { next: 0, target: 0 }, crystalAt = 0;
  const TILT = { sphere: .38, octahedron: .55, cube: .6 };
  const SPIN = { idle: .2, listening: .22, thinking: .5, speaking: .3, happy: .25, offline: .06 };

  function enter(s) {
    if (!PAL[s]) s = 'idle';
    state = s; since = now;
    if (s === 'thinking') { crystalAt = now; setShape('octahedron'); } else setShape('sphere');
    if (s === 'happy') for (let i = 0; i < 8; i++) fire((rand() * N) | 0, 0, 1.3, 1);
  }

  function meter(x, v, target, grav, dt) {
    if (target > x) return [x + (target - x) * Math.min(1, 28 * dt), 0];
    v += grav * dt; x = Math.max(Math.max(0, target), x - v * dt);
    return [x, x <= target ? 0 : v];
  }

  function step(dt) {
    if (state === 'listening') voice += (Math.max(0, .5 + .5 * Math.sin(now * 5.3) * Math.sin(now * 1.9) + .2 * Math.sin(now * 13)) - voice) * .2;
    else voice *= .9;
    if (state === 'speaking' && now >= syl.next) {
      if (rand() < .14) { syl.target = 0; syl.next = now + .25 + rand() * .3; }
      else { syl.target = .35 + .65 * rand(); syl.next = now + .13 + rand() * .17; for (let i = 0; i < 2; i++) { const src = nodes.findIndex((n, j) => j === ((rand() * N) | 0) && len(n.base) < .6); fire(src >= 0 ? src : (rand() * N) | 0, 0, 1.2, 1); } }
    }
    if (state !== 'speaking') syl.target = 0;
    env += (syl.target - env) * (syl.target > env ? .45 : .2);
    envHist.push(env); if (envHist.length > 90) envHist.shift();

    const pal = PAL[state].map(hex); cols = cols.map((c, i) => mix(c, pal[i], .025));
    tilt += (TILT[shape] - tilt) * .02; spin += ((SPIN[state] ?? .2) - spin) * .02; angle += spin * dt;
    W.listen += ((state === 'listening' ? 1 : 0) - W.listen) * .03;
    W.speak += ((state === 'speaking' ? 1 : 0) - W.speak) * .03;

    if (state === 'thinking' && now - crystalAt > 3.4) { crystalAt = now; setShape(shape === 'octahedron' ? 'cube' : 'octahedron'); }
    if (state === 'error' && now - since > 1.6) enter('idle');  // a red flicker, then back to idle

    nodes.forEach(n => {
      const f = n.t0 > now ? 0 : Math.min(1, (now - n.t0) / n.dur), e = ease(f);
      for (let k = 0; k < 3; k++) n.base[k] = n.from[k] + (n.to[k] - n.from[k]) * e;
      n.flash = Math.max(0, n.flash - dt * 1.6);
      const r = len(n.base), lag = Math.round(r * 13), heard = envHist[Math.max(0, envHist.length - 1 - lag)] ?? 0;
      const u = n.base.map(x => x / (r || 1)), lat = Math.asin(Math.max(-1, Math.min(1, u[1]))), lon = Math.atan2(u[2], u[0]);
      const band = .5 + .5 * Math.sin(lat * 4 + now * 5) * Math.sin(lon * 3 - now * 3);
      const lvl = Math.pow(heard, .55);
      const target = W.speak * Math.pow(r, 1.8) * n.depth * (.26 * lvl + .08 * heard * band);
      [n.ex, n.exv] = meter(n.ex, n.exv, target, n.grav, dt);
    });
    for (const [k, e] of edges) { e.s += (e.target - e.s) * .025; e.heat = Math.max(0, e.heat - dt * 2.5); if (e.target === 0 && e.s < .02) edges.delete(k); }

    const rate = { idle: .8, listening: 2.5 + 5 * voice, thinking: 12, speaking: 3 + 4 * env, happy: 2, offline: 0 }[state] ?? 1;
    if (rand() < rate * dt) { const outer = state === 'listening'; let src = (rand() * N) | 0; if (outer) for (let i = 0; i < 4 && len(nodes[src].base) < .85; i++) src = (rand() * N) | 0; fire(src, 0, 1, outer ? -1 : 0); }
    if (state === 'thinking' && rand() < dt * 1.1) { const c = (rand() * N) | 0; for (let i = 0; i < 5; i++) fire(c, 0, 1.3); }
    for (let i = pulses.length - 1; i >= 0; i--) {
      const p = pulses[i]; p.t += dt / p.dur; p.e.heat = 1;
      if (p.t >= 1) {
        pulses.splice(i, 1);
        const n = nodes[p.to]; n.flash = 1; n.hue = (n.hue + 1) % 4;
        const spread = state === 'thinking' ? .75 : state === 'listening' ? .4 + .4 * voice : state === 'speaking' ? .6 : .35;
        if (p.depth < 4 && rand() < spread) fire(p.to, p.depth + 1, 1, p.dir);
        if (p.depth < 3 && rand() < spread * .4) fire(p.to, p.depth + 1, 1, p.dir);
      }
    }
  }

  function shown(n, i) {
    const b = n.base, r = len(b) || 1e-6, u = [b[0] / r, b[1] / r, b[2] / r];
    const lat = Math.asin(Math.max(-1, Math.min(1, u[1]))), lon = Math.atan2(u[2], u[0]);
    let k = 1 + .012 * Math.sin(now * 1.1) + .022 * Math.sin(lon * 3 + lat * 2 - now * 1.4) * r;
    k += W.listen * (.05 * Math.sin(now * 2.1 - (1 - r) * 1.2 + n.phase * .2) + .035 * n.depth * Math.sin(now * 2.1 - lon * .9 - (1 - r) * 2.4 + n.phase * .35));
    k += W.speak * (.012 * Math.sin(now * 4.3 + n.phase) - .1);
    if (state === 'happy') k += .08 * Math.exp(-(now - since) * 2.2) * Math.abs(Math.sin((now - since) * 7));
    if (state === 'error') k += .03 * Math.sin(now * 22) * Math.exp(-(now - since) * 2);
    const d = .02, x = n.ex;
    return [b[0] * k + u[0] * x + d * Math.sin(now * .9 + i * 1.7), b[1] * k + u[1] * x + d * Math.sin(now * 1.1 + i * 2.3), b[2] * k + u[2] * x + d * Math.sin(now * .8 + i * 3.1)];
  }

  // ---------- drawing ----------
  // The orb is made of three kinds of light, all added together ('lighter'): radial glows (bloom, heart,
  // node halos, signals), discs (node centres, motes) and beams (connections). They're drawn with WebGL
  // when the browser has it, on the graphics chip with additive blending, which keeps the page responsive
  // (Firefox on Android took ~160 ms a frame drawing this on a 2D canvas). Otherwise a 2D canvas draws
  // the same shapes the way the design mockup does.
  const painter = createGlPainter(canvas) ?? create2dPainter(canvas);

  const MOTES = Array.from({ length: 34 }, () => ({ a: rand() * 6.283, r: 1.05 + rand() * .7, y: rand() * 1.6 - .8, v: .05 + rand() * .12, s: .4 + rand() * .8 }));
  const WHITE = [255, 255, 255];

  function render() {
    const s = canvas.width, cx = s / 2, cy = s / 2, R = s * (detail ? .3 : .36);
    const [c0, c1, c2, c3] = cols, palette = [c0, c1, c2, c3];
    const activity = .5 * W.listen * (.5 + .5 * Math.sin(now * 2.1)) + env * W.speak + (state === 'thinking' ? .4 : 0);
    painter.begin(state === 'offline' ? .45 : 1);
    // bloom and a white-hot heart
    painter.glow(cx, cy, R * 1.35, c0, .35 + .2 * activity, c0, .1, .5);
    const hr = R * (.32 + .06 * Math.sin(now * 1.7) + .12 * activity);
    painter.glow(cx, cy, hr, WHITE, .55 + .3 * activity, mix(c1, WHITE, .5), .3, .35);
    const ay = angle, ax = tilt + .08 * Math.sin(now * .4);
    const proj = ([x, y, z]) => { const x1 = x * Math.cos(ay) + z * Math.sin(ay), z1 = -x * Math.sin(ay) + z * Math.cos(ay); const y2 = y * Math.cos(ax) - z1 * Math.sin(ax), z2 = y * Math.sin(ax) + z1 * Math.cos(ax); const k = 2.8 / (2.8 - z2); return [cx + x1 * R * k, cy + y2 * R * k, z2, k]; };
    const P = nodes.map((n, i) => proj(shown(n, i)));
    const depthA = z => .3 + .7 * (z + 1) / 2;
    // motes drifting around it
    if (detail) {
      const mote = mix(c2, WHITE, .5);
      for (const m of MOTES) { const a = m.a + now * m.v, p = proj([Math.cos(a) * m.r, m.y + .05 * Math.sin(now * .5 + m.a), Math.sin(a) * m.r]); const tw = .35 + .35 * Math.sin(now * 2 + m.a * 5); painter.disc(p[0], p[1], s * .0018 * m.s, mote, tw * depthA(p[2]) * .7); }
    }
    // beams: a soft wide glow with a bright thin core
    for (const e of edges.values()) {
      const a = P[e.a], b = P[e.b], z = (a[2] + b[2]) / 2, base = e.s * depthA(z), hot = e.heat * e.s;
      const col = mix(c1, WHITE, .25 + hot * .55);
      if (detail) painter.line(a[0], a[1], b[0], b[1], s * .007 * (1 + hot), col, base * .1 + hot * .25);
      painter.line(a[0], a[1], b[0], b[1], s * (detail ? .0016 : .006) * (1 + hot * .6), col, base * (detail ? .32 : .5) + hot * .6);
    }
    // nodes of light: a coloured halo and a white-hot centre
    for (let i = 0; i < N; i++) {
      const n = nodes[i], [x, y, z, k] = P[i], col = mix(palette[n.hue], WHITE, .15 + n.flash * .4), a = depthA(z);
      const r = s * (detail ? .0055 : .014) * n.size * k * (1 + n.flash * .7) * (1 + .15 * Math.sin(now * 3 + i));
      if (detail) painter.glow(x, y, r * 4.5, col, (.45 + .4 * n.flash) * a, col, (.16 + .2 * n.flash) * a, .3);
      painter.disc(x, y, r * .6, mix(col, WHITE, .7), (.75 + .25 * n.flash) * a);
    }
    // signals in flight: white-hot sparks with a coloured tail
    const tail = mix(c2, WHITE, .3);
    for (const p of pulses) {
      const a = P[p.from], b = P[p.to];
      for (let k = 0; k < (detail ? 5 : 2); k++) {
        const f = Math.max(0, p.t - k * .06), x = a[0] + (b[0] - a[0]) * f, y = a[1] + (b[1] - a[1]) * f;
        const r = s * (detail ? .005 : .02) * (1 - k * .17);
        painter.glow(x, y, r * 2.4, WHITE, .9 - k * .16, tail, .55 - k * .1, .35);
      }
    }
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

  // ---------- running ----------
  // wanted: the page wants it animating (it's on screen); running: a frame loop is going.
  // At most 60 frames a second: a 120 Hz screen would otherwise draw it twice as often for nothing.
  const still = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  // chain: which frame loop is the live one (an older loop still waiting on its frame ends there), so a stalled
  // loop can be restarted without ever drawing twice a frame.
  let last = 0, running = false, wanted = false, cost = 0, chain = 0, drawnAt = 0;
  const MIN_FRAME_MS = 1000 / 60 - 2;
  function frame(ms, id) {
    if (!running || id !== chain) return;
    requestAnimationFrame(t => frame(t, id));
    drawnAt = performance.now();
    if (ms - last * 1000 < MIN_FRAME_MS) return;
    const t = ms / 1000, dt = Math.min(.1, t - last || .016); last = t; now = t;
    const began = performance.now();
    step(Math.min(.05, dt)); if (dt > .05) step(dt - .05);
    render();
    cost += (performance.now() - began - cost) * .1;
  }
  function run() {
    if (running || !wanted || document.hidden) return;
    if (still) { now = performance.now() / 1000; for (let i = 0; i < 90; i++) step(1 / 60); render(); return; }
    running = true;
    last = performance.now() / 1000;
    drawnAt = performance.now();
    const id = ++chain;
    requestAnimationFrame(t => frame(t, id));
  }
  document.addEventListener('visibilitychange', () => { if (document.hidden) running = false; else run(); });
  // Off screen (scrolled away): no drawing. Reports come in batches: the last one is how it is now.
  new IntersectionObserver(entries => { if (entries.at(-1).isIntersecting) run(); else running = false; }).observe(canvas);

  // Asked to start while it thinks it's running but no frame has come for a while (the page was moved or
  // resized under it): start a fresh loop.
  function start() {
    wanted = true;
    if (running && performance.now() - drawnAt > 400) running = false;
    run();
  }
  start();

  return {
    setState(s) { if (s !== state) enter(s); if (still) { for (let i = 0; i < 60; i++) step(1 / 60); render(); } },
    get state() { return state; },
    /** Average script time of a drawn frame (ms), and whether it's dropped to 30 fps. */
    /** Average script time of a frame (ms) and how it's drawn ("webgl" or "2d"). */
    get cost() { return { ms: +cost.toFixed(2), painter: painter.kind }; },
    stop() { wanted = false; running = false; },
    start,
    /**
     * Draws at the size it's shown (CSS pixels, ×2 at most for sharp screens): far fewer pixels when it's small.
     * Resizing a canvas wipes it, so a still orb (reduced motion) is drawn again at once.
     */
    fit(cssPx) {
      const px = Math.min(400, Math.round(cssPx * Math.min(2, devicePixelRatio || 1)));
      if (px <= 0 || (canvas.width === px && canvas.height === px)) return;
      canvas.width = px;
      canvas.height = px;
      if (still && wanted) render();
    },
  };
}
