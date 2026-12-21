// Wellness: how you slept and recovered, the last weeks, workouts, and where it all comes from (HealthApi.cs). Each workspace
// has its own; the ones with any are here, one at a time. What you type in fills what a source like Garmin doesn't know.
import { engineApi, h, icon, button, toast, attempt, placeholder, dialog, confirmDialog, field, pageWorkspaces, chosenWorkspace, workspaceTitle, when, calendarDay, SignedOut } from './ui.js';
import { historyButton } from './history.js';
import { dayChart } from './chart.js';

const RANGES = [7, 30, 90];
const SOURCE = { garmin: 'Garmin', healthConnect: 'Health Connect', manual: 'you' };
const MILE = 1609.344;

const duration = m => m >= 60 ? `${Math.floor(m / 60)}h ${String(Math.round(m % 60)).padStart(2, '0')}m` : `${Math.round(m)}m`;
const whole = n => Math.round(n).toLocaleString();

// What's worth following over weeks. One chart each: they share no scale.
const TRENDS = [
  { key: 'sleepMinutes', label: 'Sleep', kind: 'bar', say: duration, axis: m => `${m / 60}h`, steps: [60, 120, 180, 240, 300, 480] },
  { key: 'restingHr', label: 'Resting heart rate', kind: 'line', say: n => `${whole(n)} bpm`, axis: whole },
  { key: 'hrvMs', label: 'HRV', kind: 'line', say: n => `${whole(n)} ms`, axis: whole },
  { key: 'bodyBatteryHigh', label: 'Body Battery, at its fullest', kind: 'line', say: whole, domain: [0, 100] },
  { key: 'steps', label: 'Steps', kind: 'bar', say: n => `${whole(n)} steps`, axis: n => n >= 1000 ? `${n / 1000}K` : String(n) },
];

let els, places = [], place = '', data = new Map(), missing = [], range = 30, loading = 0, looking = 0, visible = false, numbers = false, sourceList = null;

export function mount(section) {
  els = {
    where: h('span', { class: 'wellness-where' }),
    note: h('p', { class: 'hint tone-warn', hidden: true }),
    body: h('div', { class: 'wellness-body' }),
  };
  section.append(h('header', { class: 'page-head' }, h('h1', { text: 'Wellness' }), els.where), els.note, els.body);
}

export function show() {
  visible = true;
  load();
}

export function hide() {
  visible = false;
  clearTimeout(looking);
}

const mine = () => data.get(place);
const has = d => d.days.length > 0 || d.workouts.length > 0 || d.sources.some(s => !s.unavailable || s.lastSync);

async function load() {
  const turn = ++loading;
  clearTimeout(looking);
  if (!data.size) placeholder(els.body, 'Loading…');
  try {
    const all = (await pageWorkspaces(true)).list.map(p => p.name), lost = [], found = new Map();
    await Promise.all(all.map(async name => {
      try {
        found.set(name, await engineApi('GET', '/wellness?days=90', undefined, name));
      } catch (e) {
        if (e instanceof SignedOut) throw e;
        lost.push(name);
        if (data.has(name)) found.set(name, data.get(name));  // what it said last, so a missed answer doesn't change the page
      }
    }));
    if (turn !== loading) return;
    data = found;
    missing = lost;
    const known = all.filter(name => found.has(name)), full = known.filter(name => has(found.get(name)));
    places = full.length ? full : known;
    if (!places.includes(place)) place = places.includes(chosenWorkspace()) ? chosenWorkspace() : places[0] ?? '';
    render();
  } catch (e) {
    if (turn === loading && !(e instanceof SignedOut)) placeholder(els.body, `Couldn't load: ${e.message}`, 'bad');
  }
}

/** While something is being fetched, looks again until it's in. Only the sources are drawn meanwhile: what's being read stays put. */
function lookAgain() {
  clearTimeout(looking);
  if (!visible || !mine()?.sources.some(s => s.syncing)) return;
  const [turn, where] = [loading, place];
  looking = setTimeout(async () => {
    let fresh = null;
    try {
      fresh = await engineApi('GET', '/wellness?days=90', undefined, where);
    } catch (e) {
      if (e instanceof SignedOut) return;
    }
    if (turn !== loading || where !== place) return;
    if (fresh) data.set(where, fresh);
    if (!fresh || fresh.sources.some(s => s.syncing)) {
      if (fresh) drawSources(fresh);
      lookAgain();
    } else render();
  }, 4000);
}

/** To the workspace it was asked for in, whichever is shown by the time it goes. */
async function change(where, what, method, path, body, says) {
  const ok = await attempt(what, () => engineApi(method, path, body, where));
  if (ok && says) toast(says);
  await load();
  return ok;
}

function render() {
  els.note.hidden = !missing.length;
  const [old, none] = [missing.filter(p => data.has(p)), missing.filter(p => !data.has(p))].map(list => list.map(workspaceTitle).join(', '));
  els.note.textContent = [none && `Out of touch, so not shown: ${none}.`, old && `Out of touch, so this may be old: ${old}.`].filter(Boolean).join(' ');
  els.where.replaceChildren();
  if (places.length > 1) {
    const pick = h('select', { attrs: { 'aria-label': 'Workspace' } }, ...places.map(p => h('option', { value: p, text: workspaceTitle(p) })));
    pick.value = place;
    pick.addEventListener('change', () => { place = pick.value; render(); });
    els.where.append(pick);
  }
  const d = mine();
  if (!d) { placeholder(els.body, 'No workspace answered. Try again in a moment.'); return; }
  const add = h('div', { class: 'wellness-add' }, button('Fill in a day', { icon: 'edit', kind: 'soft', onclick: () => editDay(d) }),
    button('Add a workout', { icon: 'add', kind: 'soft', onclick: () => addWorkout() }));
  els.body.replaceChildren(...[
    d.days.length ? today(d) : h('p', { class: 'empty', text: 'Nothing yet. Connect Garmin below, or type in a day yourself.' }),
    add, d.days.length ? trends(d) : null, workouts(d), sources(d)].filter(Boolean));
  lookAgain();
}

// ---- today -------------------------------------------------------------------------------------------------

function today(d) {
  const latest = d.days[0], now = latest.day === d.today;
  const tile = (label, value, sub) => value == null ? null : h('div', { class: 'stat' }, h('span', { class: 'stat-label', text: label }),
    h('span', { class: 'stat-value', text: value }), sub ? h('span', { class: 'hint', text: sub }) : null);
  const asleep = [latest.sleepScore != null ? `Score ${latest.sleepScore}` : '', latest.deepMinutes != null ? `${duration(latest.deepMinutes)} deep` : '',
    latest.remMinutes != null ? `${duration(latest.remMinutes)} REM` : ''].filter(Boolean).join(' · ');
  // Now, today; of a day that's over, how full it got.
  const battery = now ? latest.bodyBatteryNow ?? latest.bodyBatteryHigh : latest.bodyBatteryHigh ?? latest.bodyBatteryNow;
  return h('section', { class: 'wellness-section' },
    h('h2', { class: 'section-title', text: now ? 'Today' : calendarDay(latest.day) }),
    latest.low ? h('p', { class: 'wellness-low' }, icon('warning', 20), h('span', { text: now ? 'Low recovery. Your morning brief goes easier on days like this.' : 'Low recovery that day.' })) : null,
    h('div', { class: 'stats' },
      tile('Sleep', latest.sleepMinutes != null ? duration(latest.sleepMinutes) : null, asleep),
      tile(latest.bodyBatteryNow != null && now ? 'Body Battery now' : 'Body Battery', battery,
        [latest.bodyBatteryHigh != null ? `High ${latest.bodyBatteryHigh}` : '', latest.bodyBatteryLow != null ? `low ${latest.bodyBatteryLow}` : ''].filter(Boolean).join(', ')),
      tile('Resting heart rate', latest.restingHr != null ? `${latest.restingHr} bpm` : null),
      tile('HRV', latest.hrvMs != null ? `${whole(latest.hrvMs)} ms` : latest.hrvStatus, latest.hrvMs != null ? latest.hrvStatus : null),
      tile('Stress', latest.avgStress, 'Average, of 100'),
      tile('Steps', latest.steps != null ? whole(latest.steps) : null, latest.activeMinutes != null ? `${latest.activeMinutes} active minutes` : null)),
    latest.sleepMinutes == null && now ? h('p', { class: 'hint', text: "Last night's sleep isn't in yet." }) : null);
}

// ---- the last weeks ----------------------------------------------------------------------------------------

/** Every day of the range, oldest first, whether or not it has anything. */
function span(d) {
  const byDay = new Map(d.days.map(x => [x.day, x]));
  const [y, m, last] = d.today.split('-').map(Number);
  return Array.from({ length: range }, (_, i) => {
    const day = new Date(Date.UTC(y, m - 1, last - (range - 1 - i))).toISOString().slice(0, 10);
    return byDay.get(day) ?? { day };
  });
}

function trends(d) {
  const days = span(d);
  const tabs = h('div', { class: 'tabs', attrs: { role: 'group', 'aria-label': 'How far back' } }, ...RANGES.map(n => h('button', { class: 'tab', type: 'button', text: `${n} days`,
    attrs: { 'aria-pressed': String(n === range) }, onclick: () => { range = n; render(); els.body.querySelector('.tab[aria-pressed="true"]')?.focus(); } })));
  const cards = TRENDS.map(t => {
    const known = days.filter(x => x[t.key] != null);
    if (!known.length) return null;
    const average = known.reduce((sum, x) => sum + x[t.key], 0) / known.length;
    return h('div', { class: 'card trend' }, h('div', { class: 'trend-head' }, h('h3', { text: t.label }), h('span', { class: 'hint', text: `Average ${t.say(average)}` })),
      dayChart({ ...t, points: days.map(x => ({ day: x.day, value: x[t.key] ?? null })) }));
  }).filter(Boolean);
  return h('section', { class: 'wellness-section' }, h('div', { class: 'wellness-head' }, h('h2', { class: 'section-title', text: 'Trends' }), tabs),
    cards.length ? h('div', { class: 'trends' }, ...cards) : h('p', { class: 'empty', text: 'Nothing in these days.' }),
    cards.length ? table(days) : null);
}

/** The same numbers in rows: what the charts show, without a pointer. */
function table(days) {
  const cell = (x, t) => h('td', { text: x[t.key] == null ? '–' : t.say(x[t.key]) });
  return h('details', { class: 'wellness-table', open: numbers, ontoggle: e => { numbers = e.currentTarget.open; } }, h('summary', { text: 'Show the numbers' }), h('div', { class: 'table-scroll' }, h('table', {},
    h('thead', {}, h('tr', {}, h('th', { text: 'Day' }), ...TRENDS.map(t => h('th', { text: t.label })))),
    h('tbody', {}, ...[...days].reverse().filter(x => TRENDS.some(t => x[t.key] != null)).map(x => h('tr', {}, h('th', { attrs: { scope: 'row' }, text: calendarDay(x.day) }), ...TRENDS.map(t => cell(x, t))))))));
}

// ---- workouts ----------------------------------------------------------------------------------------------

const kindOf = type => { const s = (type || 'workout').replaceAll('_', ' ').toLowerCase(); return s[0].toUpperCase() + s.slice(1); };

function workouts(d) {
  const from = span(d)[0].day;
  const since = new Date(`${from}T00:00`);
  const list = d.workouts.filter(w => new Date(w.start) >= since);
  return h('section', { class: 'wellness-section' }, h('h2', { class: 'section-title', text: 'Workouts' }),
    list.length ? h('div', { class: 'list' }, ...list.map(workout)) : h('p', { class: 'empty', text: `None in the last ${range} days.` }));
}

function workout(w) {
  const where = place;
  const facts = [duration(w.durationMinutes), w.distanceMeters >= 100 ? `${(w.distanceMeters / MILE).toFixed(1)} mi` : '', w.avgHr ? `${w.avgHr} bpm on average` : '',
    w.calories ? `${whole(w.calories)} calories` : '', w.trainingLoad ? `load ${whole(w.trainingLoad)}` : ''].filter(Boolean).join(' · ');
  return h('div', { class: 'item' }, h('div', { class: 'item-row' }, icon('walk'),
    h('div', { class: 'item-main static' }, h('span', { class: 'item-title normal', text: kindOf(w.activityType) }), h('span', { class: 'item-sub wrap', text: facts }),
      h('span', { class: 'hint', text: `${when(w.start)} · from ${SOURCE[w.source] ?? w.source}` })),
    w.source === 'manual' ? historyButton({ kind: 'workout', item: w.id, name: kindOf(w.activityType), place, onchange: load }) : null,
    w.source === 'manual' ? button('Delete', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: async () => {
      if (await confirmDialog(`Delete this ${kindOf(w.activityType).toLowerCase()}?`, 'You can bring it back from History.', { ok: 'Delete', danger: true }))
        await change(where, "Couldn't delete it", 'DELETE', `/health/workouts/${w.id}`, undefined, 'Deleted.');
    } }) : null));
}

// ---- where it comes from -----------------------------------------------------------------------------------

function sources(d) {
  sourceList = h('div', { class: 'list' });
  drawSources(d);
  return h('section', { class: 'wellness-section' }, h('h2', { class: 'section-title', text: 'Where it comes from' }), sourceList);
}

function drawSources(d) {
  const where = place;
  sourceList.replaceChildren(...d.sources.map(s => {
    const on = h('input', { type: 'checkbox', checked: s.enabled, attrs: { 'aria-label': `${s.title}: on` } });
    on.addEventListener('change', () => change(where, "Couldn't change it", 'PUT', `/health/connectors/${s.name}`, { enabled: on.checked }, on.checked ? `${s.title} is on.` : `${s.title} is off. What it sent stays.`));
    const state = s.unavailable || (s.syncing ? `Fetching now.${s.lastSync ? '' : ' The first time takes a few minutes.'}` : s.lastSync ? `Last fetched ${when(s.lastSync)}` : 'Not fetched yet');
    return h('div', { class: 'item' }, h('div', { class: 'item-row wraps' }, icon('heart'),
      h('div', { class: 'item-main static' }, h('span', { class: 'item-title', text: s.title }), h('span', { class: 'item-sub wrap', text: state }),
        s.enabled && s.lastError && !s.syncing && !s.unavailable ? h('span', { class: 'item-sub wrap tone-warn', text: `The last try failed: ${s.lastError}` }) : null),
      s.unavailable ? h('a', { class: 'btn soft', href: `#settings/workspace/${encodeURIComponent(place)}/connectors`, text: 'Connect' }) : null,
      s.canSync && !s.unavailable && s.enabled ? button(s.syncing ? 'Fetching…' : 'Sync now', { icon: 'refresh', kind: 'ghost', disabled: s.syncing,
        onclick: () => change(where, "Couldn't fetch it", 'POST', `/health/connectors/${s.name}/sync`) }) : null,
      s.unavailable ? null : h('label', { class: 'check-line' }, on, h('span', { text: 'On' }))));
  }));
}

// ---- typing it in ------------------------------------------------------------------------------------------

/** "7:30", or "7.5" hours, in minutes; null when it's neither. */
export function minutesOf(text) {
  const clock = /^(\d{1,2}):([0-5]\d)$/.exec(text.trim());
  if (clock) return Number(clock[1]) * 60 + Number(clock[2]);
  return /^\d{1,2}(\.\d+)?$/.test(text.trim()) ? Math.round(Number(text) * 60) : null;
}
const clockOf = m => `${Math.floor(m / 60)}:${String(m % 60).padStart(2, '0')}`;

function editDay(d) {
  const where = place;
  // As far back as the page knows: a day it hasn't read would look empty.
  const [y, m, last] = d.today.split('-').map(Number);
  const first = new Date(Date.UTC(y, m - 1, last - 89)).toISOString().slice(0, 10);
  const date = h('input', { type: 'date', value: d.today, attrs: { min: first, max: d.today } });
  const box = h('div', { class: 'goal-fields' });
  let controls = [];
  const draw = () => {
    const known = d.days.find(x => x.day === date.value);
    controls = d.fields.map(f => {
      const value = known?.[f.name], from = value == null ? null : known.sources[f.name], timed = f.type === 'duration';
      const shown = value == null ? '' : timed ? clockOf(value) : String(value);
      const input = h('input', { value: shown, disabled: !!from && from !== 'manual',
        ...(timed ? { placeholder: '7:30', attrs: { inputmode: 'text', autocomplete: 'off' } } : { type: 'number', attrs: { min: String(f.min), max: String(f.max), step: 'any' } }) });
      return { f, input, shown, node: field(f.unit ? `${f.label} (${f.unit})` : f.label, input, { hint: input.disabled ? `From ${SOURCE[from] ?? from}` : timed ? 'Hours:minutes' : undefined }) };
    });
    box.replaceChildren(...controls.map(c => c.node));
  };
  date.addEventListener('change', draw);
  draw();
  return dialog({
    title: 'Fill in a day', wide: true,
    body: [field('Day', date), box, h('p', { class: 'hint', text: 'What your watch or phone knows stays as it is. Empty a number you typed before to take it away.' })],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Save', kind: 'primary', onclick: async () => {
        if (!date.value) { toast('Which day?'); return false; }
        if (date.value < first || date.value > d.today) { toast('Choose a day in the last 90.'); return false; }
        const values = {};
        for (const c of controls) {
          const text = c.input.value.trim();
          if (c.input.disabled || (text === c.shown && !c.input.validity.badInput)) continue;
          if (c.input.validity.badInput) { toast(`${c.f.label} isn't a number.`); return false; }
          values[c.f.name] = !text ? null : c.f.type === 'duration' ? minutesOf(text) : Number(text);
          if (text && values[c.f.name] == null) { toast(`Write ${c.f.label.toLowerCase()} as hours and minutes, like 7:30.`); return false; }
        }
        if (!Object.keys(values).length) return true;
        let answer;
        if (!await attempt("Couldn't save it", async () => { answer = await engineApi('PUT', `/health/days/${date.value}`, { values }, where); })) return false;
        toast(answer.kept.length ? `Saved, except ${answer.kept.join(', ').toLowerCase()}: a device already has that.` : 'Saved.');
        load();
        return true;
      } },
    ],
  });
}

function addWorkout() {
  const where = place;
  const local = new Date(Date.now() - 60 * 60000);
  const type = h('input', { attrs: { maxlength: '60', list: 'workout-kinds' }, placeholder: 'Running' });
  const kinds = h('datalist', { id: 'workout-kinds' }, ...['Running', 'Walking', 'Cycling', 'Strength', 'Swimming', 'Hiking', 'Yoga', 'Rowing'].map(k => h('option', { value: k })));
  const start = h('input', { type: 'datetime-local', value: new Date(local - local.getTimezoneOffset() * 60000).toISOString().slice(0, 16) });
  const number = (min, max, step = '1') => h('input', { type: 'number', attrs: { min, max, step } });
  const [minutes, miles, heart, calories] = [number('1', '1440'), number('0', '600', 'any'), number('25', '250'), number('0', '20000')];
  return dialog({
    title: 'Add a workout',
    body: [field('What was it?', type), kinds, field('Started', start), h('div', { class: 'goal-fields' }, field('Minutes', minutes), field('Miles (optional)', miles),
      field('Average heart rate (optional)', heart), field('Calories (optional)', calories))],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Add workout', kind: 'primary', onclick: async () => {
        if (!type.value.trim()) { toast('What was it?'); return false; }
        if (!start.value || !Number(minutes.value)) { toast('When did it start, and how long was it?'); return false; }
        if ([miles, heart, calories].some(i => i.validity.badInput)) { toast('Miles, heart rate and calories are numbers.'); return false; }
        const n = input => input.value === '' ? null : Number(input.value);
        let row;
        if (!await attempt("Couldn't add it", async () => { row = await engineApi('POST', '/health/workouts', { activityType: type.value.trim(), start: new Date(start.value).toISOString(),
          durationMinutes: Number(minutes.value), distanceMeters: n(miles) == null ? null : n(miles) * MILE, avgHr: n(heart), calories: n(calories) }, where); })) return false;
        toast(row.source === 'manual' ? 'Added.' : `${SOURCE[row.source] ?? row.source} already has that one, so it isn't added twice.`);
        load();
        return true;
      } },
    ],
  });
}
