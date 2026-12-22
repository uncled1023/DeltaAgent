// History: everything you and Delta changed, newest first, with who, when and why, and putting it back. Delta and each
// workspace keep their own log (Changes/ChangesApi.cs); here they're one: what one request or chat changed in several places
// has one id. openHistory shows one item's, from the pages that edit it.
import { api, engineApi, h, icon, button, toast, attempt, placeholder, dialog, pageWorkspaces, workspaceTitle, words, calendarDay, SignedOut } from './ui.js';

const PAGE = 30;
const HUB = '';  // Delta's own database, among the places

let els, places = [HUB], kinds = [], groups = [], ended = new Map(), loading = 0, missing = [];
const filter = { by: '', kind: '', where: null, until: '', q: '' };

const BY = [['', 'Everyone'], ['you', 'You'], ['asked', 'You asked Delta'], ['delta', 'Delta by itself']];
const VIA = { web: 'on the website', phone: 'on the phone', desktop: 'on a computer', room: 'at a shared device', chat: 'in chat', bridge: 'from the bridge' };
// What a job does, for the ones whose name doesn't say.
const JOBS = {
  mailTriage: 'reading your mail', texts: 'reading your texts', captures: 'reading your notes', curation: 'tidying what it remembers', reflection: 'learning from how things went',
  selfTuning: 'tuning itself', people: 'learning about people', specialists: 'one of its desks', loopReview: 'checking open items', loopMerge: 'joining the same items', upkeep: 'clearing out old ones',
  loopQuotes: 'finding where items came from', playbookRunner: 'running a playbook', actionDispatcher: 'doing an action', routineRunner: 'running a routine', watchtower: 'watching for things',
  lifeProfile: 'updating your life profile', topicManager: 'packing up a conversation', detailIntake: 'learning your details', detailLearner: 'learning your details',
  crossRules: 'matching up workspaces', crossRechecks: 'matching up workspaces', tripPlanner: 'planning a trip', calendarPlans: 'reading your calendar',
};

export function mount(section) {
  const search = h('input', { type: 'search', attrs: { placeholder: 'Search by name', 'aria-label': 'Search by name', autocomplete: 'off' } });
  let typing = 0;
  search.addEventListener('input', () => { clearTimeout(typing); typing = setTimeout(() => { filter.q = search.value.trim(); load(); }, 250); });
  const until = h('input', { type: 'date', attrs: { 'aria-label': 'Up to' } });
  until.addEventListener('change', () => { filter.until = until.value; load(); });
  els = {
    who: h('div', { class: 'filters', attrs: { role: 'group', 'aria-label': 'Who' } }),
    kind: h('select', { attrs: { 'aria-label': 'What' } }),
    where: h('select', { attrs: { 'aria-label': 'Where' } }),
    note: h('p', { class: 'hint tone-warn' }),
    list: h('div', { class: 'history' }),
    more: button('Show earlier', { kind: 'soft', onclick: () => load(true) }),
  };
  els.kind.addEventListener('change', () => { filter.kind = els.kind.value; load(); });
  els.where.addEventListener('change', () => { filter.where = els.where.value === 'all' ? null : els.where.value; load(); });
  els.more.hidden = els.note.hidden = true;
  section.append(
    h('header', { class: 'page-head' }, h('h1', { text: 'History' })),
    h('p', { class: 'secondary', text: 'What you and Delta changed, and when. Undo puts something back as it was; that shows here too, so you can change your mind again.' }),
    els.who,
    h('div', { class: 'history-filters' }, search, els.kind, els.where, h('label', { class: 'hint' }, 'Up to ', until)),
    els.note, els.list, els.more);
  drawWho();
}

export async function show() {
  try {
    places = [HUB, ...(await pageWorkspaces(true)).list.map(p => p.name)];
  } catch (e) {
    if (e instanceof SignedOut) return;
  }
  const chosen = els.where.value;
  els.where.replaceChildren(h('option', { value: 'all', text: 'Everywhere' }), ...places.map(p => h('option', { value: p, text: p === HUB ? 'Delta itself' : workspaceTitle(p) })));
  els.where.value = [...els.where.options].some(o => o.value === chosen) && chosen !== '' ? chosen : filter.where ?? 'all';
  els.where.hidden = places.length < 2;
  load();
  loadKinds();
}

function drawWho() {
  els.who.replaceChildren(...BY.map(([value, label]) => h('button', {
    class: `chip-button${filter.by === value ? ' on' : ''}`, type: 'button', text: label, attrs: { 'aria-pressed': String(filter.by === value) },
    onclick: () => { filter.by = value; drawWho(); load(); },
  })));
}

async function loadKinds() {
  const all = new Map();
  await Promise.all(places.map(async p => {
    try { for (const k of await ask(p, 'GET', '/changes/kinds')) all.set(k.kind, k.title); } catch { /* out of touch: its kinds aren't offered */ }
  }));
  kinds = [...all].sort((a, b) => a[1].localeCompare(b[1]));
  els.kind.replaceChildren(h('option', { value: '', text: 'Everything' }), ...kinds.map(([value, text]) => h('option', { value, text })));
  els.kind.value = filter.kind;
}

/** A log's route, where it is: Delta's own, or a workspace's. */
const ask = (place, method, path, body) => place === HUB ? api(method, `/delta${path}`, body) : engineApi(method, path, body, place);

/**
 * The groups of changes from the given places, newest first, those with one id as one. Each place is asked for its next page
 * on its own, so what's shown stops where the first of them stops: past that, another may have something in between.
 */
async function read(from, query, before, take = PAGE) {
  const lost = [], found = [];
  let edge = '';
  await Promise.all(from.map(async place => {
    const params = new URLSearchParams({ take: String(take), ...Object.fromEntries(Object.entries(query).filter(([, v]) => v)) });
    if (before) params.set('before', before);
    try {
      const { groups: its } = await ask(place, 'GET', `/changes?${params}`);
      for (const g of its) found.push({ ...g, place });
      if (its.length === take) { const last = its.at(-1).at; if (instant(last) > instant(edge)) edge = last; }
    } catch (e) {
      if (e instanceof SignedOut) throw e;
      lost.push(place);
    }
  }));
  return { found: found.filter(g => !edge || instant(g.at) >= instant(edge)), edge, lost };
}

const instant = iso => iso ? new Date(iso).getTime() : 0;

/** One group for each id: its parts, one for each place it changed. */
function joined(parts) {
  const all = new Map();
  for (const p of parts) {
    const g = all.get(p.group);
    if (!g) all.set(p.group, { ...p, parts: [p] });
    else if (!g.parts.some(x => x.place === p.place)) {
      g.parts.push(p);
      if (instant(p.at) > instant(g.at)) g.at = p.at;
      g.why ||= p.why;
    }
  }
  return [...all.values()].sort((a, b) => instant(b.at) - instant(a.at));
}

let edge = '';

async function load(more = false) {
  const mine = ++loading;
  if (!more) { edge = filter.until ? new Date(`${filter.until}T23:59:59.999`).toISOString() : ''; if (!groups.length) placeholder(els.list, 'Loading…'); }
  try {
    const from = filter.where === null ? places : [filter.where];
    const r = await read(from, { by: filter.by, kind: filter.kind, q: filter.q }, edge);
    if (mine !== loading) return;
    groups = joined([...(more ? groups.flatMap(g => g.parts) : []), ...r.found]);
    edge = r.edge;
    els.more.hidden = !edge;
    els.note.hidden = !r.lost.length;
    els.note.textContent = r.lost.length ? `${r.lost.map(p => p === HUB ? 'Delta' : workspaceTitle(p)).join(', ')} didn't answer, so what changed there isn't shown.` : '';
    render(els.list, groups, () => load());
    addAsked(groups, els.list);
  } catch (e) {
    if (mine === loading && !(e instanceof SignedOut)) placeholder(els.list, `Couldn't load: ${e.message}`, 'bad');
  }
}

/** What was asked in chat, for the groups from one: Delta has the conversations. */
async function addAsked(list, el) {
  const from = list.filter(g => g.by === 'asked' || g.by === 'guest').map(g => g.group);
  if (!from.length) return;
  try {
    const asked = await api('GET', `/delta/changes/asked?groups=${from.slice(0, 200).join(',')}`);
    for (const [group, text] of Object.entries(asked)) {
      const spot = el.querySelector(`[data-group="${group}"] .history-why`);
      if (spot) { spot.textContent = `“${text}”`; spot.hidden = false; }
    }
  } catch { /* the changes stand without it */ }
}

function render(el, list, reload, single = false) {
  if (!list.length) { placeholder(el, single ? 'Nothing has changed since Delta began keeping history.' : 'Nothing here.'); return; }
  const nodes = [];
  let on = '';
  for (const g of list) {
    const at = new Date(g.at);
    const ymd = `${at.getFullYear()}-${String(at.getMonth() + 1).padStart(2, '0')}-${String(at.getDate()).padStart(2, '0')}`;
    if (ymd !== on) { nodes.push(h('h2', { class: 'section-label', text: dated(ymd, true) })); on = ymd; }
    nodes.push(groupCard(g, reload, single));
  }
  el.replaceChildren(...nodes);
}

function who(g) {
  const via = VIA[g.via];
  if (g.by === 'you') return `You${via ? ` ${via}` : ''}${g.device && g.via !== 'chat' ? ` (${g.device})` : ''}`;
  if (g.by === 'asked') return 'Delta, because you asked';
  if (g.by === 'guest') return `Delta, for a guest${g.device ? ` (${g.device})` : ''}`;
  const job = g.via ? g.via[0].toLowerCase() + g.via.slice(1) : '';
  return job ? `Delta, ${JOBS[job] ?? words(job)}` : 'Delta';
}

/** Whether a group shows everything it changed: with a filter on, undoing it all would undo what isn't shown too. */
const whole = () => !filter.kind && !filter.q && !filter.until && filter.where === null;

function groupCard(g, reload, single) {
  const all = g.parts.flatMap(p => p.changes.map(c => ({ ...c, place: p.place })));
  const more = g.parts.reduce((n, p) => n + p.more, 0);
  const open = all.filter(c => !c.undone && !c.fixed);
  return h('article', { class: 'card history-group', attrs: { 'data-group': g.group } },
    h('div', { class: 'card-head' },
      h('div', {},
        h('p', { class: 'history-who' }, h('strong', { text: who(g) }), h('span', { class: 'hint', text: ` · ${new Date(g.at).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' })}` })),
        h('p', { class: 'hint history-why', text: g.why, hidden: !g.why })),
      !single && whole() && open.length > 1
        ? button('Undo all', { icon: 'undo', kind: 'ghost small', onclick: () => undo(g.parts.map(p => [p.place, `/changes/groups/${g.group}/revert`]), reload) }) : null),
    h('div', { class: 'list' }, ...all.map(c => changeRow(c, reload, single))),
    more ? h('p', { class: 'hint', text: `and ${more} more` }) : null);
}

const DID = { created: 'added', changed: 'changed', deleted: 'deleted', erased: 'erased for good' };

function changeRow(c, reload, single) {
  const name = c.name && c.name !== c.itemId ? c.name : '';
  const did = c.undoes ? 'put back' : c.kind === 'sentMessage' && c.action === 'created' ? '' : DID[c.action];
  const title = h('span', { class: 'item-title normal' }, `${c.title} ${did}`.trim(), name ? ': ' : '', name ? h('strong', { text: name }) : null);
  const open = !single && c.action !== 'erased' && c.kind !== 'settings';
  return h('div', { class: `item history-change${c.undone ? ' closed' : ''}` },
    h('div', { class: 'item-row' },
      open ? h('button', { class: 'item-main', type: 'button', attrs: { title: 'Its whole history' }, onclick: () => openHistory({ kind: c.kind, item: c.itemId, name: name || c.title, place: c.place, onchange: reload }) }, title)
        : h('div', { class: 'item-main static' }, title),
      c.place !== HUB && places.length > 2 ? h('span', { class: 'hint', text: workspaceTitle(c.place) }) : null,
      c.undone ? h('span', { class: 'pill off', text: 'undone' })
        : c.fixed ? null
          : button('Undo', { icon: 'undo', kind: 'ghost small', onclick: () => undo([[c.place, `/changes/${c.id}/revert`]], reload, c.note) })),
    c.fields.length ? h('dl', { class: 'history-fields' }, ...c.fields.flatMap(f => fieldRow(f, c.action))) : null,
    c.fixed && !c.undone ? h('p', { class: 'hint history-fixed' }, icon('lock', 14), c.fixed) : null);
}

function fieldRow(f, action) {
  const value = v => h('span', { text: shown(v, f.type) });
  return [h('dt', { text: f.field }), h('dd', {}, action === 'created' ? value(f.after) : action === 'deleted' ? value(f.before)
    : [h('del', {}, value(f.before)), h('span', { class: 'hint', text: ' → ', attrs: { 'aria-label': 'to' } }), h('ins', {}, value(f.after))])];
}

/** A day, with its year when that isn't this one: history goes back for good. */
const dated = (ymd, weekday = false) => calendarDay(ymd, weekday) + (ymd.startsWith(String(new Date().getFullYear())) ? '' : `, ${ymd.slice(0, 4)}`);

function shown(v, type) {
  if (v === null || v === undefined || v === '') return 'empty';
  if (type === 'yesNo') return v ? 'yes' : 'no';
  if (type === 'date') return dated(v);
  // A time as booked has no offset, and no zone to move it to.
  if (type === 'time' && /T/.test(v) && !isNaN(new Date(v))) return new Date(v).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
  if (Array.isArray(v)) return v.length ? v.map(x => typeof x === 'object' && x ? Object.values(x).filter(y => y !== null && typeof y !== 'object').join(' ') : String(x)).join(', ') : 'empty';
  if (typeof v === 'object') return Object.entries(v).map(([k, x]) => `${words(k)}: ${typeof x === 'object' ? JSON.stringify(x) : x}`).join(', ') || 'empty';
  return String(v);
}

// ---- undo ---------------------------------------------------------------------------------------------------

/** Puts back what each of the calls ([place, path]) names; one that changed since is asked about first. */
async function undo(calls, reload, note) {
  let done = 0;
  const left = [];
  for (const [place, path] of calls) {
    try {
      let r;
      try {
        r = await ask(place, 'POST', path, {});
      } catch (e) {
        if (!e.data?.conflicts) throw e;
        const yes = await dialog({
          title: 'It has changed since',
          body: [h('p', { class: 'secondary', text: 'Undo it anyway? What it is now is in the history too.' }), h('ul', {}, ...e.data.conflicts.map(text => h('li', { text })))],
          actions: [{ label: 'Leave it', kind: 'ghost', onclick: close => close(false) }, { label: 'Undo anyway', kind: 'primary', onclick: () => true }],
        });
        if (yes !== true) continue;
        r = await ask(place, 'POST', path, { force: true });
      }
      done += r.done;
      left.push(...r.left);
    } catch (e) {
      if (e instanceof SignedOut) return;
      left.push(e.message);
    }
  }
  if (done || left.length) {
    toast([done ? 'Undone.' : "Couldn't undo it.", done && note ? note : null, left.length ? left.slice(0, 2).join(' ') : null].filter(Boolean).join(' '), { ms: left.length || note ? 7000 : undefined });
  }
  if (done) reload();
}

// ---- one item's history --------------------------------------------------------------------------------------

/**
 * An item's history, over the page it's on. kind: as the log names it ("goal", "loop"); item: its id there; place: the
 * workspace it's in (none: Delta's own). onchange: something was put back or erased, so the page loads again.
 */
export async function openHistory({ kind, item, name, place = HUB, onchange }) {
  const list = h('div', { class: 'history' });
  let close, erasable = false, changed = false;
  let its = [], before = '';
  const more = button('Show earlier', { kind: 'soft', onclick: () => look(true) });
  const foot = h('div', { class: 'editor-foot' }, button('Erase for good…', { icon: 'delete', kind: 'ghost danger-text', onclick: () => erase() }));
  more.hidden = foot.hidden = true;
  const again = () => { changed = true; return look(); };
  const look = async (earlier = false) => {
    if (!its.length) placeholder(list, 'Loading…');
    try {
      const r = await read([place], { kind, item: String(item) }, earlier ? before : '');
      if (r.lost.length) { placeholder(list, `${place === HUB ? 'Delta' : workspaceTitle(place)} didn't answer. Try again in a moment.`, 'bad'); return; }
      its = joined([...(earlier ? its.flatMap(g => g.parts) : []), ...r.found]);
      before = r.edge;
      more.hidden = !before;
      erasable = its.some(g => g.parts.some(p => p.changes.some(c => c.kind === kind && c.erasable)));
      foot.hidden = !erasable;
      render(list, its, again, true);
      addAsked(its, list);
    } catch (e) {
      if (!(e instanceof SignedOut)) placeholder(list, `Couldn't load: ${e.message}`, 'bad');
    }
  };
  const erase = async () => {
    let keepItem;
    const choice = await dialog({
      title: 'Erase for good?',
      body: [h('p', { class: 'secondary', text: `This can't be undone. History will say only that something was erased. What's already in Delta's backups, and copies elsewhere (the email it came from, a chat about it), isn't touched.` })],
      actions: [
        { label: 'Cancel', kind: 'ghost', onclick: c => c(false) },
        { label: 'Only its history', kind: 'soft', onclick: () => { keepItem = true; return true; } },
        { label: 'It and its history', kind: 'danger', onclick: () => { keepItem = false; return true; } },
      ],
    });
    if (choice !== true) return;
    if (await attempt("Couldn't erase it", () => ask(place, 'POST', '/changes/erase', { kind, item: String(item), keepItem }))) {
      changed = true;
      toast('Erased.');
      close();
    }
  };
  look();
  await dialog({ title: name ? `History: ${name}` : 'History', wide: true, closer: c => { close = c; }, body: [list, more, foot] });
  if (changed) onchange?.();
}

/** The History button an item's editor has. */
export const historyButton = (options) => button('History', { icon: 'history', kind: 'ghost', onclick: () => openHistory(options) });
