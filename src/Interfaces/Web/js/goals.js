// Goals: what you're working toward, each with its milestones and the things linked to it (a loop, a trip, a note), and
// "Right now": Delta's picture of your life this week (priorities, load, how you decide, how you like to be told things).
// Delta keeps both up to date from what it learns; everything here is yours to change, and what you change it leaves alone.
import { api, h, icon, button, toast, attempt, placeholder, dialog, confirmDialog, field, autogrow, calendarDay, when, today, ownerOf, localOf, SignedOut } from './ui.js';

let els, data = null, profile = null, openId = null, filter = 'active';

const FILTERS = [['active', 'Active'], ['paused', 'Paused'], ['completed', 'Done'], ['dropped', 'Dropped'], ['', 'All']];
const STATUS = { active: 'Active', paused: 'Paused', completed: 'Done', dropped: 'Dropped' };
const PRIORITY = { high: 'High', normal: 'Normal', low: 'Low' };
const PROFILE_FIELDS = [
  ['activePriorities', 'Active priorities', 'What matters most right now.'],
  ['currentLoad', 'Current load', 'How full things are: work, family, energy.'],
  ['decisionHeuristics', 'How you decide', 'Rules of thumb Delta should follow when it chooses for you.'],
  ['communicationPreferences', 'How you like to be told things', 'Length, tone, when to interrupt.'],
];

export function mount(section) {
  els = {
    head: h('header', { class: 'page-head' }, h('h1', { text: 'Goals' }),
      button('New goal', { icon: 'add', kind: 'primary', onclick: newGoal })),
    filters: h('div', { class: 'filters', attrs: { role: 'group', 'aria-label': 'Show' } }),
    review: h('div'),
    list: h('div', { class: 'list goals-list' }),
    side: h('aside', { class: 'goals-side' }),
  };
  section.append(els.head, h('div', { class: 'goals-layout' },
    h('div', { class: 'goals-main' }, els.filters, els.review, els.list), els.side));
  drawFilters();
}

export function show() {
  load();
  loadProfile();
}

// ---- goals ------------------------------------------------------------------------------------------------

function drawFilters() {
  els.filters.replaceChildren(...FILTERS.map(([value, label]) => h('button', {
    class: `chip-button${filter === value ? ' on' : ''}`, type: 'button', text: label, attrs: { 'aria-pressed': String(filter === value) },
    onclick: () => { filter = value; drawFilters(); load(); },
  })));
}

async function load() {
  if (!data) placeholder(els.list, 'Loading…');
  try {
    data = await api('GET', `/goals${filter ? `?status=${filter}` : ''}`);
    render();
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.list, `Couldn't load: ${e.message}`, 'bad');
  }
}

function render() {
  els.review.replaceChildren(filter === 'active' && data.review
    ? h('details', { class: 'card goals-review' }, h('summary', { text: "This week's review" }), h('p', { class: 'secondary lines', text: data.review }))
    : '');
  els.list.replaceChildren(...(data.goals.length ? data.goals.map(row) : [h('p', { class: 'empty', text: filter === 'active'
    ? 'No goals yet. Add one here, or tell Delta ("I want to run a half marathon in April"). It keeps track of the milestones and checks in each week.'
    : 'Nothing here.' })]));
}

function row(g) {
  const open = openId === g.id;
  const done = g.milestones.filter(m => m.status === 'done').length;
  const total = g.milestones.filter(m => m.status !== 'skipped').length;
  const sub = [g.why, g.targetDate ? `by ${calendarDay(g.targetDate, false)}${dueIn(g.targetDate)}` : null].filter(Boolean).join(' · ');
  return h('div', { class: `item goal${open ? ' open' : ''}${g.status === 'completed' || g.status === 'dropped' ? ' closed' : ''}` },
    h('div', { class: 'item-row' },
      h('button', { class: 'item-main', type: 'button', attrs: { 'aria-expanded': String(open) }, onclick: () => { openId = open ? null : g.id; render(); } },
        h('span', { class: 'item-title', text: g.title }),
        sub ? h('span', { class: 'item-sub', text: sub }) : null,
        total ? h('span', { class: 'goal-progress' },
          h('progress', { max: total, value: done, attrs: { 'aria-label': `${done} of ${total} milestones done` } }),
          h('span', { class: 'hint', text: `${done}/${total}` })) : null),
      g.priority !== 'normal' ? h('span', { class: `pill ${g.priority === 'high' ? 'warn' : 'off'}`, text: PRIORITY[g.priority] }) : null,
      g.status !== 'active' ? h('span', { class: 'pill off', text: STATUS[g.status] }) : null),
    open ? editor(g) : null);
}

/** " (in 3 weeks)", " (2 days ago)": how far a target date is. */
function dueIn(ymd) {
  const [y, m, d] = ymd.split('-').map(Number);
  const days = Math.round((new Date(y, m - 1, d) - new Date(new Date().toDateString())) / 86400000);
  if (days === 0) return ' (today)';
  const n = Math.abs(days);
  const span = n < 14 ? `${n} day${n === 1 ? '' : 's'}` : n < 60 ? `${Math.round(n / 7)} weeks` : `${Math.round(n / 30)} months`;
  return days > 0 ? ` (in ${span})` : ` (${span} ago)`;
}

function select(options, value, label) {
  const s = h('select', { attrs: { 'aria-label': label } }, ...Object.entries(options).map(([v, t]) => h('option', { value: v, text: t })));
  s.value = value;
  return s;
}

function editor(g) {
  const title = h('input', { value: g.title, attrs: { maxlength: '200' } });
  const why = autogrow(h('textarea', { value: g.why, rows: 2, maxLength: 1000, placeholder: 'Why it matters' }));
  const target = h('input', { type: 'date', value: g.targetDate ?? '' });
  const priority = select(PRIORITY, g.priority, 'Priority');
  const status = select(STATUS, g.status, 'Status');
  const notes = autogrow(h('textarea', { value: g.notes, rows: 2, maxLength: 4000, placeholder: 'Anything else Delta should keep in mind' }));
  const save = async e => {
    e.preventDefault();
    if (!title.value.trim()) { toast('It needs a title.'); return; }
    if (await attempt("Couldn't save it", () => api('PUT', `/goals/${g.id}`, {
      title: title.value.trim(), why: why.value.trim(), targetDate: target.value, priority: priority.value, status: status.value, notes: notes.value.trim(),
    }))) { toast('Saved.'); load(); }
  };
  return h('div', { class: 'editor' },
    h('form', { class: 'stack', onsubmit: save },
      h('div', { class: 'goal-fields' },
        field('Title', title, { wide: true }), field('Why', why, { wide: true }),
        field('Target date', target, { hint: 'Leave empty for none.' }), field('Priority', priority), field('Status', status),
        field('Notes', notes, { wide: true })),
      h('div', { class: 'editor-foot' },
        button('Save', { icon: 'check', kind: 'primary', type: 'submit' }),
        button('Delete goal', { icon: 'delete', kind: 'ghost', onclick: () => remove(g) }))),
    milestones(g),
    links(g));
}

async function newGoal() {
  const title = h('input', { attrs: { maxlength: '200', placeholder: 'Run a half marathon' } });
  const why = h('textarea', { rows: 2, maxLength: 1000, placeholder: 'Why it matters (optional)' });
  const target = h('input', { type: 'date' });
  const priority = select(PRIORITY, 'normal', 'Priority');
  await dialog({
    title: 'New goal',
    body: [h('div', { class: 'goal-fields' }, field('Title', title, { wide: true }), field('Why', why, { wide: true }), field('Target date', target), field('Priority', priority))],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Add goal', kind: 'primary', onclick: async () => {
        if (!title.value.trim()) { toast('It needs a title.'); return false; }
        let made;
        if (!await attempt("Couldn't add it", async () => {
          made = await api('POST', '/goals', { title: title.value.trim(), why: why.value.trim(), targetDate: target.value || null, priority: priority.value });
        })) return false;
        openId = made.id;
        if (filter && filter !== 'active') { filter = 'active'; drawFilters(); }
        load();
        return true;
      } },
    ],
  });
}

async function remove(g) {
  if (!await confirmDialog(`Delete "${g.title}"?`, 'Its milestones and links go with it. To keep it on record instead, set it to Dropped or Done.', { ok: 'Delete', danger: true })) return;
  if (await attempt("Couldn't delete it", () => api('DELETE', `/goals/${g.id}`))) {
    openId = null;
    toast('Deleted.');
    load();
  }
}

// ---- milestones -------------------------------------------------------------------------------------------

function milestones(g) {
  const name = h('input', { attrs: { maxlength: '200', placeholder: 'Add a milestone', 'aria-label': 'New milestone' } });
  const due = h('input', { type: 'date', attrs: { 'aria-label': 'Due' } });
  const add = async e => {
    e.preventDefault();
    if (!name.value.trim()) return;
    if (await attempt("Couldn't add it", () => api('POST', `/goals/${g.id}/milestones`, { title: name.value.trim(), due: due.value || null }))) load();
  };
  const ordered = [...g.milestones].sort((a, b) => (a.status === 'open' ? 0 : 1) - (b.status === 'open' ? 0 : 1) || (a.due ?? '9999').localeCompare(b.due ?? '9999') || a.id - b.id);
  return h('section', { class: 'goal-section' },
    h('h3', { class: 'section-title', text: 'Milestones' }),
    ordered.length ? h('div', { class: 'list' }, ...ordered.map(m => milestone(g, m))) : h('p', { class: 'hint', text: 'None yet. Break it into steps Delta can check on.' }),
    h('form', { class: 'goal-add', onsubmit: add }, name, due, button('Add', { icon: 'add', kind: 'soft', type: 'submit' })));
}

function milestone(g, m) {
  const overdue = m.status === 'open' && m.due && m.due < today();
  const sub = [m.due ? `${overdue ? 'was due' : 'due'} ${calendarDay(m.due)}` : null,
    m.status === 'done' && m.completedAt ? `done ${when(m.completedAt)}` : null, m.status === 'skipped' ? 'skipped' : null].filter(Boolean).join(' · ');
  const setStatus = status => attempt("Couldn't save that", () => api('POST', `/goals/${g.id}/milestones/${m.id}/status`, { status })).then(ok => ok && load());
  return h('div', { class: `item milestone${m.status !== 'open' ? ' closed' : ''}` },
    h('div', { class: 'item-row' },
      h('button', { class: `check${m.status === 'done' ? ' on' : ''}`, type: 'button',
        attrs: { 'aria-label': m.status === 'done' ? `Not done: ${m.title}` : `Done: ${m.title}`, 'aria-pressed': String(m.status === 'done') },
        onclick: () => setStatus(m.status === 'done' ? 'open' : 'done') }, icon('check', 16)),
      h('div', { class: 'item-main static' },
        h('span', { class: 'item-title normal', text: m.title }),
        sub ? h('span', { class: `item-sub${overdue ? ' tone-warn' : ''}`, text: sub }) : null),
      button('Change', { icon: 'edit', iconOnly: true, kind: 'ghost', onclick: () => editMilestone(g, m) }),
      m.status === 'skipped'
        ? button('Bring back', { icon: 'undo', iconOnly: true, kind: 'ghost', onclick: () => setStatus('open') })
        : m.status === 'open' ? button('Skip', { icon: 'snooze', iconOnly: true, kind: 'ghost', onclick: () => setStatus('skipped') }) : null,
      button('Delete', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: async () => {
        if (await attempt("Couldn't delete it", () => api('DELETE', `/goals/${g.id}/milestones/${m.id}`))) load();
      } })));
}

function editMilestone(g, m) {
  const title = h('input', { value: m.title, attrs: { maxlength: '200' } });
  const due = h('input', { type: 'date', value: m.due ?? '' });
  return dialog({
    title: 'Milestone',
    body: [h('div', { class: 'goal-fields' }, field('Title', title, { wide: true }), field('Due', due, { hint: 'Leave empty for none.' }))],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Save', kind: 'primary', onclick: async () => {
        if (!title.value.trim()) { toast('It needs a title.'); return false; }
        if (!await attempt("Couldn't save it", () => api('PUT', `/goals/${g.id}/milestones/${m.id}`, { title: title.value.trim(), due: due.value }))) return false;
        load();
        return true;
      } },
    ],
  });
}

// ---- links ------------------------------------------------------------------------------------------------

/** Where a linked item opens on this website, by its global id ("personal:loop:42", "trip:lisbon-2027"). */
function hrefOf(gid) {
  const parts = gid.split(':');
  const kind = parts.length >= 3 ? parts[parts.length - 2] : parts[0];
  if (kind === 'loop') return '#loops';
  if (kind === 'trip') return `#trips/${encodeURIComponent(localOf(gid))}`;
  if (kind === 'note' || kind === 'capture') return `#notes/${localOf(gid)}${ownerOf(gid) && parts.length >= 3 ? `/${parts[0]}` : ''}`;
  if (kind === 'package') return `#packages/${encodeURIComponent(localOf(gid))}`;
  return null;
}

function links(g) {
  return h('section', { class: 'goal-section' },
    h('h3', { class: 'section-title', text: 'Linked' }),
    h('div', { class: 'goal-links' },
      ...g.links.map(l => {
        const href = hrefOf(l.targetGid);
        const label = l.label || l.targetGid;
        return h('span', { class: 'chip goal-link' },
          href ? h('a', { href, text: label }) : h('span', { text: label, attrs: { title: l.targetGid } }),
          h('button', { class: 'chip-x', type: 'button', attrs: { 'aria-label': `Unlink ${label}`, title: 'Unlink' }, onclick: async () => {
            if (await attempt("Couldn't unlink it", () => api('DELETE', `/goals/${g.id}/links/${l.id}`))) load();
          } }, icon('close', 14)));
      }),
      button('Link…', { icon: 'add', kind: 'ghost small', onclick: () => pickLink(g) })));
}

/** Choose a loop or a trip to link (what Delta can open again from a goal). */
async function pickLink(g) {
  let choices = [];
  const search = h('input', { type: 'search', attrs: { placeholder: 'Search loops and trips', 'aria-label': 'Search' } });
  const list = h('div', { class: 'list link-choices' }, h('p', { class: 'hint', text: 'Loading…' }));
  let close;
  const draw = () => {
    const q = search.value.trim().toLowerCase();
    const shown = choices.filter(c => !g.links.some(l => l.targetGid === c.gid) && (!q || c.label.toLowerCase().includes(q))).slice(0, 40);
    list.replaceChildren(...(shown.length ? shown.map(c => h('button', { class: 'item item-row link-choice', type: 'button', onclick: async () => {
      if (await attempt("Couldn't link it", () => api('POST', `/goals/${g.id}/links`, { gid: c.gid, label: c.label }))) { close(); load(); }
    } }, icon(c.icon, 18), h('span', { class: 'item-main static' }, h('span', { class: 'item-title normal', text: c.label }), c.sub ? h('span', { class: 'item-sub', text: c.sub }) : null)))
      : [h('p', { class: 'hint', text: 'Nothing matches.' })]));
  };
  search.addEventListener('input', draw);
  const shown = dialog({ title: `Link to "${g.title}"`, wide: true, closer: c => { close = c; }, body: [search, list] });
  const [loops, trips] = await Promise.all([
    api('GET', '/loops?all=true').catch(() => []),
    api('GET', '/trips').catch(() => ({ trips: [] })),
  ]);
  choices = [
    ...loops.filter(l => l.gid && l.status === 'open').map(l => ({ gid: l.gid, label: l.what, sub: l.person, icon: 'loops' })),
    ...(trips.trips ?? []).map(t => ({ gid: `trip:${t.key}`, label: t.destination, sub: [t.start && calendarDay(t.start, false), t.end && calendarDay(t.end, false)].filter(Boolean).join(' – '), icon: 'flight' })),
  ];
  draw();
  return shown;
}

// ---- right now (the life profile) ---------------------------------------------------------------------------

async function loadProfile() {
  try {
    profile = await api('GET', '/life-profile');
    renderProfile();
  } catch (e) {
    if (!(e instanceof SignedOut)) els.side.replaceChildren(h('div', { class: 'card' }, h('p', { class: 'empty bad', text: `Couldn't load: ${e.message}` })));
  }
}

function renderProfile() {
  const yours = new Set(profile.userEditedFields ?? []);
  const fresh = profile.updated && !profile.updated.startsWith('0001');
  const save = async (name, area) => {
    if (area.value.trim() === (profile[name] ?? '')) return;
    let changed;
    if (await attempt("Couldn't save it", async () => { changed = await api('PUT', '/life-profile', { [name]: area.value.trim() }); })) {
      profile = changed;
      toast(area.value.trim() ? "Saved. Delta won't change it." : 'Cleared. Delta fills it in again at its next look.');
      renderProfile();
    }
  };
  const release = async name => {
    let changed;
    if (await attempt("Couldn't save that", async () => { changed = await api('PUT', '/life-profile', { release: [name] }); })) {
      profile = changed;
      toast('Delta may update it again.');
      renderProfile();
    }
  };
  els.side.replaceChildren(h('div', { class: 'card life-profile' },
    h('div', { class: 'card-head' }, h('h2', { text: 'Right now' }),
      button('Refresh now', { icon: 'refresh', kind: 'ghost small', onclick: refreshProfile })),
    h('p', { class: 'hint', text: fresh
      ? `Delta's picture of your life this week, updated ${when(profile.updated)}. Change anything: what you change, it leaves alone.`
      : "Delta's picture of your life this week. It writes this from what it learns; you can fill it in yourself." }),
    ...PROFILE_FIELDS.map(([name, label, hint]) => {
      const area = autogrow(h('textarea', { value: profile[name] ?? '', rows: 2, maxLength: 600, placeholder: hint }));
      area.addEventListener('change', () => save(name, area));
      return h('div', { class: 'stack tight' },
        field(label, area, { yours: yours.has(name), wide: true }),
        yours.has(name) ? button('Let Delta update it', { kind: 'ghost small', onclick: () => release(name) }) : null);
    })));
}

async function refreshProfile() {
  let fresh;
  if (await attempt("Couldn't refresh it", async () => { fresh = await api('POST', '/life-profile/refresh'); })) {
    profile = fresh;
    toast('Updated.');
    renderProfile();
  }
}
