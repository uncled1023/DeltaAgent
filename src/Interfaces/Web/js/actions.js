// Two pages on what Delta does for you (ActionsApi.cs). Approvals: what it's ready to do once you say yes, and the time it
// blocked on your calendar. Settings › What Delta may do: how far it may go by itself, the routines it runs, whom it may
// message, and your rules. Delta and each space have their own; here they're one, each naming where it is.
import { api, engineApi, h, icon, button, toast, attempt, placeholder, dialog, confirmDialog, field, autogrow, pageWorkspaces, workspaceTitle, when, words, SignedOut } from './ui.js';
import { historyButton } from './history.js';
import { TIERS, TIER_NAMES } from './tiers.js';

const HUB = '';  // Delta itself, among the places
const PAGES = {
  approvals: { label: 'Approvals', href: '#approvals', tabs: [['queue', 'Waiting'], ['calendar', 'Calendar']] },
  permissions: { label: 'What Delta may do', href: '#settings/permissions', tabs: [['itself', 'By itself'], ['routines', 'Routines'], ['messages', 'Messages'], ['rules', 'Your rules']] },
};
const STATUS = { executed: ['Done', 'ok'], undone: ['Undone', 'off'], dismissed: ['Not done', 'off'], expired: ['Expired', 'off'], unsure: ['May have been sent', 'warn'] };
const KIND_ICON = {
  homeControl: 'home', notify: 'info', todoAdd: 'check', shoppingAdd: 'shopping', phoneAlarm: 'snooze', phoneSetting: 'phone', calendarBlock: 'event',
  gmailDraft: 'mail', sendEmail: 'mail', sendText: 'sms',
};
const SENDS = new Set(['sendEmail', 'sendText']);
const WEEK = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'];
const capital = s => s ? s[0].toUpperCase() + s.slice(1) : '';

let els, app, tab = 'queue', places = [HUB], missing = [], loading = 0, ticking = 0, openPlaybook = null;
const built = {};  // each page's own elements; els is the one shown

function build(page, section, shared) {
  const { label, href, tabs } = PAGES[page];
  app = shared;
  const own = built[page] = {
    tabs: h('nav', { class: 'tabs actions-tabs', attrs: { 'aria-label': label } },
      tabs.map(([key, text]) => h('a', { class: 'tab', href: `${href}/${key}`, dataset: { tab: key }, text }))),
    note: h('p', { class: 'hint tone-warn', hidden: true }),
    body: h('div', { class: 'actions-body' }),
    create: button('New routine', { icon: 'add', kind: 'primary', onclick: () => editPlaybook(null) }),
  };
  section.classList.add('view-actions');
  // In Settings the page's name is already above it.
  section.append(...(page === 'approvals' ? [h('header', { class: 'page-head' }, h('h1', { text: label }))] : []),
    h('div', { class: 'toolbar' }, own.tabs, own.create), own.note, own.body);
}

export const mount = (section, shared) => build('approvals', section, shared);
export const show = ([which] = []) => open('approvals', which);

/** Settings › What Delta may do. */
export const permissions = {
  mount: (section, shared) => build('permissions', section, shared),
  show: which => open('permissions', which),
};

async function open(page, which) {
  const { tabs } = PAGES[page];
  els = built[page];
  const next = tabs.some(([key]) => key === which) ? which : tabs[0][0];
  if (next !== tab) els.body.replaceChildren();
  tab = next;
  for (const a of els.tabs.children) { if (a.dataset.tab === tab) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current'); }
  els.create.hidden = tab !== 'routines';
  try {
    places = [HUB, ...(await pageWorkspaces(true)).list.map(p => p.name)];
  } catch (e) {
    if (e instanceof SignedOut) return;
  }
  load();
}

export function hide() {
  clearInterval(ticking);
  loading++;  // a look on its way doesn't start the countdown again
}

export const placeName = place => place === HUB ? 'Delta itself' : workspaceTitle(place);

const ask = (place, method, path, body) => place === HUB ? api(method, `/delta${path}`, body) : engineApi(method, path, body, place);

/** What each place says; one out of touch is named above the page, and the rest shown. */
async function everywhere(path, from, lost) {
  const found = await Promise.all(from.map(async place => {
    try {
      return { place, data: await ask(place, 'GET', path) };
    } catch (e) {
      if (e instanceof SignedOut) throw e;
      lost.push(place);
      return null;
    }
  }));
  return found.filter(Boolean);
}

const DRAW = { queue: drawQueue, itself: drawAutonomy, routines: drawPlaybooks, messages: drawSending, calendar: drawCalendar };
const PATH = { queue: '/actions', itself: '/actions', routines: '/playbooks', messages: '/outbox', calendar: '/calendar/blocks' };

async function load() {
  const mine = ++loading, which = tab, lost = [];
  clearInterval(ticking);
  if (!els.body.childElementCount) placeholder(els.body, 'Loading…');
  // Your rules, and what runs on a schedule, are kept with what Delta learned (notebook.js).
  const learned = which === 'rules' || which === 'routines' ? await import('./notebook.js') : null;
  if (mine !== loading) return;
  if (which === 'rules') {
    els.note.hidden = true;
    els.body.replaceChildren(learned.rules());
    return;
  }
  // Delta itself sends nothing and has no calendar of its own.
  const from = which === 'messages' || which === 'calendar' ? places.filter(p => p !== HUB) : places;
  try {
    const found = await everywhere(PATH[which], from, lost);
    if (mine !== loading) return;  // another tab was chosen, or something changed, since
    missing = lost;
    els.note.hidden = !missing.length;
    els.note.textContent = missing.length ? `Out of touch, so not shown: ${missing.map(placeName).join(', ')}.` : '';
    els.body.replaceChildren(...DRAW[which](found), ...(learned ? [learned.scheduled()] : []));
    if (which === 'queue') startTicking();
  } catch (e) {
    if (mine === loading && !(e instanceof SignedOut)) placeholder(els.body, `Couldn't load: ${e.message}`, 'bad');
  }
}

/** Does something somewhere, says so, and shows what came of it. */
async function change(what, place, method, path, body, says) {
  let result;
  const ok = await attempt(what, async () => { result = await ask(place, method, path, body); });
  if (ok && says) toast(typeof says === 'function' ? says(result) : says);
  await load();
  app.refreshBadge();
  return ok;
}

const section = (title, hint, rows, empty) => h('section', { class: 'actions-section' },
  h('h2', { class: 'section-title', text: title }), hint ? h('p', { class: 'hint', text: hint }) : null,
  rows.length ? h('div', { class: 'list' }, ...rows) : h('p', { class: 'empty', text: empty }));

function select(options, value, label) {
  const s = h('select', { attrs: { 'aria-label': label } }, ...Object.entries(options).map(([v, t]) => h('option', { value: v, text: t })));
  s.value = value;
  return s;
}

const checkbox = (label, on) => {
  const box = h('input', { type: 'checkbox', checked: on });
  return { box, line: h('label', { class: 'check-line' }, box, h('span', { text: label })) };
};

// ---- the queue ---------------------------------------------------------------------------------------------

/** What waits, everywhere: what's about to go first, by when; then the rest, newest first. */
const queue = found => found.flatMap(f => f.data.active.map(a => ({ ...a, place: f.place })))
  .sort((a, b) => (a.status === 'pendingSend' ? 0 : 1) - (b.status === 'pendingSend' ? 0 : 1)
    || (a.status === 'pendingSend' ? new Date(a.executeAt) - new Date(b.executeAt) : new Date(b.created) - new Date(a.created)));

/** The queue, for Today: what waits, and the places out of touch. */
export async function waitingEverywhere() {
  const lost = [];
  const found = await everywhere('/actions', [HUB, ...(await pageWorkspaces(true)).list.map(p => p.name)], lost);
  return { list: queue(found), lost: lost.map(placeName) };
}

export const approve = a => ask(a.place, 'POST', `/actions/${a.id}/approve`);
export const kindIcon = kind => KIND_ICON[kind] ?? 'bolt';

function drawQueue(found) {
  const active = queue(found);
  const recent = found.flatMap(f => f.data.recent.map(a => ({ ...a, place: f.place })))
    .sort((a, b) => new Date(b.decidedAt ?? b.created) - new Date(a.decidedAt ?? a.created)).slice(0, 40);
  return [...offers(found),
    section('Waiting for you', null, active.map(waiting), "Nothing is waiting. When Delta has something ready to do, it's here, and on your phone."),
    ...(recent.length ? [section('Lately', null, recent.map(past))] : [])];
}

/** "Do this by itself?": what you've approved every time. */
function offers(found) {
  const all = found.flatMap(f => f.data.offers.map(o => ({ ...o, place: f.place })));
  const answer = (o, keep) => change("Couldn't save that", o.place, 'POST', `/autonomy/offers/${o.id}`, { keep }, keep ? `Set to "${TIER_NAMES[o.to]}".` : 'It keeps asking.');
  return all.length ? [h('div', { class: 'card' }, h('h2', { class: 'section-title', text: 'Do these by itself?' }), ...all.map(o => h('div', { class: 'row offer' },
    h('div', { class: 'text' }, h('div', { class: 'title', text: o.text }), h('div', { class: 'sub', text: `${placeName(o.place)} · ${TIER_NAMES[o.to]}. ${TIERS[o.to][1]}` })),
    h('div', { class: 'row-actions' },
      button('Keep asking', { kind: 'ghost', onclick: () => answer(o, false) }),
      button('Yes', { icon: 'check', kind: 'soft', onclick: () => answer(o, true) })))))] : [];
}

function waiting(a) {
  const going = a.status === 'pendingSend';
  return h('div', { class: `item action${going ? ' flagged' : ''}` },
    h('div', { class: 'item-row' }, icon(KIND_ICON[a.kind] ?? 'bolt'),
      h('div', { class: 'item-main static' },
        h('span', { class: 'item-title', text: a.title }),
        a.summary && a.summary !== a.title ? h('span', { class: 'item-sub wrap', text: a.summary }) : null,
        a.because ? h('span', { class: 'item-sub wrap', text: a.because }) : null,
        a.resultNote ? h('span', { class: 'item-sub wrap tone-warn', text: a.resultNote }) : null,
        h('span', { class: 'hint', text: `${placeName(a.place)} · ${when(a.created)}${!going && a.expires ? ` · goes away ${when(a.expires)}` : ''}` }))),
    // All of what would be sent, and to whom: you approve what you've read.
    a.message ? h('div', { class: 'action-message' },
      h('p', { class: 'hint', text: `To ${a.message.to || 'nobody yet'}${a.message.subject ? ` · ${a.message.subject}` : ''}` }),
      h('p', { class: 'action-body', text: a.message.body })) : null,
    h('div', { class: 'action-foot' },
      button(going ? 'Send now' : a.message ? 'Send' : 'Do it', { icon: a.message ? 'send' : 'check', kind: going ? 'soft' : 'primary',
        onclick: () => change("Couldn't do it", a.place, 'POST', `/actions/${a.id}/approve`, undefined, r => r.message || 'Done.') }),
      button(going ? "Don't send" : 'Not now', { icon: 'close', kind: going ? 'danger' : 'ghost',
        onclick: () => change("Couldn't stop it", a.place, 'POST', `/actions/${a.id}/cancel`, undefined, going ? 'Not sent.' : 'Left alone.') }),
      going ? h('span', { class: 'hint countdown', dataset: { at: a.executeAt } }) : null));
}

/** Counts a message's minute down, and looks again once it's gone (Delta sends within ten seconds of the end). */
function startTicking() {
  const spans = [...els.body.querySelectorAll('.countdown')];
  if (!spans.length) return;
  let over = 0;
  const tick = () => {
    let late = false;
    for (const s of spans) {
      const left = Math.ceil((new Date(s.dataset.at) - Date.now()) / 1000);
      s.textContent = left > 0 ? `Goes in ${left} s` : 'Going now…';
      late ||= left <= 0;
    }
    if (late && ++over % 5 === 0) { load(); app.refreshBadge(); }
  };
  tick();
  ticking = setInterval(tick, 1000);
}

function past(a) {
  const [label, tone] = STATUS[a.status] ?? [words(a.status), 'off'];
  return h('div', { class: 'item' }, h('div', { class: 'item-row' }, icon(KIND_ICON[a.kind] ?? 'bolt'),
    h('div', { class: 'item-main static' },
      h('span', { class: 'item-title normal', text: a.title }),
      a.resultNote ? h('span', { class: 'item-sub wrap', text: a.resultNote }) : null,
      h('span', { class: 'hint', text: `${placeName(a.place)} · ${when(a.decidedAt ?? a.created)}` })),
    h('span', { class: `pill ${tone}`, text: label }),
    a.canUndo ? button('Undo', { icon: 'undo', kind: 'ghost', onclick: () => change("Couldn't undo it", a.place, 'POST', `/actions/${a.id}/undo`, undefined,
      'Undone. Delta asks before doing that again.') }) : null));
}

// ---- how far Delta may go ----------------------------------------------------------------------------------

/** One row for each thing, wherever it's done: what you set is set everywhere. */
function drawAutonomy(found) {
  const all = new Map();
  for (const f of found) for (const p of f.data.autonomy) all.set(p.pattern, [...(all.get(p.pattern) ?? []), { ...p, place: f.place }]);
  const rows = [...all.values()].sort((a, b) => b.some(p => p.used) - a.some(p => p.used) || a[0].title.localeCompare(b[0].title));
  return [...offers(found), section('What Delta may do by itself',
    `Delta asks first until you say otherwise. After you approve the same thing ${found[0]?.data.needed ?? 4} times in a row, it offers to do it by itself; undo one, and it asks again. Routines have their own setting, and messages are under Messages.`,
    rows.map(autonomy), 'Nothing yet.')];
}

function autonomy(at) {
  const first = at.find(p => p.used) ?? at[0];
  const tiers = [...new Set(at.map(p => p.tier))];
  const mixed = tiers.length > 1;
  const pick = select(mixed ? { '': 'Differs', ...TIER_NAMES } : TIER_NAMES, mixed ? '' : tiers[0], first.title);
  pick.addEventListener('change', async () => {
    if (!pick.value) return;
    pick.disabled = true;
    // Each place on its own: one that fails doesn't stop the others, and the page then shows what each has.
    const failed = [];
    await Promise.all(at.map(p => ask(p.place, 'POST', '/autonomy', { pattern: p.pattern, tier: pick.value })
      .catch(e => { failed.push(`${placeName(p.place)}: ${e.message}`); })));
    toast(failed.length ? `Couldn't save it everywhere. ${failed.join(' ')}` : `${TIER_NAMES[pick.value]}.`);
    load();
  });
  const used = at.filter(p => p.used);
  const forget = async () => {
    if (!await confirmDialog(`Start over on "${first.title}"?`, 'Delta forgets how often you approved or undid it, and asks first.', { ok: 'Start over' })) return;
    if (await attempt("Couldn't do it", () => Promise.all(used.map(p => ask(p.place, 'DELETE', `/autonomy?pattern=${encodeURIComponent(p.pattern)}`))))) toast('Delta asks first again.');
    load();
  };
  const approvals = Math.max(...at.map(p => p.approvals)), undos = at.reduce((n, p) => n + p.undos, 0);
  const says = [mixed ? at.map(p => `${placeName(p.place)}: ${TIER_NAMES[p.tier]}`).join(' · ') : TIERS[tiers[0]][1],
    approvals ? `approved ${approvals} in a row` : null, undos ? `undone ${undos === 1 ? 'once' : `${undos} times`}` : null].filter(Boolean).join(' · ');
  return h('div', { class: 'item' }, h('div', { class: 'item-row wraps' },
    h('div', { class: 'item-main static' }, h('span', { class: 'item-title normal', text: first.title }), h('span', { class: 'item-sub wrap', text: says })),
    pick,
    used.length ? button('Start over', { icon: 'refresh', iconOnly: true, kind: 'ghost', onclick: forget }) : null));
}

// ---- playbooks ---------------------------------------------------------------------------------------------

function drawPlaybooks(found) {
  const all = found.flatMap(f => f.data.playbooks.map(p => ({ ...p, place: f.place }))).sort((a, b) => b.enabled - a.enabled || a.name.localeCompare(b.name));
  return [section('When something happens', 'Delta does these steps by itself when it does. Make one here, or tell Delta ("when I leave for work, turn everything off").',
    all.map(playbook), 'No routines yet.')];
}

const keyOf = p => `${p.place}:${p.id}`;

function playbook(p) {
  const open = openPlaybook === keyOf(p);
  const on = checkbox('On', p.enabled);
  on.box.setAttribute('aria-label', `${p.name}: on`);
  on.box.addEventListener('change', () => change("Couldn't change it", p.place, 'PUT', `/playbooks/${p.id}`, { enabled: on.box.checked }, on.box.checked ? 'On.' : 'Off.'));
  return h('div', { class: `item${open ? ' open' : ''}` },
    h('div', { class: 'item-row' },
      h('button', { class: 'item-main', type: 'button', attrs: { 'aria-expanded': String(open) }, onclick: () => { openPlaybook = open ? null : keyOf(p); load(); } },
        h('span', { class: 'item-title', text: p.name }),
        h('span', { class: 'item-sub wrap', text: p.when }),
        h('span', { class: 'hint', text: `${placeName(p.place)} · ${TIER_NAMES[p.tier]} · ${p.last ? `last ran ${when(p.last.triggeredAt)}` : "hasn't run yet"}` })),
      on.line),
    open ? details(p) : null);
}

function details(p) {
  const runs = h('div', { class: 'rows' });
  placeholder(runs, 'Loading…');
  ask(p.place, 'GET', `/playbooks/${p.id}/runs?take=10`).then(r => {
    if (r.runs.length) runs.replaceChildren(...r.runs.map(run)); else placeholder(runs, "It hasn't run yet.");
  }).catch(e => { if (!(e instanceof SignedOut)) placeholder(runs, `Couldn't load: ${e.message}`, 'bad'); });
  const limits = [p.conditions.respectQuietHours ? 'not in quiet hours' : null, p.conditions.atHomeOnly ? "only when you're home" : null,
    p.conditions.days?.length ? `only ${p.conditions.days.map(capital).join(', ')}` : null, `at most every ${p.cooldownMinutes} min`].filter(Boolean).join(', ');
  return h('div', { class: 'editor' },
    p.description ? h('p', { class: 'secondary', text: p.description }) : null,
    h('ol', { class: 'playbook-steps' }, p.steps.map(s => h('li', {}, icon(KIND_ICON[s.kind] ?? 'bolt', 18), h('span', { text: s.title }),
      SENDS.has(s.kind) ? h('span', { class: 'hint', text: `to ${s.payload.contactName || s.payload.to}` }) : null))),
    h('p', { class: 'hint', text: `${capital(limits)}.` }),
    h('div', { class: 'editor-foot' },
      button('Edit', { icon: 'edit', kind: 'primary', onclick: () => editPlaybook(p) }),
      button('Run now', { icon: 'bolt', kind: 'soft', onclick: () => change("Couldn't run it", p.place, 'POST', `/playbooks/${p.id}/run`, undefined,
        r => p.tier === 'stage' ? 'Ready. Its steps are in Approvals.' : r.status === 'done' ? 'Done.' : "Some of it didn't work: see when it ran.") }),
      historyButton({ kind: 'playbook', item: p.id, name: p.name, place: p.place, onchange: load }),
      button('Delete', { icon: 'delete', kind: 'ghost', onclick: async () => {
        if (await confirmDialog(`Delete "${p.name}"?`, 'You can bring it back from History. To stop it for a while, turn it off.', { ok: 'Delete', danger: true }))
          await change("Couldn't delete it", p.place, 'DELETE', `/playbooks/${p.id}`, undefined, 'Deleted.');
      } })),
    h('h3', { class: 'section-title', text: 'When it ran' }), runs);
}

const run = r => h('div', { class: 'row' }, h('div', { class: 'text' },
  h('div', { class: 'title', text: r.triggerDetail }), ...r.result.split(' | ').map(line => h('div', { class: 'sub', text: line }))),
  r.status === 'done' ? null : h('span', { class: 'pill warn', text: 'Not all of it' }), h('span', { class: 'hint', text: when(r.triggeredAt) }));

/** One control for a field the server describes; read() is what's in it. */
function control(f, now) {
  if (f.type === 'yesNo') {
    const c = checkbox(f.label, String(now) === 'true');
    return { node: h('div', { class: 'field' }, c.line, f.hint ? h('p', { class: 'hint', text: f.hint }) : null), read: () => c.box.checked };
  }
  const input = f.type === 'choice' ? select(Object.fromEntries(f.options.map(o => [o.value, o.label])), now || f.options[0].value, f.label)
    : f.type === 'long' ? autogrow(h('textarea', { rows: 2, maxLength: 4000, value: String(now ?? '') }))
    : h('input', { type: f.type === 'number' ? 'number' : f.type === 'time' ? 'time' : 'text', value: String(now ?? ''), attrs: { min: f.type === 'number' ? '0' : null, maxlength: '500' } });
  return { node: field(f.required || f.type === 'choice' ? f.label : `${f.label} (optional)`, input, { hint: f.hint, wide: f.type === 'long' }), read: () => input.value.trim() };
}

/** The fields a trigger or a step takes; read() is all of them, with whatever else was there kept. */
function fieldset(fields, given) {
  // What a field starts as is for a new one: something left empty in one that's kept stays empty.
  const controls = fields.map(f => [f.name, control(f, given ? given[f.name] : f.default)]);
  return { nodes: controls.map(([, c]) => c.node), read: () => ({ ...given, ...Object.fromEntries(controls.map(([name, c]) => [name, c.read()])) }) };
}

async function editPlaybook(p) {
  // Where it's kept, when it's new: what it can wait for and do depends on that.
  let place = p?.place ?? places.find(w => w !== HUB && !missing.includes(w)) ?? HUB, form;
  if (!await attempt("Couldn't open it", async () => { form = await ask(place, 'GET', '/playbooks/form'); })) return;
  const name = h('input', { value: p?.name ?? '', attrs: { maxlength: '120', placeholder: 'Leaving for work' } });
  const about = h('input', { value: p?.description ?? '', attrs: { maxlength: '500' } });
  const where = select(Object.fromEntries(places.map(w => [w, placeName(w)])), place, 'Where');
  const starts = h('select'), startHint = h('p', { class: 'hint' }), startFields = h('div', { class: 'goal-fields' }), stepList = h('div', { class: 'playbook-edit' });
  const tier = select(TIER_NAMES, p?.tier ?? 'stage', 'How far it may go'), tierHint = h('p', { class: 'hint' });
  const quiet = checkbox('Not in quiet hours', p?.conditions.respectQuietHours ?? true), home = checkbox("Only when I'm home", p?.conditions.atHomeOnly ?? false);
  const cooldown = h('input', { type: 'number', value: String(p?.cooldownMinutes ?? 60), attrs: { min: '1', max: '10080' } });
  // "weekdays" and "weekends" (as the chat may have made it) are their days here.
  const days = new Set((p?.conditions.days ?? []).map(d => d.toLowerCase())
    .flatMap(d => d === 'weekdays' ? WEEK.slice(0, 5) : d === 'weekends' ? WEEK.slice(5) : d === 'daily' ? WEEK : [d]));
  const dayRow = h('div', { class: 'filters', attrs: { role: 'group', 'aria-label': 'Only on' } }, WEEK.map(d => {
    const b = h('button', { class: `chip-button${days.has(d) ? ' on' : ''}`, type: 'button', text: capital(d.slice(0, 3)), attrs: { 'aria-pressed': String(days.has(d)), 'aria-label': capital(d) } });
    b.addEventListener('click', () => {
      if (days.has(d)) days.delete(d); else days.add(d);
      b.classList.toggle('on', days.has(d));
      b.setAttribute('aria-pressed', String(days.has(d)));
    });
    return b;
  }));

  // What starts it. What each kind had is kept while you look at another.
  const filled = new Map(p ? [[p.triggerKind, p.trigger ?? {}]] : []);
  let trigger, shown;
  const drawTrigger = () => {
    const t = form.triggers.find(x => x.kind === starts.value);
    shown = t.kind;
    trigger = fieldset(t.fields, filled.get(t.kind));
    startHint.textContent = t.unavailable || t.hint;
    startHint.classList.toggle('tone-warn', !!t.unavailable);
    startFields.replaceChildren(...trigger.nodes);
  };
  const drawStarts = () => {
    const was = starts.value || p?.triggerKind || 'schedule';
    starts.replaceChildren(...form.triggers.map(t => h('option', { value: t.kind, text: t.unavailable ? `${t.title} (not here)` : t.title, disabled: !!t.unavailable && t.kind !== p?.triggerKind })));
    starts.value = starts.querySelector(`option[value="${was}"]`)?.disabled ? 'schedule' : was;
    drawTrigger();
  };
  starts.addEventListener('change', () => { filled.set(shown, trigger.read()); drawTrigger(); });

  // What it does, in order. Drawn again when a step is added, moved or becomes another kind, from what's typed so far.
  let steps = (p?.steps ?? [{ kind: 'homeControl', title: '' }]).map(s => ({ ...s, payload: p ? s.payload ?? {} : undefined }));
  const typed = () => steps.map(s => s.read());
  const redraw = next => { steps = next; drawSteps(); };
  const drawSteps = () => stepList.replaceChildren(...steps.map((s, i) => {
    const kind = form.steps.find(x => x.kind === s.kind);
    const pick = h('select', { attrs: { 'aria-label': `Step ${i + 1}` } }, ...(kind ? [] : [h('option', { value: s.kind, text: `${capital(words(s.kind))} (not possible here)` })]),
      ...form.steps.map(x => h('option', { value: x.kind, text: x.title })));
    pick.value = s.kind;
    // The kind's own name, when it wasn't called anything else, isn't something typed.
    const title = h('input', { value: s.title === kind?.title ? '' : s.title, attrs: { maxlength: '120', placeholder: kind?.title ?? '' } });
    const fields = fieldset(kind?.fields ?? [], s.payload);
    const undo = kind?.undo ? control(kind.undo, s.undoPayload?.[kind.undo.name]) : null;
    s.read = () => ({ kind: s.kind, title: title.value.trim() || kind?.title || capital(words(s.kind)), payload: fields.read(),
      undoPayload: undo ? { [kind.undo.name]: undo.read() } : s.undoPayload ?? null });
    pick.addEventListener('change', () => { const all = typed(); all[i] = { kind: pick.value, title: title.value.trim() }; redraw(all); });
    const move = by => { const all = typed(); [all[i], all[i + by]] = [all[i + by], all[i]]; redraw(all); };
    return h('div', { class: 'playbook-step' },
      h('div', { class: 'playbook-step-head' }, h('span', { class: 'hint', text: `${i + 1}.` }), pick,
        button('Move up', { icon: 'chevron', iconOnly: true, kind: 'ghost turn-up', disabled: i === 0, onclick: () => move(-1) }),
        button('Move down', { icon: 'chevron', iconOnly: true, kind: 'ghost turn-down', disabled: i === steps.length - 1, onclick: () => move(1) }),
        button('Remove step', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: () => redraw(typed().filter((_, n) => n !== i)) })),
      kind?.hint ? h('p', { class: 'hint', text: kind.hint }) : null,
      h('div', { class: 'goal-fields' }, ...fields.nodes, undo?.node ?? null, field('Call it (optional)', title)));
  }));
  const addStep = button('Add a step', { icon: 'add', kind: 'soft', onclick: () => redraw([...typed(), { kind: 'notify', title: '' }]) });

  const drawTier = () => { tierHint.textContent = `${TIERS[tier.value][1]}${tier.value === 'autonomous' ? ' A message goes only to someone allowed under Sending, after a minute to stop it.' : ''}`; };
  tier.addEventListener('change', drawTier);
  where.addEventListener('change', async () => {
    const next = where.value;
    let its;
    if (!await attempt("Couldn't look there", async () => { its = await ask(next, 'GET', '/playbooks/form'); })) { where.value = place; return; }
    filled.set(shown, trigger.read());
    [place, form] = [next, its];
    drawStarts();
    redraw(typed());
  });
  drawStarts();
  drawSteps();
  drawTier();

  await dialog({
    title: p ? 'Routine' : 'New routine', wide: true,
    body: [
      h('div', { class: 'goal-fields' }, field('Name', name, { wide: true }), field("What it's for (optional)", about, { wide: true }),
        p || places.length < 2 ? null : field('Where', where, { hint: 'The space whose calendar, house and messages it uses.' })),
      h('section', { class: 'goal-section' }, h('h3', { class: 'section-title', text: 'When' }), field('What starts it', starts), startHint, startFields),
      h('section', { class: 'goal-section' }, h('h3', { class: 'section-title', text: 'Do' }), stepList, h('div', {}, addStep)),
      h('section', { class: 'goal-section' }, h('h3', { class: 'section-title', text: 'How' }), field('How far it may go', tier), tierHint, quiet.line, home.line,
        h('p', { class: 'hint', text: 'Only on these days (none chosen: any day)' }), dayRow, field('At most every (minutes)', cooldown)),
    ],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: p ? 'Save' : 'Add routine', kind: 'primary', onclick: async () => {
        if (!name.value.trim()) { toast('It needs a name.'); return false; }
        const body = { name: name.value.trim(), description: about.value.trim(), triggerKind: starts.value, trigger: trigger.read(), steps: typed(), tier: tier.value,
          conditions: { respectQuietHours: quiet.box.checked, atHomeOnly: home.box.checked, days: days.size ? WEEK.filter(d => days.has(d)) : null },
          cooldownMinutes: Number(cooldown.value) || 60 };
        let made;
        if (!await attempt("Couldn't save it", async () => { made = await ask(place, p ? 'PUT' : 'POST', p ? `/playbooks/${p.id}` : '/playbooks', body); })) return false;
        openPlaybook = `${place}:${made.id}`;
        load();
        return true;
      } },
    ],
  });
}

// ---- sending -----------------------------------------------------------------------------------------------

function drawSending(found) {
  const can = found.filter(f => f.data.canSend);
  if (!can.length) return [h('p', { class: 'empty', text: 'No space here can send messages for you.' })];
  const allowed = can.flatMap(f => f.data.allowed.map(a => ({ ...a, place: f.place, of: f.data.rules.find(r => r.key.toLowerCase() === a.ruleKey.toLowerCase()) })));
  const log = can.flatMap(f => f.data.log.map(m => ({ ...m, place: f.place }))).sort((a, b) => new Date(b.sentAt) - new Date(a.sentAt)).slice(0, 50);
  const rules = can.flatMap(f => f.data.rules.map(r => ({ ...r, place: f.place })));
  return [
    section('Who Delta may message by itself', 'Only these, only from their routine, and always with a minute to stop it. Everything else waits for your tap.',
      allowed.map(allow), 'Nobody. Every message waits for your tap.'),
    rules.length ? h('div', {}, button('Allow someone', { icon: 'add', kind: 'soft', onclick: () => addAllowed(rules) }))
      : h('p', { class: 'hint', text: 'To allow someone, first make a routine with a step that sends a message.' }),
    section('Sent for you', null, log.map(sent), 'Nothing yet.')];
}

function allow(a) {
  const on = checkbox('On', a.enabled);
  on.box.setAttribute('aria-label', `${a.contactName}: on`);
  on.box.addEventListener('change', () => change("Couldn't change it", a.place, 'PUT', `/outbox/allowlist/${a.id}`, { enabled: on.box.checked }, on.box.checked ? 'On.' : "Off. Those wait for your tap."));
  const most = h('input', { type: 'number', value: String(a.maxPerDay), attrs: { min: '1', max: '20', 'aria-label': 'At most a day' } });
  most.addEventListener('change', () => change("Couldn't change it", a.place, 'PUT', `/outbox/allowlist/${a.id}`, { maxPerDay: Number(most.value) || 1 }, 'Saved.'));
  return h('div', { class: 'item' }, h('div', { class: 'item-row wraps' }, icon(a.channel === 'email' ? 'mail' : 'sms'),
    h('div', { class: 'item-main static' }, h('span', { class: 'item-title', text: a.contactName }),
      h('span', { class: 'item-sub wrap', text: `${a.recipient} · from "${a.rule}"` }),
      a.of && !a.of.byItself ? h('span', { class: 'item-sub wrap tone-warn', text: `"${a.rule}" asks first, so its messages wait for your tap. Set it to "${TIER_NAMES.autonomous}" to use this.` }) : null,
      h('span', { class: 'hint', text: placeName(a.place) })),
    h('label', { class: 'hint per-day' }, most, ' a day'), on.line,
    historyButton({ kind: 'sendRule', item: a.id, name: a.contactName, place: a.place, onchange: load }),
    button('Remove', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: async () => {
      if (await confirmDialog(`Stop messaging ${a.contactName}?`, `Messages from "${a.rule}" wait for your tap again.`, { ok: 'Remove', danger: true }))
        await change("Couldn't remove it", a.place, 'DELETE', `/outbox/allowlist/${a.id}`, undefined, 'Removed.');
    } })));
}

function addAllowed(rules) {
  const choices = rules.flatMap(r => r.to.map(to => ({ ...to, rule: r })));
  const pick = select(Object.fromEntries(choices.map((c, i) => [i, `${c.contactName || c.recipient} (${c.channel}) from "${c.rule.title}" · ${placeName(c.rule.place)}`])), '0', 'Who');
  const most = h('input', { type: 'number', value: '3', attrs: { min: '1', max: '20' } });
  const shown = h('p', { class: 'hint' });
  const draw = () => { const c = choices[pick.value]; shown.textContent = `To ${c.recipient}, ${c.channel === 'email' ? 'by email' : 'as a text'}.`; };
  pick.addEventListener('change', draw);
  draw();
  return dialog({
    title: 'Allow someone',
    body: [field('Who, and from which routine', pick), shown, field('At most a day', most),
      h('p', { class: 'hint', text: 'Delta sends these without asking. You get a notification, with a minute to stop each one.' })],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Allow', kind: 'primary', onclick: async () => {
        const c = choices[pick.value];
        if (!await attempt("Couldn't save it", () => ask(c.rule.place, 'POST', '/outbox/allowlist',
          { contactName: c.contactName || c.recipient, channel: c.channel, recipient: c.recipient, ruleKey: c.rule.key, maxPerDay: Number(most.value) || 3 }))) return false;
        load();
        return true;
      } },
    ],
  });
}

const SENT = { sent: ['Sent', 'ok'], cancelled: ['Stopped', 'off'], failed: ['Failed', 'bad'], unsure: ['May have been sent', 'warn'] };

function sent(m) {
  const [label, tone] = SENT[m.status] ?? [words(m.status), 'off'];
  return h('div', { class: 'item' }, h('div', { class: 'item-row' }, icon(m.channel === 'email' ? 'mail' : 'sms'),
    h('div', { class: 'item-main static' }, h('span', { class: 'item-title normal', text: m.contactName || m.recipient }),
      h('span', { class: 'item-sub wrap', text: [m.subject, m.bodyPreview].filter(Boolean).join(': ') }),
      h('span', { class: 'hint', text: [placeName(m.place), when(m.sentAt), m.rule].filter(Boolean).join(' · ') })),
    h('span', { class: `pill ${tone}`, text: label })));
}

// ---- the calendar ------------------------------------------------------------------------------------------

function drawCalendar(found) {
  const blocks = found.flatMap(f => f.data.blocks.map(b => ({ ...b, place: f.place }))).sort((a, b) => new Date(a.start) - new Date(b.start));
  return [section('Time Delta blocked', 'What Delta put on your Google Calendar, from last week on.', blocks.map(block),
    found.some(f => f.data.connected) ? 'Nothing now.' : "Google Calendar isn't connected in any space. Connect it in a space's settings, and what Delta blocks is here.")];
}

function block(b) {
  const end = new Date(b.end).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });
  return h('div', { class: 'item' }, h('div', { class: 'item-row' }, icon('event'),
    h('div', { class: 'item-main static' }, h('span', { class: 'item-title normal', text: b.title }),
      h('span', { class: 'item-sub', text: `${when(b.start)} to ${end}` }), h('span', { class: 'hint', text: placeName(b.place) })),
    button('Take off', { icon: 'eventbusy', kind: 'ghost', onclick: async () => {
      if (await confirmDialog(`Take "${b.title}" off your calendar?`, "It's deleted from Google Calendar.", { ok: 'Take off', danger: true }))
        await change("Couldn't take it off", b.place, 'DELETE', `/calendar/blocks/${b.id}`, undefined, 'Taken off.');
    } })));
}
