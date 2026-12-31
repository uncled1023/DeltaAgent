// Goals: what you're working toward, each with its milestones and the things linked to it (a loop, a trip, a note), and
// "Right now": Delta's picture of your life this week (priorities, load, how you decide, how you like to be told things).
// Delta keeps both up to date from what it learns; everything here is yours to change, and what you change it leaves alone.
import { api, h, icon, button, toast, attempt, placeholder, dialog, confirmDialog, field, autogrow, calendarDay, when, today, itemHref, pickItem, SignedOut } from './ui.js';
import { historyButton, openHistory } from './history.js';
import { shareGoal, theirGoals } from './goal-sharing.js';

let els, data = null, profile = null, openId = null, wanted = null, filter = 'active', loading = 0;

// What's typed but not saved yet, by goal: the list is drawn again whenever a milestone or a link changes, and that must not
// lose it. drafts: the goal's changed fields; steps: the milestone being added.
const drafts = new Map(), steps = new Map();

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
    theirs: h('div', { class: 'their-goals' }),
    side: h('aside', { class: 'goals-side' }),
  };
  section.append(els.head, h('div', { class: 'goals-layout' },
    h('div', { class: 'goals-main' }, els.filters, els.review, els.list, els.theirs), els.side));
  drawFilters();
}

/** #goals, or #goals/12: that one open (from Today). */
export function show([id] = []) {
  if (id && Number(id)) {
    openId = wanted = Number(id);
    filter = 'active';
    drawFilters();
  }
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
  const mine = ++loading;
  if (!data) placeholder(els.list, 'Loading…');
  try {
    const fresh = await api('GET', `/goals${filter ? `?status=${filter}` : ''}`);
    if (mine !== loading) return;  // another filter was chosen, or something changed, since
    data = fresh;
    render();
    if (wanted) els.list.querySelector('.goal.open')?.scrollIntoView({ block: 'nearest' });
    wanted = null;
  } catch (e) {
    if (mine === loading && !(e instanceof SignedOut)) placeholder(els.list, `Couldn't load: ${e.message}`, 'bad');
  }
}

function render() {
  const telling = filter === 'active' ? data.review.filter(r => r.overdue.length || r.stalled || r.next) : [];
  els.review.replaceChildren(...(telling.length ? [h('div', { class: 'card goals-review' }, h('h2', { text: 'This week' }), ...telling.map(reviewRow))] : []));
  els.list.replaceChildren(...(data.goals.length ? data.goals.map(row) : [h('p', { class: 'empty', text: filter === 'active'
    ? 'No goals yet. Add one here, or tell Delta ("I want to run a half marathon in April"). It keeps track of the milestones and checks in each week.'
    : 'Nothing here.' })]));
  els.theirs.replaceChildren(...theirGoals(data.theirs, load));
}

/** How a goal is going: what's overdue, else what's next, and whether nothing has happened for a while. */
function reviewRow(r) {
  const says = [
    ...r.overdue.map(m => h('span', { class: 'item-sub wrap tone-warn', text: `${m.title} was due ${calendarDay(m.due)}` })),
    r.next ? h('span', { class: 'item-sub wrap', text: `Next: ${r.next.title}${r.next.due ? `, by ${calendarDay(r.next.due)}` : ''}` }) : null,
    r.stalled ? h('span', { class: 'item-sub wrap', text: 'No change in two weeks' }) : null,
  ];
  return h('button', { class: 'item-main', type: 'button', onclick: () => { openId = r.goalId; render(); } },
    h('span', { class: 'item-title', text: r.title }), says);
}

function row(g) {
  const open = openId === g.id;
  const done = g.milestones.filter(m => m.status === 'done').length;
  const total = g.milestones.filter(m => m.status !== 'skipped').length;
  const sub = [g.why, g.targetDate ? `by ${calendarDay(g.targetDate, false)}${dueIn(g.targetDate)}` : null, data.seen?.[g.id]].filter(Boolean).join(' · ');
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

/** The goal's fields as Delta has them, as the form shows them. */
const saved = g => ({ title: g.title, why: g.why, targetDate: g.targetDate ?? '', priority: g.priority, status: g.status, notes: g.notes });

function editor(g) {
  const was = saved(g);
  const draft = drafts.get(g.id) ?? {};
  const value = name => draft[name] ?? was[name];
  // Only what differs from Delta's is kept, and only that is sent: a change made elsewhere meanwhile (in chat, on the phone)
  // isn't put back by a form that was open.
  const keep = (name, control) => {
    control.addEventListener('input', () => {
      if (control.value === was[name]) delete draft[name]; else draft[name] = control.value;
      if (Object.keys(draft).length) drafts.set(g.id, draft); else drafts.delete(g.id);
    });
    return control;
  };
  const title = keep('title', h('input', { value: value('title'), attrs: { maxlength: '200' } }));
  const why = keep('why', autogrow(h('textarea', { value: value('why'), rows: 2, maxLength: 1000, placeholder: 'Why it matters' })));
  const target = keep('targetDate', h('input', { type: 'date', value: value('targetDate') }));
  const priority = keep('priority', select(PRIORITY, value('priority'), 'Priority'));
  const status = keep('status', select(STATUS, value('status'), 'Status'));
  const notes = keep('notes', autogrow(h('textarea', { value: value('notes'), rows: 2, maxLength: 4000, placeholder: 'Anything else Delta should keep in mind' })));
  const save = async e => {
    e.preventDefault();
    const changes = { ...draft };
    if (!Object.keys(changes).length) { toast('Nothing to save.'); return; }
    if (changes.title !== undefined && !changes.title.trim()) { toast('It needs a title.'); return; }
    if (await attempt("Couldn't save it", () => api('PUT', `/goals/${g.id}`, changes))) {
      for (const name in changes) if (draft[name] === changes[name]) delete draft[name];  // typed on since: still unsaved
      if (!Object.keys(draft).length) drafts.delete(g.id);
      toast('Saved.');
      load();
    }
  };
  return h('div', { class: 'editor' },
    h('form', { class: 'stack', onsubmit: save },
      h('div', { class: 'goal-fields' },
        field('Title', title, { wide: true }), field('Why', why, { wide: true }),
        field('Target date', target, { hint: 'Leave empty for none.' }), field('Priority', priority), field('Status', status),
        field('Notes', notes, { wide: true })),
      h('div', { class: 'editor-foot' },
        button('Save', { icon: 'check', kind: 'primary', type: 'submit' }),
        data.sharing ? button(data.seen?.[g.id] ? 'Change who sees it' : 'Share', { icon: 'people', kind: 'ghost', onclick: () => shareGoal(g.id, load) }) : null,
        historyButton({ kind: 'goal', item: g.id, name: g.title, onchange: load }),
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
  if (!await confirmDialog(`Delete "${g.title}"?`, 'Its milestones and links go with it. You can bring it back from History. To keep it in view instead, set it to Dropped or Done.', { ok: 'Delete', danger: true })) return;
  if (await attempt("Couldn't delete it", () => api('DELETE', `/goals/${g.id}`))) {
    openId = null;
    drafts.delete(g.id);
    steps.delete(g.id);
    toast('Deleted.');
    load();
  }
}

// ---- milestones -------------------------------------------------------------------------------------------

function milestones(g) {
  const step = steps.get(g.id) ?? { title: '', due: '' };
  const name = h('input', { value: step.title, attrs: { maxlength: '200', placeholder: 'Add a milestone', 'aria-label': 'New milestone' } });
  const due = h('input', { type: 'date', value: step.due, attrs: { 'aria-label': 'Due' } });
  for (const control of [name, due]) control.addEventListener('input', () => steps.set(g.id, { title: name.value, due: due.value }));
  const add = async e => {
    e.preventDefault();
    if (!name.value.trim()) return;
    if (await attempt("Couldn't add it", () => api('POST', `/goals/${g.id}/milestones`, { title: name.value.trim(), due: due.value || null }))) {
      steps.delete(g.id);
      await load();
      els.list.querySelector('.goal.open .goal-add input')?.focus();  // for the next one
    }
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
      button('Delete', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: () => removeMilestone(g, m) })));
}

async function removeMilestone(g, m) {
  if (!await attempt("Couldn't delete it", () => api('DELETE', `/goals/${g.id}/milestones/${m.id}`))) return;
  toast(`Deleted "${m.title}".`, {
    action: 'Undo', onAction: async () => {
      if (await attempt("Couldn't undo", () => api('POST', `/goals/${g.id}/milestones`, { title: m.title, due: m.due, status: m.status }))) load();
    },
  });
  load();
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

function links(g) {
  return h('section', { class: 'goal-section' },
    h('h3', { class: 'section-title', text: 'Linked' }),
    h('div', { class: 'goal-links' },
      ...g.links.map(l => {
        const href = itemHref(l.targetGid);
        const label = l.label || l.targetGid;
        return h('span', { class: 'chip goal-link' },
          href ? h('a', { href, text: label }) : h('span', { text: label, attrs: { title: l.targetGid } }),
          h('button', { class: 'chip-x', type: 'button', attrs: { 'aria-label': `Unlink ${label}`, title: 'Unlink' }, onclick: async () => {
            if (await attempt("Couldn't unlink it", () => api('DELETE', `/goals/${g.id}/links/${l.id}`))) load();
          } }, icon('close', 14)));
      }),
      button('Link…', { icon: 'add', kind: 'ghost small', onclick: () => pickLink(g) })));
}

async function pickLink(g) {
  const item = await pickItem({ title: `Link to "${g.title}"`, exclude: g.links.map(l => l.targetGid) });
  if (item && await attempt("Couldn't link it", () => api('POST', `/goals/${g.id}/links`, { gid: item.gid, label: item.title }))) load();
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

/**
 * The four fields, each saved when you leave it. A save changes only that field's mark, never the text on the page: you may be
 * typing in the next one by the time it's back.
 */
function renderProfile() {
  const told = h('p', { class: 'hint' });
  const marks = [];
  const showMarks = () => {
    told.textContent = profile.refreshed
      ? `Delta's picture of your life this week, from ${when(profile.refreshed)}. Change anything: what you change, it leaves alone.`
      : "Delta's picture of your life this week. It writes this from what it learns; you can fill it in yourself.";
    marks.forEach(show => show());
  };
  const change = async (body, says) => {
    if (!await attempt("Couldn't save it", async () => { profile = await api('PUT', '/life-profile', body); })) return;
    toast(says);
    showMarks();
  };
  const fields = PROFILE_FIELDS.map(([name, label, hint]) => {
    const area = autogrow(h('textarea', { value: profile[name] ?? '', rows: 2, maxLength: 600, placeholder: hint }));
    area.addEventListener('change', () => {
      const text = area.value.trim();
      if (text !== (profile[name] ?? '')) change({ [name]: text }, text ? "Saved. Delta won't change it." : 'Cleared. Delta fills it in again at its next look.');
    });
    const box = field(label, area, { wide: true });
    const yours = h('span', { class: 'yours', text: 'changed by you' });
    box.querySelector('label').append(yours);
    const release = button('Let Delta update it', { kind: 'ghost small', onclick: () => change({ release: [name] }, 'Delta may update it again.') });
    marks.push(() => { yours.hidden = release.hidden = !profile.userEditedFields.includes(name); });
    return h('div', { class: 'stack tight' }, box, release);
  });
  showMarks();
  els.side.replaceChildren(h('div', { class: 'card life-profile' },
    h('div', { class: 'card-head' }, h('h2', { text: 'Right now' }),
      button('History', { icon: 'history', iconOnly: true, kind: 'ghost small', onclick: () => openHistory({ kind: 'lifeProfile', item: 1, name: 'Right now', onchange: loadProfile }) }),
      button('Refresh now', { icon: 'refresh', kind: 'ghost small', onclick: refreshProfile })),
    told, ...fields));
}

async function refreshProfile() {
  if (await attempt("Couldn't refresh it", async () => { profile = await api('POST', '/life-profile/refresh'); })) {
    toast('Updated.');
    renderProfile();
  }
}
