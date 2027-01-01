// Settings › Advanced › What it learned: what Delta does with what it learned, and what the user can change about it. The weekly tidying
// (each workspace tidies its own memory, Delta its own, all together here) and bringing back what it set aside; how hard Delta
// thinks about each kind of question; the words it knows its tools by; its learning budget; and the log of what the user did
// with what it produced, which is what it learns from (LearningApi.cs).
import { api, engineApi, h, button, busy, toast, attempt, placeholder, pageWorkspaces, workspaceTitle, day, when, words, SignedOut } from './ui.js';
import { openHistory } from './history.js';

const HUB = '';  // Delta itself, among the places
const placeName = place => place === HUB ? 'Delta itself' : workspaceTitle(place);
const ask = (place, method, path, body) => place === HUB ? api(method, `/delta/learning${path}`, body) : engineApi(method, `/learning${path}`, body, place);
const capital = text => text ? text[0].toUpperCase() + text.slice(1) : '';
const plural = (n, one, many = `${one}s`) => `${n.toLocaleString()} ${n === 1 ? one : many}`;
const pill = (text, tone) => h('span', { class: `pill ${tone}`, text });

let els, places = [HUB], loading = 0, runs = [], checking = 0;
const open = new Set();          // the runs opened, by place and id
let allKinds = false, allPhrases = false, allOutcomes = false;

export function mount(section) {
  els = {
    note: h('p', { class: 'hint tone-warn', hidden: true }),
    runs: h('div', { class: 'list' }), run: h('div', { class: 'row-actions' }),
    routing: h('div', {}), phrases: h('div', {}), budget: h('div', {}),
    kind: h('select', { attrs: { 'aria-label': 'What it was about' } }), log: h('div', {}),
    tuning: h('div', {}),
    more: button('Show earlier', { kind: 'soft', onclick: () => busy(els.more, showLog(true)) }),
  };
  els.kind.append(h('option', { value: '', text: 'Everything' }), ...Object.entries(KINDS).map(([k, label]) => h('option', { value: k, text: label })));
  els.kind.addEventListener('change', () => { log = null; showLog(); });
  const card = (title, hint, ...children) => h('section', { class: 'card' }, h('h2', { text: title }), h('p', { class: 'hint', text: hint }), ...children);
  section.replaceChildren(h('div', { class: 'learning' }, els.note,
    card('The weekly tidying', 'Once a week Delta goes over what it remembers: facts a newer one replaced, what you told a desk about something that’s over, rules that say the same. Nothing is deleted. What you bring back stays.', els.runs, els.run),
    card('How hard it thinks', 'Delta starts most questions quickly and thinks longer about money. Where its answers keep going wrong it steps up by itself, and back down once they go well. Choose for a kind of question and Delta keeps to that.', els.routing),
    card('Words it knows its tools by', 'When Delta had to look for a tool, it remembers the words you used, so the next time it has the tool ready.', els.phrases),
    card('What learning may use today', 'Background reading and learning share a daily budget. Learning pauses first, so there’s always some left for what can’t wait.', els.budget),
    card('What you did with it', 'What Delta learns from: what you kept, turned down, corrected, undid or marked wrong, and what failed.', els.kind, els.log, h('div', {}, els.more)), els.tuning));
}

export async function show() {
  try {
    places = [HUB, ...(await pageWorkspaces()).list.map(p => p.name)];
  } catch (e) {
    if (e instanceof SignedOut) return;
  }
  log = null;
  loadTidying();
  loadRouting();
  showLog();
  els.tuning.replaceChildren((await import('./notebook.js')).tuned());
}

export function hide() { clearTimeout(checking); }

// ---- the weekly tidying, and the budget (what each place answers) -------------------------------------------

async function loadTidying() {
  const mine = ++loading, lost = [];
  clearTimeout(checking);
  if (!els.runs.childElementCount) { placeholder(els.runs, 'Loading…'); placeholder(els.budget, 'Loading…'); }
  const answers = (await Promise.all(places.map(async place => {
    try { return { place, ...await ask(place, 'GET', '/curation') }; }
    catch (e) { if (!(e instanceof SignedOut)) lost.push(place); return null; }
  }))).filter(Boolean);
  if (mine !== loading) return;
  els.note.hidden = !lost.length;
  els.note.textContent = lost.length ? `Out of touch, so not shown: ${lost.map(placeName).join(', ')}.` : '';
  runs = answers.flatMap(a => a.runs.map(r => ({ ...r, place: a.place, key: `${a.place}/${r.id}` }))).sort((a, b) => b.time.localeCompare(a.time));
  drawRuns(answers);
  drawBudget(answers);
  // One that's going shows when it's done.
  if (answers.some(a => a.running)) checking = setTimeout(() => { if (els.runs.isConnected && !els.runs.closest('[hidden]')) loadTidying(); }, 8000);
}

function drawRuns(answers) {
  const did = runs.filter(r => r.items), nothing = runs.filter(r => !r.items);
  const quiet = nothing.length ? h('p', { class: 'hint', text: `${did.length ? 'It also looked' : 'It looked'} ${nothing.length === 1 ? 'once' : `${nothing.length} times`} and found nothing to tidy, last on ${day(nothing[0].time)}.` }) : null;
  els.runs.replaceChildren(...[...did.map(run), quiet, !runs.length && answers.length ? h('p', { class: 'hint', text: 'It hasn’t tidied anything yet.' }) : null].filter(Boolean));
  if (!answers.length) placeholder(els.runs, 'Nothing answered. Try again in a moment.', 'bad');
  els.run.replaceChildren(...answers.map(a => {
    const b = button(a.running ? `Tidying ${placeName(a.place)}…` : answers.length > 1 ? `Tidy ${placeName(a.place)} now` : 'Tidy now',
      { icon: 'refresh', kind: 'soft small', disabled: a.running, onclick: () => busy(b, tidy(a.place)) });
    return b;
  }), ...nexts(answers).map(text => h('span', { class: 'hint', text })),
  ...answers.filter(a => a.failed).map(a => h('span', { class: 'hint tone-warn', text: `${placeName(a.place)}: ${a.failed}` })));
}

/** When each next tidies by itself: once when it's the same everywhere (tidying one now puts only its own off). */
function nexts(answers) {
  const by = new Map();
  for (const a of answers.filter(a => a.next)) by.set(when(a.next), [...(by.get(when(a.next)) ?? []), placeName(a.place)]);
  return [...by].map(([at, who]) => `Next by itself${by.size > 1 ? `, ${who.join(' and ')}` : ''}: ${at}.`);
}

async function tidy(place) {
  await attempt("Couldn't tidy", async () => {
    const r = await ask(place, 'POST', '/curation/run', {});
    toast(r.running ? 'Still going. What it does shows here when it’s done.' : `${placeName(place)}: ${r.summary}.`);
  });
  await loadTidying();
}

function run(r) {
  const body = h('div', { class: 'desk-body' }), box = h('article', { class: 'item desk' });
  const head = h('button', { class: 'item-main', type: 'button', onclick: () => toggle(!open.has(r.key)) },
    h('span', { class: 'item-title', text: capital(r.summary) }),
    h('span', { class: 'item-sub wrap', text: `${placeName(r.place)} · ${when(r.time)}` }));
  const toggle = yes => {
    if (yes) open.add(r.key); else open.delete(r.key);
    head.setAttribute('aria-expanded', String(yes));
    box.classList.toggle('open', yes);
    if (yes) inside(r, body); else body.replaceChildren();
  };
  box.append(h('div', { class: 'item-row' }, head), body);
  toggle(open.has(r.key));
  return box;
}

const STATES = { setAside: ['Set aside', 'off'], restored: ['Back in use', 'ok'], gone: ['Deleted since', 'off'], waiting: ['Waiting for you', 'warn'],
  kept: ['You kept it', 'ok'], turnedDown: ['You turned it down', 'off'], removed: ['You kept it, then deleted it', 'off'], expired: ['Never answered', 'off'] };
const WHAT = { fact: () => 'A fact about you', note: i => `Told the ${i.whose ?? ''} desk`.replace('  ', ' '), person: i => `About ${i.whose ?? 'someone'}`, lesson: () => 'Rules that say the same, as one' };

async function inside(r, body) {
  if (!body.childElementCount) placeholder(body, 'Loading…');
  let items;
  try {
    items = (await ask(r.place, 'GET', `/curation/${r.id}`)).items;
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(body, `Couldn't load: ${e.message}`, 'bad');
    return;
  }
  body.replaceChildren(...items.map(i => h('div', { class: 'row' },
    h('div', { class: 'text' },
      h('div', { class: 'sub', text: WHAT[i.kind](i) }),
      h('div', { class: 'title', text: i.text ?? 'What it said was deleted.' }),
      i.by ? h('div', { class: 'sub', text: `Now: ${i.by}` }) : null,
      i.why ? h('div', { class: 'sub', text: `Why: ${i.why}` }) : null),
    h('div', { class: 'row-actions' }, pill(...STATES[i.state]),
      i.back ? restoreButton(r, i, body) : null,
      i.state === 'waiting' ? h('a', { href: '#settings/permissions/rules', text: 'Answer it' }) : null))));
}

function restoreButton(r, i, body) {
  const rules = i.kind === 'lesson';
  const b = button(rules ? 'Bring back the old ones' : 'Bring back', { icon: 'undo', kind: 'soft small', onclick: () => busy(b, (async () => {
    if (await attempt("Couldn't bring it back", () => ask(r.place, 'POST', `/curation/${r.id}/restore`, { kind: i.kind, id: i.id }))) toast(rules ? 'The rules it replaced are back.' : 'It’s back, and the tidying leaves it alone from now on.');
    await inside(r, body);
  })()) });
  return b;
}

function drawBudget(answers) {
  if (!answers.length) { placeholder(els.budget, 'Nothing answered.', 'bad'); return; }
  els.budget.replaceChildren(...answers.map(({ place, budget: b }) => {
    const share = b.all > 0 ? Math.min(1, b.used / b.all) : 1, stop = b.all > 0 ? b.learning / b.all : 1;
    const paused = b.used >= b.learning;
    return h('div', { class: 'learning-budget' },
      h('div', { class: 'learning-budget-head' }, h('span', { text: placeName(place) }), paused ? pill(b.used >= b.all ? 'All of it paused until midnight' : 'Learning paused until midnight', 'warn') : null),
      h('div', { class: 'learning-bar', attrs: { role: 'img', 'aria-label': `${Math.round(share * 100)}% of today’s budget used; learning pauses at ${Math.round(stop * 100)}%` } },
        h('span', { class: paused ? 'over' : '', style: `width:${share * 100}%` }), h('i', { style: `left:${stop * 100}%` })),
      h('p', { class: 'hint', text: `${b.used.toLocaleString()} of ${b.all.toLocaleString()} tokens used. Learning pauses at ${b.learning.toLocaleString()}.` }));
  }), h('p', { class: 'hint' }, 'Delta’s own budget is in ', h('a', { href: '#settings/delta', text: 'Claude and usage' }), '; each space has its own.'));
}

// ---- how hard it thinks, and the words -----------------------------------------------------------------------

const TITLES = { general: 'Everything else', home: 'The house', phone: 'Your phone', memory: 'What it remembers', loops: 'Open to-dos', messages: 'Email and texts', trips: 'Trips and travel',
  notes: 'Notes and meetings', lists: 'To-do lists', shopping: 'The shopping list', places: 'Reminders at places', specialists: 'The desks' };
const kindTitle = k => TITLES[k] ?? capital(words(k));
const EFFORTS = [['low', 'Quick'], ['medium', 'Some thought'], ['high', 'Thinks it through']];
let routing = null, routingLoads = 0;

async function loadRouting() {
  const mine = ++routingLoads;
  if (!routing) { placeholder(els.routing, 'Loading…'); placeholder(els.phrases, 'Loading…'); }
  try {
    const r = await api('GET', '/routing');
    if (mine !== routingLoads) return;
    routing = r;
    drawKinds();
    drawPhrases();
  } catch (e) {
    if (mine !== routingLoads || e instanceof SignedOut) return;
    for (const el of [els.routing, els.phrases]) placeholder(el, `Couldn't load: ${e.message}`, 'bad');
  }
}

const select = (label, options, value, onchange) => {
  const s = h('select', { attrs: { 'aria-label': label } }, ...options.map(([v, text]) => h('option', { value: v, text })));
  s.value = value;
  s.addEventListener('change', () => onchange(s.value));
  return s;
};

function drawKinds() {
  const on = els.routing.contains(document.activeElement) ? document.activeElement.getAttribute('aria-label') : null;
  // What's asked, or changed, first; the rest on asking.
  const shown = routing.kinds.filter(k => allKinds || k.turns || k.pinned || k.learned), rest = routing.kinds.length - shown.length;
  els.routing.replaceChildren(...[
    h('p', { class: 'hint', text: routing.strongerApplies ? `Delta answers with ${routing.model}. The stronger model is ${routing.stronger}.`
      : `Delta answers with ${routing.model}, and there’s no stronger one it steps up to from there.` }),
    routing.effortApplies ? null : h('p', { class: 'hint', text: 'It’s a model of your own, which can’t be told how hard to think. What you chose for the others is kept for when you go back to one.' }),
    ...shown.map(kindRow),
    rest || allKinds ? button(allKinds ? 'Show only what you ask about' : `Show ${plural(rest, 'other kind')}`, { kind: 'ghost', onclick: () => { allKinds = !allKinds; drawKinds(); } }) : null,
    outcomes()].filter(Boolean));
  if (on) [...els.routing.querySelectorAll('select')].find(s => s.getAttribute('aria-label') === on)?.focus();
}

function kindRow(k) {
  const title = kindTitle(k.kind);
  // Only what was chosen is sent: two choices in a row don't undo each other.
  const pin = change => set(k, () => api('PUT', `/routing/rules/${k.kind}`, change), `${title}: Delta keeps to that from now on.`);
  const went = k.turns ? `${plural(k.turns, 'answer')} in 30 days, ${k.trouble ? `${k.trouble} with trouble` : 'none with trouble'}` : 'Not asked in 30 days';
  return h('div', { class: 'row learning-kind' },
    h('div', { class: 'text' }, h('div', { class: 'title', text: title, attrs: { title: k.covers } }), h('div', { class: 'sub', text: went })),
    h('div', { class: 'row-actions' },
      k.pinned ? pill('Your choice', 'ok') : k.learned ? pill('Delta stepped up', 'warn') : null,
      routing.strongerApplies || k.tier === 'strong' ? select(`Which model answers: ${title}`, [['default', 'Usual model'], ['strong', 'Stronger model']], k.tier, tier => pin({ tier })) : null,
      routing.effortApplies ? select(`How hard to think: ${title}`, EFFORTS, k.effort, effort => pin({ effort })) : null,
      k.pinned ? button('Let Delta decide', { icon: 'undo', kind: 'ghost small', onclick: () => set(k, () => api('DELETE', `/routing/rules/${k.kind}`), `${title}: Delta decides again.`) }) : null));
}

async function set(k, change, says) {
  if (await attempt("Couldn't change it", change)) toast(says);
  await loadRouting();
}

function outcomes() {
  if (!routing.outcomes.length) return null;
  const how = o => [o.stretched ? 'needed more room' : '', o.cutOff ? 'cut off' : '', o.toolErrors ? plural(o.toolErrors, 'tool error') : ''].filter(Boolean).join(', ') || 'went fine';
  return h('details', { class: 'disclosure', open: allOutcomes, ontoggle: e => { if (e.target.isConnected) allOutcomes = e.target.open; } }, h('summary', { text: `The last ${plural(routing.outcomes.length, 'answer')}` }),
    h('div', { class: 'table-scroll learning-table', attrs: { tabindex: 0, role: 'region', 'aria-label': 'The last answers' } }, h('table', {},
      h('thead', {}, h('tr', {}, ...['When', 'About', 'Thought', 'Took', 'How it went'].map(t => h('th', { text: t, attrs: { scope: 'col' } })))),
      h('tbody', {}, ...routing.outcomes.map(o => h('tr', {}, ...[when(o.at), kindTitle(o.domain), EFFORTS.find(e => e[0] === o.effort)?.[1] ?? o.effort,
        `${(o.elapsedMs / 1000).toFixed(1)} s`, how(o)].map(t => h('td', { text: t }))))))));
}

function drawPhrases() {
  const all = routing.phrases, shown = allPhrases ? all : all.slice(0, 8);
  if (!all.length) { els.phrases.replaceChildren(h('p', { class: 'hint', text: 'None yet: it has found every tool without looking.' })); return; }
  els.phrases.replaceChildren(...[
    ...shown.map(p => {
      const forget = button('Forget', { icon: 'close', kind: 'ghost small', onclick: () => busy(forget, (async () => {
        const ok = await attempt("Couldn't forget it", () => api('DELETE', '/routing/phrases', { phrase: p.phrase, tool: p.toolName }));
        if (ok) toast(`Forgot “${p.phrase}”.`, { action: 'Put it back…', onAction: () => openHistory({ kind: 'toolPhrase', item: JSON.stringify([p.phrase, p.toolName]), name: p.phrase, onchange: loadRouting }) });
        await loadRouting();
      })()) });
      return h('div', { class: 'row' },
        h('div', { class: 'text' }, h('div', { class: 'title', text: `“${p.phrase}” → ${words(p.toolName)}` }),
          h('div', { class: 'sub', text: `${plural(p.hits, 'time')}, last ${day(p.lastSeen)}${p.hits < routing.usedFrom ? ' · used from the next time' : ''}` })),
        h('div', { class: 'row-actions' }, forget));
    }),
    all.length > 8 ? button(allPhrases ? 'Show fewer' : `Show all ${all.length}`, { kind: 'ghost', onclick: () => { allPhrases = !allPhrases; drawPhrases(); } }) : null].filter(Boolean));
}

// ---- what the user did ----------------------------------------------------------------------------------------

const KINDS = { suggestion: 'Suggestions', insight: 'What it noticed', chat: 'Answers', loop: 'Open to-dos', notification: 'Notifications', action: 'Actions', change: 'Changes undone', tool: 'Tools that failed' };
const ONE = { suggestion: 'Suggestion', insight: 'Noticed', chat: 'Answer', loop: 'Open to-do', notification: 'Notification', action: 'Action', change: 'Change', tool: 'Tool' };
// What happened, where its own name doesn't say it.
const SIGNALS = { wontDo: 'Won’t do', notMine: 'Not yours', undo: 'Undone', notUseful: 'Not useful', autoKept: 'Kept by itself', dismiss: 'Dismissed', mute: 'Muted', acted: 'Used', correction: 'Corrected',
  thumbsUp: 'Marked right', thumbsDown: 'Marked wrong', cutoff: 'Cut off', error: 'Broke', softError: 'Failed', none: 'Not opened', untracked: 'Unknown' };
const PAGE = 20;
let log = null, logLoads = 0;  // { queues: Map(place → { waiting, before, done }), shown }

/** The next ones across the places, newest first: each place's own list is read on only when its last one is used up. */
async function showLog(earlier = false) {
  const mine = ++logLoads;
  if (!log || !earlier) {
    log = { queues: new Map(places.map(p => [p, { waiting: [], before: null, done: false }])), shown: [] };
    if (!els.log.childElementCount) placeholder(els.log, 'Loading…');
  }
  const state = log, kind = els.kind.value, lost = new Set();
  const next = [];
  while (next.length < PAGE) {
    await Promise.all([...state.queues].filter(([place, q]) => !q.waiting.length && !q.done && !lost.has(place)).map(async ([place, q]) => {
      try {
        const { entries } = await ask(place, 'GET', `/log?take=${PAGE}${kind ? `&kind=${kind}` : ''}${q.before ? `&before=${q.before}` : ''}`);
        q.waiting = entries.map(e => ({ ...e, place }));
        q.before = entries.at(-1)?.id;
        q.done = entries.length < PAGE;
      } catch (e) {
        if (e instanceof SignedOut) q.done = true;
        lost.add(place);  // said, and tried again with Show earlier
      }
    }));
    if (mine !== logLoads) return;
    const first = [...state.queues.values()].filter(q => q.waiting.length).sort((a, b) => Date.parse(b.waiting[0].time) - Date.parse(a.waiting[0].time))[0];
    if (!first) break;
    next.push(first.waiting.shift());
  }
  state.shown.push(...next);
  els.more.hidden = ![...state.queues.values()].some(q => q.waiting.length || !q.done);
  const away = lost.size ? [h('p', { class: 'hint tone-warn', text: `${[...lost].map(placeName).join(', ')} didn’t answer, so what’s there is missing. ${state.shown.length ? 'Show earlier' : 'The button below'} tries again.` })] : [];
  els.more.querySelector('span').textContent = state.shown.length ? 'Show earlier' : 'Try again';
  if (!state.shown.length) { els.log.replaceChildren(...(away.length ? away : [h('p', { class: 'hint', text: 'Nothing yet.' })])); return; }
  els.log.replaceChildren(...away, ...state.shown.map(e => h('div', { class: 'row' },
    h('div', { class: 'text' }, h('div', { class: 'title', text: e.about ? (e.kind === 'tool' ? capital(words(e.about)) : e.about) : e.detail ?? ONE[e.kind] }),
      h('div', { class: 'sub', text: [ONE[e.kind], e.about ? e.detail : null, places.length > 1 ? placeName(e.place) : null, when(e.time)].filter(Boolean).join(' · ') })),
    pill(SIGNALS[e.signal] ?? capital(words(e.signal)), 'off'))));
}
