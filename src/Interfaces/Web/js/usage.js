// Usage: the tokens Delta and each workspace used and what they cost, over hours, days or months (UsageReport.cs). One report
// is read for the range; how it's split, measured and narrowed is worked out here, so those change at once.
import { api, h, icon, button, placeholder, workspaceTitle, calendarDay, today, SignedOut } from './ui.js';
import { stackChart, swatch } from './chart.js';
import { jobName, EFFORTS, ENGINES, modelName, addDays, daysIn, monthStart, moved, slots, stepsFor, usualStep, tokens, MEASURES, total, groups, money, moneyShort, count, short } from './usage-numbers.js';

// [name, days]; 0 is this month and the eleven before it.
const RANGES = [['Today', 1], ['7 days', 7], ['30 days', 30], ['90 days', 90], ['12 months', 0]];
const MOST_DAYS = 400;  // as many as a report covers
const MEASURE = {
  cost: { label: 'Cost', say: money, axis: moneyShort },
  tokens: { label: 'Tokens', say: n => `${count(n)} tokens`, axis: short },
  requests: { label: 'Calls', say: n => `${count(n)} call${n === 1 ? '' : 's'}`, axis: short },
};
const STEP = { hour: 'Hour', day: 'Day', month: 'Month' };

const placeName = place => place === 'delta' ? 'Delta' : workspaceTitle(place);

// Told apart by colour on this page's surface, colour blindness included; a ninth and on are counted together as Other.
const COLORS = ['#338ced', '#e76624', '#00a888', '#d28e05', '#e24d8b', '#0aac23', '#9887ef', '#eb6263'], OTHER = '#8b91b5';
const SPLIT = {
  place: { label: 'Space', of: r => r.place, name: placeName, first: ['delta'] },
  model: { label: 'Model', of: r => r.model, name: modelName, first: ['claude-haiku-5-5', 'claude-sonnet-5-5', 'claude-opus-5-5'] },
  effort: { label: 'Effort', of: r => r.effort, name: e => EFFORTS[e] ?? e, first: ['low', 'medium', 'high', 'default', 'none', 'unknown'] },
  engine: { label: 'Engine', of: r => r.engine, name: e => ENGINES[e] ?? e, first: ['claude', 'ollama'] },
};
// What has had a colour keeps it: narrowing the page or moving through time never repaints what stays.
for (const s of Object.values(SPLIT)) s.slots = new Map(s.first.map((key, i) => [key, i]));
const slotOf = (by, key) => SPLIT[by].slots.get(key) ?? COLORS.length;
const colorOf = (by, key) => COLORS[slotOf(by, key)] ?? OTHER;

let els, report = null, loading = 0, from = '', to = '', step = 'day', range = 30, place = '', measure = 'cost', split = 'place';
let back = [];  // the ranges bars were opened from

export function mount(section) {
  els = {
    ranges: h('div', { class: 'tabs', attrs: { role: 'group', 'aria-label': 'How long' } }),
    from: h('input', { type: 'date', onchange: custom, attrs: { 'aria-label': 'From' } }),
    to: h('input', { type: 'date', onchange: custom, attrs: { 'aria-label': 'To' } }),
    before: button('Earlier', { icon: 'chevron', kind: 'ghost', iconOnly: true, onclick: () => move(-1) }),
    after: button('Later', { icon: 'chevron', kind: 'ghost', iconOnly: true, onclick: () => move(1) }),
    steps: h('div', { class: 'tabs', attrs: { role: 'group', 'aria-label': 'A bar for each' } }),
    place: h('select', { onchange: () => { place = els.place.value; render(); }, attrs: { 'aria-label': 'Space' } }),
    body: h('div', { class: 'usage-body' }),
  };
  section.classList.add('view-usage');
  section.append(h('header', { class: 'page-head' }, h('h2', { text: 'Usage over time' }), els.place),
    h('div', { class: 'usage-filters' }, els.ranges, h('div', { class: 'usage-dates' }, els.before, els.from, h('span', { text: 'to' }), els.to, els.after), els.steps),
    els.body);
}

export function show() {
  if (range != null) lately(range);  // left open overnight, the last 30 days are still the last 30
  load();
}

function lately(days) {
  range = days;
  to = today();
  from = days ? addDays(to, 1 - days) : monthStart(to, -11);
  settle();
}

/** The step stays as chosen while the range can be cut that way. */
function settle() {
  if (!stepsFor(from, to).includes(step)) step = usualStep(from, to);
}

/** Another range, from the filters: no bar was opened to get to it. */
function go(start, end) {
  [from, to] = [start, end];
  range = null;
  back = [];
  settle();
  load();
}

function custom() {
  if (!els.from.value || !els.to.value) return;
  const [start, end] = [els.from.value, els.to.value].sort();
  go(daysIn(start, end) > MOST_DAYS ? addDays(end, 1 - MOST_DAYS) : start, end);
}

const move = way => go(...moved(from, to, way, today()));

/** A month's bar opens its days, and a day's its hours. */
function open(at) {
  back.push({ from, to, step, range });
  range = null;
  if (step === 'month') {
    const last = addDays(monthStart(`${at}-01`, 1), -1);
    [from, to, step] = [`${at}-01`, last > today() ? today() : last, 'day'];
    settle();
  } else [from, to, step] = [at, at, 'hour'];
  load();
}

async function load() {
  const turn = ++loading;
  controls();
  if (!report) placeholder(els.body, 'Loading…');
  els.body.classList.add('loading');
  try {
    const got = await api('GET', `/usage/report?${new URLSearchParams({ from, to, by: step })}`);
    if (turn !== loading) return;
    report = got;
    giveColors();
    render();
  } catch (e) {
    if (turn !== loading || e instanceof SignedOut) return;
    report = null;
    placeholder(els.body, `Couldn't load: ${e.message}`, 'bad');
  } finally {
    if (turn === loading) els.body.classList.remove('loading');
  }
}

/** Each new workspace and model gets the next colour, the most used model first. */
function giveColors() {
  const give = (by, keys) => { for (const key of keys) if (!SPLIT[by].slots.has(key)) SPLIT[by].slots.set(key, SPLIT[by].slots.size); };
  give('place', report.places.map(p => p.id));
  give('model', [...groups(report.buckets, r => r.model)].map(([key, rows]) => [key, tokens(total(rows))]).sort((a, b) => b[1] - a[1]).map(([key]) => key));
}

const tab = (label, on, onclick) => h('button', { class: 'tab', type: 'button', text: label, onclick, attrs: { 'aria-pressed': String(on) } });

const tabsOf = (label, options, chosen, choose) => h('div', { class: 'tabs', attrs: { role: 'group', 'aria-label': label } },
  ...Object.entries(options).map(([key, option]) => tab(option.label, key === chosen, () => { choose(key); render(); })));

function controls() {
  els.ranges.replaceChildren(...RANGES.map(([label, days]) => tab(label, range === days, () => {
    back = [];
    lately(days);
    step = usualStep(from, to);
    load();
  })));
  els.from.value = from;
  els.to.value = to;
  els.from.max = els.to.max = today();
  els.after.disabled = to >= today();
  const steps = stepsFor(from, to);
  els.steps.hidden = steps.length < 2;
  els.steps.replaceChildren(...steps.map(s => tab(STEP[s], step === s, () => { step = s; load(); })));
}

function render() {
  const ids = report.places.map(p => p.id);
  if (!ids.includes(place)) place = '';
  els.place.replaceChildren(h('option', { value: '', text: 'Delta and every space' }), ...ids.map(id => h('option', { value: id, text: placeName(id) })));
  els.place.value = place;
  els.place.hidden = ids.length < 2;

  const here = r => !place || r.place === place;
  const rows = report.buckets.filter(here), jobs = report.jobs.filter(here), sum = total(rows), any = sum.requests > 0;
  els.body.replaceChildren(...[
    tiles(rows, sum),
    chart(rows),
    ...notes(rows, sum).map(text => h('p', { class: 'hint', text })),
    any && h('div', { class: 'usage-lists' },
      ...['place', 'model', 'effort', 'engine'].filter(by => by !== 'place' || !place && ids.length > 1)
        .map(by => list(SPLIT[by].label, rows, SPLIT[by].of, SPLIT[by].name, key => colorOf(by, key))),
      list('What for', jobs, r => r.job, jobName, () => 'var(--act)')),
    any && table(rows),
    h('p', { class: 'hint', text: "Cost is at Anthropic's list prices, each call priced as it was made. Credit your plan includes isn't taken off. Local models cost nothing." }),
  ].filter(Boolean));
}

/** What the numbers leave out. */
function notes(rows, sum) {
  const said = [], silent = report.places.filter(p => !p.reported && (!place || p.id === place)).map(p => placeName(p.id));
  if (silent.length) said.push(`Nothing has come from ${silent.join(', ')} yet: a space sends its usage once it's updated and has used a model.`);
  if (sum.unpriced) {
    const which = [...new Set(rows.filter(r => r.figures.unpriced).map(r => modelName(r.model)))];
    said.push(`The cost leaves out ${count(sum.unpriced)} tokens on ${which.join(', ')}: Delta doesn't know the price.`);
  }
  const loose = total(rows.filter(r => r.at == null));
  if (loose.requests) said.push(`${count(tokens(loose))} tokens (${money(loose.cost)}) were counted before hours were kept: they're in the totals but have no bar here. By day, they do.`);
  return said;
}

function tile(label, value, sub) {
  return h('div', { class: 'stat' }, h('span', { class: 'stat-label', text: label }), h('span', { class: 'stat-value', text: value }),
    sub ? h('span', { class: 'hint', text: sub }) : null);
}

function tiles(rows, sum) {
  // A day's average is over the days since anything was counted, not the empty ones before Delta kept count.
  const first = rows.map(r => r.at?.slice(0, 10) ?? from).sort()[0] ?? from, start = first.length === 7 ? `${first}-01` : first;
  const days = daysIn(start > from ? start : from, to), claude = total(rows.filter(r => r.engine === 'claude')), local = total(rows.filter(r => r.engine === 'ollama'));
  const prompt = f => f.input + f.cacheRead + f.cacheWrite;
  const inOut = f => `${short(prompt(f))} in, ${short(f.output)} out`;
  return h('div', { class: 'stats' },
    tile('Cost', money(sum.cost), days > 1 ? `${money(sum.cost / days)} a day` : ''),
    tile('Tokens', short(tokens(sum)), inOut(sum)),
    tile('On Claude', short(tokens(claude)), prompt(claude) ? `${Math.round(claude.cacheRead / prompt(claude) * 100)}% of its input from cache` : ''),
    tile('On local models', short(tokens(local)), tokens(local) ? inOut(local) : ''),
    tile('Calls', count(sum.requests), sum.searches ? `${count(sum.searches)} web search${sum.searches === 1 ? '' : 'es'}` : ''));
}

/** A bar's time: in full, and as short as goes under it. */
function named(at) {
  if (step === 'month') {
    const date = new Date(`${at}-15T12:00:00`);
    return { name: date.toLocaleDateString(undefined, { month: 'long', year: 'numeric' }), short: date.toLocaleDateString(undefined, { month: 'short' }) };
  }
  if (step === 'day') return { name: calendarDay(at), short: calendarDay(at, false) };
  const day = at.slice(0, 10), hour = new Date(`${at}:00:00`).toLocaleTimeString(undefined, { hour: 'numeric' });
  return { name: `${calendarDay(day)}, ${hour}`, short: from !== to && at.endsWith('T00') ? calendarDay(day, false) : hour };
}

function chart(rows) {
  const { of, name } = SPLIT[split], value = MEASURES[measure], { label, say, axis } = MEASURE[measure];
  const key = r => slotOf(split, of(r)) < COLORS.length ? of(r) : '';  // '' is Other
  const called = k => k === '' ? 'Other' : name(k);
  const drawn = rows.filter(r => r.at != null && value(r.figures) > 0);
  const keys = [...groups(drawn, key).keys()].sort((a, b) => slotOf(split, a) - slotOf(split, b));
  const times = groups(drawn, r => r.at), all = slots(from, to, step), opens = step !== 'hour';
  const points = all.map(at => {
    const mine = groups(times.get(at) ?? [], key);
    return { ...named(at), parts: keys.map(k => ({ name: called(k), color: colorOf(split, k), value: value(total(mine.get(k) ?? [])) })) };
  });
  return h('section', { class: 'card usage-chart' },
    h('div', { class: 'usage-chart-head' },
      back.length ? button('Back', { icon: 'back', kind: 'ghost', onclick: () => { ({ from, to, step, range } = back.pop()); load(); } }) : null,
      tabsOf('Measure', MEASURE, measure, key => { measure = key; }),
      h('div', { class: 'usage-split' }, h('span', { class: 'hint', text: 'Split by' }), tabsOf('Split by', SPLIT, split, key => { split = key; }))),
    drawn.length ? stackChart({ label: `${label} by ${STEP[step].toLowerCase()}`, points, say, axis, onpick: opens ? i => open(all[i]) : undefined })
      : h('p', { class: 'empty', text: rows.length && measure === 'cost' ? 'Nothing here cost anything.' : 'Nothing used in this time.' }),
    keys.length ? h('ul', { class: 'usage-legend' }, ...keys.map(k => h('li', {}, swatch(colorOf(split, k)), h('span', { text: called(k) })))) : null,
    opens && drawn.length ? h('p', { class: 'hint', text: `Open a bar to see its ${step === 'month' ? 'days' : 'hours'}.` }) : null);
}

/** Each one's share of what the chart measures, the biggest first. */
function list(title, rows, of, name, color) {
  const value = MEASURES[measure];
  const found = [...groups(rows, of)].map(([key, mine]) => ({ key, sum: total(mine) })).sort((a, b) => value(b.sum) - value(a.sum) || tokens(b.sum) - tokens(a.sum));
  const all = found.reduce((n, f) => n + value(f.sum), 0) || 1;
  return h('section', { class: 'card usage-list' }, h('h2', { text: title }), ...found.map(({ key, sum }) => {
    const share = value(sum) / all, bar = h('i', {});
    bar.style.width = `${share * 100}%`;
    bar.style.background = color(key);
    const cost = sum.unpriced && !sum.cost ? 'No known price' : money(sum.cost);
    const facts = { cost, tokens: `${short(tokens(sum))} tokens`, requests: MEASURE.requests.say(sum.requests) };
    const { [measure]: main, ...rest } = facts;
    return h('div', { class: 'usage-share' },
      h('div', { class: 'usage-share-head' }, h('span', { text: name(key) }), h('strong', { text: main })),
      h('div', { class: 'usage-meter' }, share ? bar : null),
      h('span', { class: 'hint', text: [share && share < 0.01 ? '<1%' : `${Math.round(share * 100)}%`, ...Object.values(rest)].join(' · ') }));
  }));
}

function table(rows) {
  const { of, name, label } = SPLIT[split];
  const heads = [STEP[step], label, 'Cost', 'Calls', 'Input', 'Output', 'Cache read', 'Cache written'];
  const line = (first, ...cells) => h('tr', {}, h('th', { text: first, attrs: { scope: 'row' } }), ...cells.map(text => h('td', { text })));
  const numbers = f => [f.unpriced && !f.cost ? 'No known price' : money(f.cost), count(f.requests), count(f.input), count(f.output), count(f.cacheRead), count(f.cacheWrite)];
  const times = [...groups(rows, r => r.at ?? '')].sort((a, b) => a[0] < b[0] ? 1 : -1);
  return h('details', { class: 'wellness-table' }, h('summary', { text: 'As numbers' }),
    h('div', { class: 'table-scroll' }, h('table', {},
      h('thead', {}, h('tr', {}, ...heads.map(text => h('th', { text, attrs: { scope: 'col' } })))),
      h('tbody', {}, line('Total', '', ...numbers(total(rows))),
        ...times.flatMap(([at, mine]) => [...groups(mine, of)].map(([key, some]) => line(at ? named(at).name : 'Hour not kept', name(key), ...numbers(total(some)))))))));
}
