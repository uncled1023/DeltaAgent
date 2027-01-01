// Loops: what you owe people and what you're waiting on, from every source. Each one opens in place to be
// rewritten (what, who, which way), given a due date, snoozed, closed or deleted.
import { api, engineApi, askSharing, whereIs, workspaceTitle, doersOf, doersPlace, doingChoices, doingOf, ownerOf, localOf, sharedWith, noteHref, h, icon, button, toast, attempt, dialog, correctInsight, talkAbout, reactToInsight, confirmDialog, field, autogrow, calendarDay, today, age, placeholder, whileSaving, SignedOut, pageWorkspaces } from './ui.js';
import * as seal from './seal.js';
import { historyButton } from './history.js';
import { canShare, shareItem, stopSharing } from './share.js';
import { hideState, hideButton } from './hide.js';

const TABS = [
  { key: 'mine', label: 'You owe' },
  { key: 'theirs', label: 'Waiting on' },
  { key: 'snoozed', label: 'Snoozed' },
  { key: 'closed', label: 'Done' },
];
const FILTERS = {
  All: () => true,
  Email: s => s === 'email' || s === 'emailSent',
  Meetings: s => s === 'meeting',
  Texts: s => s === 'text' || s === 'voicemail',
  Noted: s => ['manual', 'whenTalking', 'note'].includes(s),
};
const SOURCES = { email: 'Email', emailSent: 'You emailed', meeting: 'Meeting', text: 'Text', voicemail: 'Voicemail', whenTalking: 'Next time you talk', note: 'Note' };
const SOURCE_SAID = { email: 'the email', emailSent: 'the email', meeting: 'the meeting', text: 'the message', voicemail: 'the voicemail', note: 'the note' };

// "Not for me": what Delta got wrong about a loop it made. Each one teaches its extractors (docs/delta.md).
const WRONG = [
  { reason: 'someoneElse', label: 'It was asked of someone else', hint: 'You were only on the thread', icon: 'person' },
  { reason: 'noAsk', label: 'Nothing was really asked', hint: 'An FYI, a pitch, an ad, small talk', icon: 'info' },
  { reason: 'wrongDirection', label: "It's the other way round", hint: null, icon: 'undo' },
  { reason: 'inTheMoment', label: 'Just in the moment', hint: 'Done then and there; nothing to keep track of', icon: 'bolt' },
  { reason: 'other', label: 'Something else', hint: "It shouldn't be a to-do", icon: 'block' },
];
const REASON_TEXT = { someoneElse: 'Asked of someone else', noAsk: 'Nothing was really asked', wrongDirection: 'The other way round', inTheMoment: 'Just in the moment', other: 'Not a real item' };
const madeByDelta = l => !['manual', 'whenTalking'].includes(l.source);

let els, context, all = [], closures = [], tab = 'mine', filter = 'All', query = '', openId = null;

// Every loop has a global id (gid: owner:kind:id) and its workspace; what's done to it goes to that workspace.
const act = (l, verb, body) => api('POST', `/items/${encodeURIComponent(l.gid)}/${verb}`, body);

export function mount(section, ctx) {
  context = ctx;
  const search = h('input', { type: 'search', placeholder: 'Search', attrs: { 'aria-label': 'Search to-dos' } });
  search.addEventListener('input', () => { query = search.value.trim().toLowerCase(); render(); });
  els = {
    search,
    tabs: h('div', { class: 'tabs', attrs: { role: 'tablist' } }),
    filters: h('div', { class: 'filters' }),
    review: h('div', { class: 'review-banner', hidden: true }),
    noticed: h('div', { class: 'suggested noticed', hidden: true }),
    list: h('div', { class: 'list loops' }),
  };
  section.append(
    h('header', { class: 'page-head' },
      h('h1', { text: 'To-dos' }),
      h('div', { class: 'page-actions' },
        h('label', { class: 'search' }, icon('search', 18), search),
        button('Track something', { icon: 'add', kind: 'primary', onclick: addLoop }))),
    els.noticed,
    h('div', { class: 'toolbar' }, els.tabs, els.filters),
    els.review,
    els.list);
  section.addEventListener('keydown', e => { if (e.key === 'Escape' && openId !== null) { openId = null; render(); } });
}

export function show() { load(); loadNoticed(); }

// ---- Delta noticed: what the watchtower found across email, calendar, texts and home (as on the phone's Today) ----

const SEVERITY = { urgent: 'Today', soon: 'This week', fyi: 'FYI' };

async function loadNoticed() {
  let items;
  try {
    [items] = await Promise.all([api('GET', '/insights'), askSharing()]);
  } catch {
    els.noticed.hidden = true;
    return;
  }
  const shown = items.filter(i => !i.quiet).slice(0, 8);
  els.noticed.hidden = shown.length === 0;
  const react = async (i, action, done) => {
    if (await attempt("Couldn't save that", () => reactToInsight(i, action))) { toast(done); loadNoticed(); }
  };
  els.noticed.replaceChildren(
    h('div', { class: 'suggested-head' }, h('h2', { text: 'Delta noticed' }),
      h('span', { class: 'hint', text: 'Across your email, calendar, texts, packages and home. Your reactions tune what Delta brings up.' })),
    ...shown.map(i => h('article', { class: `review-item noticed-${i.severity}` },
      h('span', { class: `chip${i.severity === 'urgent' ? ' tone-bad' : i.severity === 'soon' ? ' tone-warn' : ''}`, text: [i.workspace ? whereIs(i.workspace, i.area) : '', SEVERITY[i.severity], i.when, i.pending ? 'saving…' : ''].filter(Boolean).join(' · ') }),
      i.link ? h('a', { class: 'item-title normal', href: i.link, target: '_blank', rel: 'noopener', text: i.title }) : h('span', { class: 'item-title normal', text: i.title }),
      h('span', { class: 'item-sub wrap', text: i.detail }),
      h('div', { class: 'review-actions' },
        button('Done', { icon: 'check', kind: 'primary small', onclick: () => react(i, 'done', 'Marked done.') }),
        button(i.reaction === 'useful' ? 'Useful ✓' : 'Useful', { icon: 'good', kind: 'ghost small', onclick: () => react(i, 'useful', 'Thanks. Delta will keep these coming.') }),
        button(i.reaction === 'notUseful' ? 'Not useful ✓' : 'Not useful', { icon: 'block', kind: 'ghost small', onclick: () => react(i, 'notUseful', 'Got it. Fewer like this.') }),
        button('Dismiss', { icon: 'close', kind: 'ghost small', onclick: () => react(i, 'dismiss', 'Dismissed.') }),
        i.correctable ? button('Correct', { icon: 'edit', kind: 'ghost small', onclick: async () => { if (await correctInsight(i)) setTimeout(() => loadNoticed(), 45000); } }) : null,
        i.id != null || i.gid ? button('Talk about it', { icon: 'chat', kind: 'ghost small', onclick: async () => { if (await talkAbout(i)) loadNoticed(); } }) : null,
        button('Never again', { icon: 'delete', kind: 'ghost small', onclick: () => react(i, 'mute', 'Delta won’t mention it again.') })))));
  whileSaving('loops-noticed', shown, loadNoticed, els.noticed);
}

async function load() {
  if (all.length === 0) placeholder(els.list, 'Loading…');
  try {
    [all, closures] = await Promise.all([
      api('GET', '/loops?all=true'),
      api('GET', '/loops/closed-by-delta').catch(e => { if (e instanceof SignedOut) throw e; return []; }),
      askSharing(),
    ]);
    render();
    seal.openCards(all, render);  // a Sealed workspace's, on an approved browser: what and who
    savingLoops();
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.list, `Couldn't load to-dos: ${e.message}`, 'bad');
  }
}

// A change on its way to a workspace: looked at again until it's there; not while one is open in the editor (that would lose
// what's typed), which waits for the next look.
const savingLoops = () => whileSaving('loops', all, () => openId === null ? load() : savingLoops(), els.list);

// A snooze is a day ("2026-12-12": back at its start) or a time ("2026-12-12T09:00", from Later… on a notification or the
// review); both compare as text against the local time now.
const nowLocal = () => { const d = new Date(); return `${today()}T${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`; };
const isSnoozed = l => l.status === 'open' && l.snoozedUntil && l.snoozedUntil > nowLocal();
const snoozeText = s => calendarDay(s.slice(0, 10)) + (s.length > 10
  ? ` ${new Date(`${s.slice(0, 10)}T${s.slice(11, 16)}`).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' })}` : '');
function bucket(l) {
  if (l.status !== 'open') return 'closed';
  if (isSnoozed(l)) return 'snoozed';
  return l.forMe === false ? 'theirs' : l.direction;  // someone else at home does it, or what's left of it
}

function renderReview() {
  els.review.hidden = closures.length === 0;
  els.review.replaceChildren(
    icon('bolt', 20),
    h('span', { class: 'grow', text: closures.length === 1 ? 'Delta closed 1 to-do it decided isn’t yours.' : `Delta closed ${closures.length} to-dos it decided aren’t yours.` }),
    button('Review', { kind: 'soft', onclick: openReview }));
}

function render() {
  renderReview();
  const counts = Object.fromEntries(TABS.map(t => [t.key, 0]));
  for (const l of all) counts[bucket(l)]++;
  els.tabs.replaceChildren(...TABS.map(t => h('button', {
    class: 'tab', type: 'button', attrs: { role: 'tab', 'aria-selected': String(t.key === tab) },
    onclick: () => { tab = t.key; openId = null; render(); },
  }, t.label, t.key !== 'closed' ? h('span', { class: 'count', text: counts[t.key] }) : null)));
  els.filters.replaceChildren(...Object.keys(FILTERS).map(f => h('button', {
    class: `chip-button${f === filter ? ' on' : ''}`, type: 'button', text: f, attrs: { 'aria-pressed': String(f === filter) },
    onclick: () => { filter = f; render(); },
  })));

  const items = all
    .filter(l => bucket(l) === tab && FILTERS[filter](l.source))
    .filter(l => !query || `${l.what} ${l.person} ${l.context}`.toLowerCase().includes(query))
    .sort(tab === 'closed' ? (a, b) => (b.resolvedAt ?? '').localeCompare(a.resolvedAt ?? '')
      : tab === 'snoozed' ? (a, b) => a.snoozedUntil.localeCompare(b.snoozedUntil)
      : (a, b) => (next(a).day ?? '9999').localeCompare(next(b).day ?? '9999') || b.since.localeCompare(a.since));
  if (items.length === 0) {
    placeholder(els.list, query || filter !== 'All' ? 'Nothing matches.'
      : { mine: "Nothing you owe anyone. 🎉", theirs: 'Not waiting on anyone.', snoozed: 'Nothing snoozed.', closed: 'Nothing closed in the last six months.' }[tab]);
    return;
  }
  els.list.replaceChildren(...items.map(l => row(l)));
}

// The day that matters now (as Delta works it out): when, until it passes; then the deadline (it rolls on); past the
// latest day it's overdue.
function next(l, t = today()) {
  if (l.due && l.due >= t) return { day: l.due, deadline: false };
  if (l.deadline) return { day: l.deadline, deadline: true };
  return { day: l.due ?? null, deadline: false };
}

function dueChip(l) {
  if (l.status !== 'open') return h('span', { class: 'pill off', text: { done: 'Done', notMine: 'Not yours', resolved: 'Answered', handled: 'Handled' }[l.status] ?? "Won't do" });
  if (isSnoozed(l)) return h('span', { class: 'pill off' }, icon('snooze', 14), ` ${snoozeText(l.snoozedUntil)}`);
  const t = today();
  const { day, deadline } = next(l, t);
  if (!day) return null;
  const word = deadline ? 'Deadline' : 'Due';
  const tone = day < t ? 'bad' : day === t ? 'warn' : 'off';
  const main = day < t ? `Overdue · ${calendarDay(day, false)}` : day === t ? `${word} today` : `${word} ${calendarDay(day)}`;
  // A when with a later deadline: both, so the deadline isn't a surprise.
  const later = !deadline && l.deadline && day >= t ? ` · by ${calendarDay(l.deadline)}` : '';
  return h('span', { class: `pill ${tone}`, text: main + later, attrs: deadline || later ? { title: `Deadline ${calendarDay(l.deadline)}` } : {} });
}

/** A workspace as the user named it: short names (HGC) in capitals, others capitalized (Work). */
export const workspaceName = w => w.length <= 4 ? w.toUpperCase() : w[0].toUpperCase() + w.slice(1);

function row(l) {
  const closed = l.status !== 'open';
  const expanded = openId === l.gid;
  const toggle = () => { openId = expanded ? null : l.gid; render(); };
  const from = [...new Set((l.origins?.length ? l.origins : [l]).map(o => SOURCES[o.source] ?? 'You noted'))].join(' + ');
  const sub = [l.workspace && l.workspace !== 'personal' ? whereIs(l.workspace, 'lists', l.hidden) : null, l.doingText, l.pending ? 'saving…' : null,
    l.person && l.person !== 'someone' ? l.person : null, from, closed && l.resolvedAt ? `closed ${age(l.resolvedAt)} ago` : `${age(l.since)}`, l.context !== l.person ? l.context : null]
    .filter(Boolean).join(' · ');
  const node = h('article', { class: `item loop${expanded ? ' open' : ''}${closed ? ' closed' : ''}` },
    h('div', { class: 'item-row' },
      !closed && l.myPartDone
        ? button('My part isn’t done', { icon: 'undo', iconOnly: true, kind: 'ghost', onclick: () => setStatus(l, 'open') })
        : closed
        ? button('Reopen', { icon: 'undo', iconOnly: true, kind: 'ghost', onclick: () => reopen(l) })
        : h('button', { class: 'check', type: 'button', attrs: { 'aria-label': `Done: ${l.what}`, title: 'Done' }, onclick: () => setStatus(l, 'done') }, icon('check', 16)),
      h('button', { class: 'item-main', type: 'button', attrs: { 'aria-expanded': String(expanded) }, onclick: toggle },
        h('span', { class: 'item-title', text: l.what }),
        h('span', { class: 'item-sub', text: sub })),
      dueChip(l),
      button(expanded ? 'Close' : 'Edit', { icon: expanded ? 'close' : 'edit', iconOnly: true, kind: 'ghost', onclick: toggle })));
  if (expanded) node.append(editor(l));
  return node;
}

// ---- the editor --------------------------------------------------------------------------------------

function editor(l) {
  const what = autogrow(h('textarea', { rows: 2, value: l.what, maxLength: 400 }));
  const who = h('input', { value: l.person === 'someone' ? '' : l.person, placeholder: 'Someone', maxLength: 80 });
  const direction = h('select', {}, h('option', { value: 'mine', text: 'I owe them' }), h('option', { value: 'theirs', text: 'They owe me' }));
  direction.value = l.direction;
  const due = h('input', { type: 'date', value: l.due ?? '' });
  const deadline = h('input', { type: 'date', value: l.deadline ?? '' });
  const snoozedDay = isSnoozed(l) ? l.snoozedUntil.slice(0, 10) : '';  // a time snooze shows as its day; left alone unless changed
  const snooze = h('input', { type: 'date', value: snoozedDay, min: today(1) });
  const quick = (label, days) => h('button', { class: 'chip-button', type: 'button', text: label, onclick: () => { snooze.value = today(days); } });
  const saturday = (6 - new Date().getDay() + 7) % 7 || 7, monday = (8 - new Date().getDay()) % 7 || 7;

  const doers = l.status === 'open' ? doersOf(l.workspace) : [];
  const doing = doers.length > 1 ? h('select', {}, ...doingChoices(doers).map(c => h('option', c))) : null;
  const doingNow = l.doing === 'one' ? `one:${l.doer ?? ''}` : l.doing ?? 'either';
  if (doing) doing.value = doingNow;
  const mine = doers.find(d => d.me);

  const quote = h('div', { class: 'quote' });
  if ((l.origins?.length ?? 0) > 1) { /* each origin shows its own words below */ }
  else if (l.quote) quote.append(h('q', { text: l.quote }));
  else if ((l.id != null || l.gid) && !['manual', 'whenTalking'].includes(l.source)) {  // a Sealed workspace's stays there
    quote.append(h('span', { class: 'hint', text: 'Finding where it came from…' }));
    const from = l.original ?? l.gid;  // one the user shared: what it came from is only in their own
    (l.id != null ? api('GET', `/loops/${l.id}/quote`) : engineApi('GET', `/loops/${localOf(from)}/quote`, undefined, ownerOf(from))).then(r => {
      l.quote = r.quote;
      quote.replaceChildren(r.quote ? h('q', { text: r.quote }) : h('span', { class: 'hint', text: "Delta couldn't find the sentence it came from." }));
    }).catch(() => quote.replaceChildren());
  }
  if ((l.origins?.length ?? 0) > 1) quote.append(origins(l));
  else if (l.link?.startsWith('delta://notes/')) quote.append(h('a', { class: 'source-link', href: noteHref(l.link) }, icon('open', 16), ' Open the note it came from'));
  else if (l.link) quote.append(h('a', { class: 'source-link', href: l.link, target: '_blank', rel: 'noopener noreferrer' }, icon('open', 16), ' Open where it came from'));

  const save = async () => {
    const changes = [];
    const person = who.value.trim();
    const edit = {};
    if (what.value.trim() !== l.what) edit.what = what.value.trim();
    if (person !== (l.person === 'someone' ? '' : l.person)) edit.person = person;
    if (direction.value !== l.direction) edit.direction = direction.value;
    if (!edit.what && edit.what !== undefined) { toast("A to-do needs to say what it is."); return; }
    if (Object.keys(edit).length) changes.push(act(l, 'edit', edit));
    if (due.value !== (l.due ?? '')) changes.push(act(l, 'due', { due: due.value || null }));
    if (deadline.value !== (l.deadline ?? '')) changes.push(act(l, 'deadline', { deadline: deadline.value || null }));
    if (snooze.value !== snoozedDay) changes.push(act(l, 'snooze', { until: snooze.value || null }));
    if (doing && doing.value !== doingNow) changes.push(act(l, 'doing', doingOf(doing.value)));
    if (changes.length === 0) { openId = null; render(); return; }
    if (await attempt("Couldn't save", () => Promise.all(changes))) {
      openId = null;
      toast(snooze.value && snooze.value !== snoozedDay ? `Saved. Snoozed until ${calendarDay(snooze.value)}.` : 'Saved.');
      await load();
      context.refreshBadge();
    }
  };

  const share = l.byMe || l.status !== 'open' || l.sealed || !canShare(l.gid) ? null
    : button('Share', { icon: 'people', kind: 'ghost', onclick: () => shareItem({ gid: l.gid, name: l.what, found: l.source !== 'manual' || l.origins?.length > 1, source: SOURCE_SAID[l.source] ?? 'what' }, reshared) });
  const form = h('form', { class: 'editor' },
    quote.childElementCount ? quote : null,
    h('div', { class: 'grid' },
      field('What', what, { wide: true }),
      field('Who', who),
      field('Which way', direction),
      doing ? field('Who does it', doing) : null,
      field('Due', due, { hint: 'When it’s meant to happen. Leave empty for none.' }),
      field('Deadline', deadline, { hint: 'The latest it can happen. Overdue only after this.' }),
      h('div', { class: 'field' },
        field('Snooze until', snooze),
        h('div', { class: 'quick' }, quick('Tomorrow', 1), quick('Weekend', saturday), quick('Next week', monday),
          h('button', { class: 'chip-button', type: 'button', text: 'Clear', onclick: () => { snooze.value = ''; } })))),
    h('div', { class: 'editor-foot' },
      button('Delete', { icon: 'delete', kind: 'ghost danger-text', onclick: () => remove(l) }),
      historyOf(l),
      l.byMe ? button('Stop sharing', { icon: 'person', kind: 'ghost', onclick: () => stopSharing({ gid: l.gid, name: l.what }, reshared) }) : share,
      h('span', { class: 'grow' }),
      doing && l.doing === 'either' ? button('I’ve got it', { icon: 'person', kind: 'soft', onclick: () => take(l, mine) }) : null,
      l.status === 'open' && madeByDelta(l) ? button('Not for me', { icon: 'close', kind: 'soft', onclick: () => notForMe(l) }) : null,
      l.status === 'open' ? button("Won't do", { icon: 'block', kind: 'soft', onclick: () => setStatus(l, 'wontDo') }) : null,
      l.status === 'open' ? button('Done', { icon: 'check', kind: 'soft', onclick: () => setStatus(l, 'done') }) : null,
      button('Save', { kind: 'primary', type: 'submit' })));
  // Something at home may be hidden from the others, and what's hidden until a day says so.
  if (l.status === 'open' && !l.sealed && (canShare(l.gid) || sharedWith(ownerOf(l.gid), 'lists').length)) {
    hideState(l.gid).then(state => {
      const hide = hideButton(state, { gid: l.gid, name: l.what }, reshared);
      if (state?.text) share?.remove();  // showing it again is the same, and says so
      if (state?.text) form.prepend(h('p', { class: 'hint', text: `${state.text}.` }));
      if (hide) form.querySelector('.editor-foot .grow').before(hide);
    }).catch(() => {});
  }
  form.addEventListener('submit', e => { e.preventDefault(); save(); });
  form.addEventListener('keydown', e => { if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); save(); } });
  requestAnimationFrame(() => what.focus({ preventScroll: true }));
  return form;
}

/** Shared or taken back: it may have another id now. */
async function reshared() {
  openId = null;
  await load();
  context.refreshBadge();
}

/** Its history, from the workspace that has it; a Sealed one's stays there. */
function historyOf(l) {
  const where = ownerOf(l.gid);
  if (!where) return null;
  const node = historyButton({ kind: 'loop', item: localOf(l.gid), name: l.what, place: where, onchange: () => { load(); context.refreshBadge(); } });
  node.hidden = true;
  pageWorkspaces().then(p => { node.hidden = !p.list.some(w => w.name === where); }).catch(() => {});
  return node;
}

/** It's the user's now: nobody else is reminded of it. */
async function take(l, me) {
  if (!await attempt("Couldn't save", () => act(l, 'doing', { doing: 'one', person: me.id }))) return;
  openId = null;
  toast('It’s yours. Nobody else is reminded of it.');
  await load();
  context.refreshBadge();
}

/** reason: for notMine, what was wrong (Delta learns from it). */
async function setStatus(l, status, reason = null) {
  const before = l.status;
  if (!await attempt("Couldn't update it", () => act(l, 'status', reason ? { status, reason } : { status }))) return;
  if (l.doing === 'both' && (status === 'done' || status === 'open')) {
    // Everyone does it: this was the user's own part, and whether it's done now is the workspace's to say.
    openId = null;
    toast(status === 'done' ? `Your part is done: ${l.what}` : `Your part is open again: ${l.what}`);
    await load();
    context.refreshBadge();
    return;
  }
  l.status = status;
  l.resolvedAt = status === 'open' ? null : new Date().toISOString();
  openId = null;
  render();
  context.refreshBadge();
  if (status !== 'open') {
    toast(`${{ done: 'Done', notMine: 'Not for you, Delta will learn from it' }[status] ?? "Won't do"}: ${l.what}`, {
      action: 'Undo', onAction: async () => {
        if (await attempt("Couldn't undo", () => act(l, 'status', { status: before }))) { l.status = before; l.resolvedAt = null; render(); context.refreshBadge(); }
      },
    });
  }
}

/** Where a merged loop came from: each source, what it said there, its link, and Separate for one that's another task. */
function origins(l) {
  const link = o => !o.link ? null : o.link.startsWith('delta://notes/')
    ? h('a', { class: 'source-link', href: noteHref(o.link) }, icon('open', 16), ' Open')
    : h('a', { class: 'source-link', href: o.link, target: '_blank', rel: 'noopener noreferrer' }, icon('open', 16), ' Open');
  return h('div', { class: 'origins' }, h('span', { class: 'hint', text: `From ${l.origins.length} places, merged into one:` }),
    ...l.origins.map((o, i) => h('div', { class: 'origin' },
      h('span', { class: 'item-sub wrap', text: `${o.workspace && o.workspace !== l.workspace ? `In ${workspaceName(o.workspace)} · ` : ''}${SOURCES[o.source] ?? 'You noted'}${o.context ? ` · ${o.context}` : ''} · ${calendarDay(o.since.slice(0, 10))}` }),
      o.quote ? h('q', { text: o.quote }) : h('span', { class: 'hint', text: `“${o.what}”` }),
      h('div', { class: 'origin-actions' }, link(o),
        i > 0 ? button('Separate', { icon: 'undo', kind: 'ghost small', onclick: async () => {
          if (await attempt("Couldn't separate it", () => act(o, 'separate'))) { toast('Separated. Delta keeps them apart now.'); load(); }
        } }) : null))));
}

/** Reopening one Delta closed by itself tells it it was wrong (a real item); reopening your own is an undo. */
function reopen(l) {
  const closure = closures.find(c => c.gid === l.gid);
  return closure ? judge(closure, false) : setStatus(l, 'open');
}

function notForMe(l) {
  dialog({
    title: "What's wrong with it?",
    body: [h('div', { class: 'reasons' }, WRONG.map(w => h('button', {
      class: 'reason', type: 'button',
      onclick: async e => { closeDialog(e.currentTarget); await setStatus(l, 'notMine', w.reason); },
    }, icon(w.icon, 20), h('span', { class: 'reason-text' },
      h('strong', { text: w.label }),
      h('span', { class: 'hint', text: w.hint ?? (l.direction === 'mine' ? `${l.person} owes you this, not you them` : `You owe this, not ${l.person}`) })))))],
    actions: [{ label: 'Cancel', kind: 'ghost', onclick: close => close() }],
  });
}

// ---- reviewing what Delta closed by itself -----------------------------------------------------------

/** keep: "Right, not mine" (Delta learns the closure was right); otherwise reopen it (Delta learns it was real). */
async function judge(c, keep) {
  const body = keep ? { status: 'notMine', reason: 'confirm' } : { status: 'open', reason: 'reopened' };
  if (!await attempt("Couldn't update it", () => act(c, 'status', body))) return false;
  closures = closures.filter(x => x.gid !== c.gid);
  toast(keep ? 'Thanks. Delta will remember.' : `Reopened: ${c.what}`);
  await load();
  context.refreshBadge();
  return true;
}

/** Closes the ui.js dialog holding this element the way its own Close button does (removed, promise settled). */
function closeDialog(inside) {
  inside.closest('dialog')?.dispatchEvent(new Event('cancel'));
}

function openReview() {
  const list = h('div', { class: 'review-list' });
  const close = () => closeDialog(list);
  const fill = () => {
    if (closures.length === 0) { close(); return; }
    list.replaceChildren(...closures.map(c => h('div', { class: 'review-item' },
      h('span', { class: 'item-sub', text: `${c.direction === 'mine' ? 'You owe' : 'Waiting on'} ${c.person}${c.context ? ` · ${c.context}` : ''}` }),
      h('strong', { text: c.what }),
      h('span', { class: 'hint', text: `${REASON_TEXT[c.reason] ?? REASON_TEXT.other}${c.note ? `: ${c.note}` : ''}` }),
      h('div', { class: 'review-actions' },
        c.link ? h('a', { class: 'source-link', href: c.link, target: '_blank', rel: 'noopener noreferrer' }, icon('open', 16), ' Source') : null,
        h('span', { class: 'grow' }),
        button('Reopen', { icon: 'undo', kind: 'ghost', onclick: async () => { if (await judge(c, false)) fill(); } }),
        button('Right, not mine', { icon: 'check', kind: 'soft', onclick: async () => { if (await judge(c, true)) fill(); } })))));
  };
  fill();
  dialog({
    title: 'Closed by Delta',
    wide: true,
    body: [h('p', { class: 'secondary', text: 'Delta decided these aren’t yours. Tell it whether it was right; it learns either way.' }), list],
    actions: [{ label: 'Done', kind: 'primary', onclick: close => close() }],
  });
}

async function remove(l) {
  if (!await confirmDialog('Delete this to-do?', `"${l.what}" is deleted, and Delta won't make it again from the same ${SOURCES[l.source]?.toLowerCase() ?? 'note'}. To just close it, use Done or Won't do instead.`, { ok: 'Delete', danger: true })) return;
  if (await attempt("Couldn't delete it", () => act(l, 'delete'))) {
    all = all.filter(x => x.gid !== l.gid);
    openId = null;
    render();
    context.refreshBadge();
    toast('Deleted.');
  }
}

// ---- adding --------------------------------------------------------------------------------------------

async function addLoop() {
  await askSharing();
  const home = doersPlace();
  // Nobody else sees it unless the user picks who does it.
  const doing = home ? h('select', {}, h('option', { value: '', text: 'Only you see it' }), ...doingChoices(doersOf(home)).map(c => h('option', c))) : null;
  const what = autogrow(h('textarea', { rows: 2, placeholder: 'Send Sam the photos', maxLength: 400, required: true }));
  const who = h('input', { placeholder: 'Who? (optional)', maxLength: 80 });
  const direction = h('select', {}, h('option', { value: 'mine', text: 'I owe them' }), h('option', { value: 'theirs', text: 'They owe me' }));
  direction.value = tab === 'theirs' ? 'theirs' : 'mine';
  const due = h('input', { type: 'date' });
  const deadline = h('input', { type: 'date' });
  dialog({
    title: 'Track something',
    body: [h('div', { class: 'grid' }, field('What', what, { wide: true }), field('Who', who), field('Which way', direction), field('Due', due),
      field('Deadline', deadline), doing ? field('Who does it', doing, { hint: `Picking anyone puts it in ${workspaceTitle(home)}. ${whereIs(home, 'lists')}.` }) : null)],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: close => close() },
      {
        label: 'Add', kind: 'primary', onclick: async () => {
          if (!what.value.trim()) { what.focus(); return false; }
          const ok = await attempt("Couldn't add it", () => {
            const loop = { direction: direction.value, person: who.value.trim() || null, what: what.value.trim(), due: due.value || null, deadline: deadline.value || null };
            if (!doing?.value) return api('POST', '/loops', loop);
            const { doing: which, person } = doingOf(doing.value);
            return engineApi('POST', '/loops', { ...loop, doing: which, doer: person }, home);
          });
          if (!ok) return false;
          tab = direction.value;
          toast(doing?.value ? `Added to ${workspaceTitle(home)}. ${whereIs(home, 'lists')}.` : 'Added.');
          await load();
          context.refreshBadge();
        },
      },
    ],
  });
}
