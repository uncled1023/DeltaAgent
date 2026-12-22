// The app's charts. dayChart is one measure over days, as a small chart: bars from zero for an amount (sleep, steps), a line for a level (heart rate).
// A day without a value is a gap, never a zero. The pointer or the arrow keys read a day off it. stackChart is amounts over time, each split into its parts.
import { h, calendarDay } from './ui.js';

const NS = 'http://www.w3.org/2000/svg';
const STACK_HEIGHT = 240, HEIGHT = 132, TOP = 10, BOTTOM = 20, LEFT = 38, RIGHT = 6;

function s(tag, attrs, text) {
  const node = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) node.setAttribute(k, v);
  if (text != null) node.textContent = text;
  return node;
}

/** Round steps (1, 2 or 5 of something) that cover low to high in at most `most` of them. */
export function ticks(low, high, most = 3, steps = null) {
  const span = Math.max(high - low, 1e-9);
  const power = 10 ** Math.floor(Math.log10(span / most));
  const step = (steps ?? [1, 2, 5, 10, 20].map(x => x * power)).find(x => span / x <= most) ?? span / most;
  const list = [];
  for (let v = Math.ceil(low / step) * step; v <= high + step * 1e-6; v += step) list.push(Number(v.toFixed(6)));
  return list;
}

/** The runs of days that have a value, each a list of positions: a line is drawn for each, broken where there's none. */
export function runs(values) {
  const found = [];
  values.forEach((v, i) => { if (v == null) return; if (i && values[i - 1] != null) found.at(-1).push(i); else found.push([i]); });
  return found;
}

/**
 * @param points [{ day: 'YYYY-MM-DD', value: number | null }], oldest first, every day of the range
 * @param kind   'bar' | 'line'
 * @param say    a value in words ("7h 20m")
 * @param axis   a value as short as it goes, for the scale ("7h"); say when left out
 * @param domain [low, high] when the scale is fixed (a score of 100)
 * @param steps  what the scale may count in (sleep: whole hours)
 */
export function dayChart({ label, points, kind = 'bar', say, axis = say, domain, steps }) {
  const values = points.map(p => p.value);
  const known = values.filter(v => v != null);
  const tip = h('div', { class: 'chart-tip', hidden: true, attrs: { role: 'status' } });
  const box = h('div', { class: 'chart' }, tip);
  if (!known.length) return box;
  let [low, high] = domain ?? (kind === 'bar' ? [0, Math.max(...known)] : [Math.min(...known), Math.max(...known)]);
  if (!domain && kind === 'line') { const pad = Math.max((high - low) * 0.15, 2); low -= pad; high += pad; }
  if (high <= low) high = low + 1;
  const marks = ticks(low, high, 3, steps);
  let at = null, width = 0, show = () => {};

  const draw = () => {
    const wide = Math.round(box.clientWidth);
    if (!wide || wide === width) return;
    width = wide;
    const slot = (width - LEFT - RIGHT) / points.length;
    const x = i => LEFT + slot * (i + 0.5);
    const y = v => TOP + (HEIGHT - TOP - BOTTOM) * (1 - (v - low) / (high - low));
    const svg = s('svg', { width, height: HEIGHT, viewBox: `0 0 ${width} ${HEIGHT}`, tabindex: '0', role: 'img',
      'aria-label': `${label}, ${calendarDay(points[0].day, false)} to ${calendarDay(points.at(-1).day, false)}. Arrow keys read each day.` });
    for (const v of marks) {
      svg.append(s('line', { class: 'chart-grid', x1: LEFT, x2: width - RIGHT, y1: Math.round(y(v)) + .5, y2: Math.round(y(v)) + .5 }),
        s('text', { class: 'chart-text', x: LEFT - 6, y: y(v) + 4, 'text-anchor': 'end' }, axis(v)));
    }
    svg.append(s('text', { class: 'chart-text', x: LEFT, y: HEIGHT - 4 }, calendarDay(points[0].day, false)),
      s('text', { class: 'chart-text', x: width - RIGHT, y: HEIGHT - 4, 'text-anchor': 'end' }, calendarDay(points.at(-1).day, false)));
    const cross = s('line', { class: 'chart-cross', y1: TOP, y2: HEIGHT - BOTTOM, visibility: 'hidden' });
    const drawn = [];
    if (kind === 'bar') {
      const thick = Math.max(1, Math.min(24, slot - 2)), base = y(low);
      values.forEach((v, i) => {
        if (v == null) return;
        const top = Math.min(y(v), base - (v > low ? 1 : 0)), r = Math.min(4, thick / 2, base - top), l = x(i) - thick / 2;
        drawn[i] = s('path', { class: 'chart-bar', d: `M${l} ${base}V${top + r}Q${l} ${top} ${l + r} ${top}H${l + thick - r}Q${l + thick} ${top} ${l + thick} ${top + r}V${base}Z` });
        svg.append(drawn[i]);
      });
    } else {
      svg.append(cross);
      const lines = runs(values);
      for (const run of lines) {
        if (run.length > 1) svg.append(s('path', { class: 'chart-line', d: run.map((i, n) => `${n ? 'L' : 'M'}${x(i)} ${y(values[i])}`).join('') }));
      }
      // The latest has its dot, and so does a day with none beside it, which no line would show.
      for (const i of new Set([...lines.filter(r => r.length === 1).map(r => r[0]), lines.at(-1).at(-1)])) svg.append(s('circle', { class: 'chart-dot', cx: x(i), cy: y(values[i]), r: 4 }));
    }
    const on = s('circle', { class: 'chart-dot', r: 5, visibility: 'hidden' });
    if (kind === 'line') svg.append(on);
    show = i => {
      if (at != null) drawn[at]?.classList.remove('on');
      at = i;
      tip.hidden = i == null;
      for (const mark of [cross, on]) mark.setAttribute('visibility', 'hidden');
      if (i == null) return;
      const v = values[i];
      drawn[i]?.classList.add('on');
      if (kind === 'line') {
        cross.setAttribute('visibility', 'visible');
        cross.setAttribute('x1', x(i));
        cross.setAttribute('x2', x(i));
        if (v != null) { on.setAttribute('visibility', 'visible'); on.setAttribute('cx', x(i)); on.setAttribute('cy', y(v)); }
      }
      tip.replaceChildren(h('strong', { text: v == null ? 'No reading' : say(v) }), h('span', { text: calendarDay(points[i].day) }));
      tip.style.left = `${Math.min(Math.max(x(i) - tip.offsetWidth / 2, 0), width - tip.offsetWidth)}px`;
    };
    const place = e => Math.min(points.length - 1, Math.max(0, Math.floor((e.clientX - svg.getBoundingClientRect().left - LEFT) / slot)));
    svg.addEventListener('pointermove', e => show(place(e)));
    svg.addEventListener('pointerdown', e => show(place(e)));
    svg.addEventListener('pointerleave', () => show(null));
    svg.addEventListener('focus', () => { if (at == null && svg.matches(':focus-visible')) show(points.length - 1); });
    svg.addEventListener('blur', () => show(null));
    svg.addEventListener('keydown', e => {
      const by = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
      if (!by) return;
      e.preventDefault();
      show(Math.min(points.length - 1, Math.max(0, (at ?? points.length) + by)));
    });
    at = null;
    tip.hidden = true;
    box.replaceChildren(svg, tip);
  };
  new ResizeObserver(draw).observe(box);
  return box;
}

/**
 * Amounts over time, each bar stacked from its parts. The pointer or the arrow keys read a bar; a click or Enter opens it.
 * @param points [{ name: 'Tuesday, Dec 22', short: 'Dec 22', parts: [{ name, color, value }] }], oldest first, parts from the bottom up
 * @param say    a value in words
 * @param axis   a value as short as it goes, for the scale
 * @param onpick called with a bar's position when it's opened; left out when there's nothing under a bar
 */
export function stackChart({ label, points, say, axis = say, onpick }) {
  const tip = h('div', { class: 'chart-tip stacked', hidden: true, attrs: { role: 'status' } });
  const box = h('div', { class: 'chart tall' }, tip);
  const sums = points.map(p => p.parts.reduce((n, part) => n + part.value, 0));
  const high = Math.max(...sums) || 1;
  const marks = ticks(0, high, 4), left = 12 + 7 * Math.max(...marks.map(v => axis(v).length));
  let at = null, width = 0;

  const draw = () => {
    const wide = Math.round(box.clientWidth);
    if (!wide || wide === width) return;
    width = wide;
    const slot = (width - left - RIGHT) / points.length, thick = Math.max(1, Math.min(24, slot - (slot > 4 ? 2 : 0.5))), gap = thick > 8 ? 2 : thick > 3 ? 1 : 0;
    const x = i => left + slot * (i + 0.5);
    const y = v => TOP + (STACK_HEIGHT - TOP - BOTTOM) * (1 - v / high);
    const svg = s('svg', { width, height: STACK_HEIGHT, viewBox: `0 0 ${width} ${STACK_HEIGHT}`, tabindex: '0', role: 'img', class: onpick ? 'opens' : '',
      'aria-label': `${label}, ${points[0].name} to ${points.at(-1).name}. Arrow keys read each bar${onpick ? ', Enter opens it' : ''}.` });
    for (const v of marks) {
      svg.append(s('line', { class: 'chart-grid', x1: left, x2: width - RIGHT, y1: Math.round(y(v)) + .5, y2: Math.round(y(v)) + .5 }),
        s('text', { class: 'chart-text', x: left - 6, y: y(v) + 4, 'text-anchor': 'end' }, axis(v)));
    }
    // As many of the times as fit under the bars, evenly apart (hours by 3, 6 or 12, so days start at one).
    const every = [1, 2, 3, 6, 12, 24, 48].find(n => n * slot >= 58) ?? Math.ceil(58 / slot);
    points.forEach((p, i) => {
      if (i % every) return;
      const half = p.short.length * 3.2, middle = Math.min(Math.max(x(i), left + half), width - half);
      svg.append(s('text', { class: 'chart-text', x: middle, y: STACK_HEIGHT - 4, 'text-anchor': 'middle' }, p.short));
    });
    const bars = points.map((p, i) => {
      const bar = s('g', { class: 'chart-stack' }), l = x(i) - thick / 2, parts = p.parts.filter(part => part.value > 0);
      let sum = 0;
      parts.forEach((part, n) => {
        const base = y(sum) - (n ? gap : 0), top = Math.min(y(sum += part.value), base - 1);
        const r = n === parts.length - 1 ? Math.min(4, thick / 2, base - top) : 0;
        const fill = s('path', { d: `M${l} ${base}V${top + r}Q${l} ${top} ${l + r} ${top}H${l + thick - r}Q${l + thick} ${top} ${l + thick} ${top + r}V${base}Z` });
        fill.style.fill = part.color;
        bar.append(fill);
      });
      svg.append(bar);
      return bar;
    });
    const show = i => {
      if (at != null) bars[at].classList.remove('on');
      at = i;
      svg.classList.toggle('reading', i != null);
      tip.hidden = i == null;
      if (i == null) return;
      bars[i].classList.add('on');
      tip.replaceChildren(h('span', { text: points[i].name }), h('strong', { text: sums[i] ? say(sums[i]) : 'Nothing' }),
        ...points[i].parts.filter(part => part.value > 0).reverse()
          .map(part => h('div', { class: 'chart-tip-part' }, swatch(part.color), h('span', { text: part.name }), h('b', { text: say(part.value) }))));
      // Beside the bar it reads, on the side with room.
      const right = x(i) + thick / 2 + 10;
      tip.style.left = `${right + tip.offsetWidth <= width ? right : Math.max(0, x(i) - thick / 2 - 10 - tip.offsetWidth)}px`;
    };
    const place = e => Math.min(points.length - 1, Math.max(0, Math.floor((e.clientX - svg.getBoundingClientRect().left - left) / slot)));
    let ready = true;  // a finger's first tap reads a bar, and its second opens it
    svg.addEventListener('pointerdown', e => { const i = place(e); ready = e.pointerType !== 'touch' || at === i; show(i); });
    svg.addEventListener('pointermove', e => { if (e.pointerType !== 'touch') show(place(e)); });
    svg.addEventListener('pointerleave', e => { if (e.pointerType !== 'touch') show(null); });
    svg.addEventListener('click', e => { const i = place(e); if (ready && sums[i]) onpick?.(i); });
    svg.addEventListener('focus', () => { if (at == null && svg.matches(':focus-visible')) show(points.length - 1); });
    svg.addEventListener('blur', () => show(null));
    svg.addEventListener('keydown', e => {
      if (e.key === 'Enter' && at != null && sums[at]) { onpick?.(at); return; }
      const by = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
      if (!by) return;
      e.preventDefault();
      show(Math.min(points.length - 1, Math.max(0, (at ?? points.length) + by)));
    });
    at = null;
    tip.hidden = true;
    box.replaceChildren(svg, tip);
  };
  new ResizeObserver(draw).observe(box);
  return box;
}

/** A series' colour, beside its name. */
export function swatch(color) {
  const mark = h('i', { class: 'swatch' });
  mark.style.background = color;
  return mark;
}
