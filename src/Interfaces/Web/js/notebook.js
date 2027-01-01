// Memory: what Delta remembers (past chats, each packaged), knows about you (facts) and the people you deal with, and what
// it has noticed you do (habits). How it should work for you (your rules, and what it does on a schedule) is drawn here too
// and shown in Settings › What Delta may do. What Delta learns on its own shows up as "Delta suggests" on Facts and Your
// rules, and is used only once it's kept. The desks (their briefs) are desks.js, and who a person is related to and how they
// communicate person.js.
// Memories are a list and an editor side by side on a wide screen, one after the other on a phone.
import { api, engineApi, whereIs, sharedWith, pageWorkspaces, workspacePicker, workspaceTitle, h, icon, button, toast, attempt, confirmDialog, dialog, field, autogrow, day, placeholder, SignedOut } from './ui.js';
import { workspaceName } from './loops.js';
import { cardsNode } from './chat.js';
import * as seal from './seal.js';
import { historyButton, openHistory } from './history.js';
import { mountDesks, loadDesks } from './desks.js';
import * as personParts from './person.js';
import { sharePerson, shareSeveral, theirPeople } from './person-sharing.js';
import { TIER_NAMES } from './tiers.js';

const TABS = [['chats', 'Past chats'], ['facts', 'Facts'], ['people', 'People'], ['habits', 'Habits']];

let els, tab = 'chats', topics = [], facts = [], house = null, selected = null, query = '', searchTimer = 0;

/** Everything here, made once, whichever page asks first: Memory, or Settings. */
function build() {
  if (els) return;
  const search = h('input', { type: 'search', placeholder: 'Search past chats', attrs: { 'aria-label': 'Search past chats' } });
  search.addEventListener('input', () => {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(() => { query = search.value.trim(); loadMemories(); }, 250);
  });
  const factInput = h('input', { placeholder: 'Something Delta should know about you', maxLength: 400, attrs: { 'aria-label': 'New fact' } });
  const factForm = h('form', { class: 'add-row' }, factInput, button('Add', { icon: 'add', kind: 'primary', type: 'submit' }));
  factForm.addEventListener('submit', async e => {
    e.preventDefault();
    const text = factInput.value.trim();
    if (!text) return;
    if (await attempt("Couldn't add it", () => api('POST', '/profile', { text }))) { factInput.value = ''; loadFacts(); }
  });

  els = {
    tabs: h('div', { class: 'tabs', attrs: { role: 'tablist' } }),
    list: h('div', { class: 'list memories' }),
    detail: h('div', { class: 'detail' }),
    facts: h('div', { class: 'list facts' }),
  };
  els.memories = h('div', { class: 'master-detail' },
    h('div', { class: 'master' }, h('label', { class: 'search block' }, icon('search', 18), search), els.list),
    els.detail);
  els.suggestedFacts = h('div', { class: 'suggested', hidden: true });
  els.autoKept = h('div', { class: 'suggested', hidden: true });
  els.about = h('div', { class: 'about', hidden: true },
    h('p', { class: 'hint', text: 'Facts Delta keeps in mind in every conversation. Pinned ones are always there; the rest come up when they matter.' }),
    els.suggestedFacts, els.autoKept, factForm, els.facts, els.house = h('section', { hidden: true }));

  // How I work: standing instructions Delta follows in every conversation (kept from its suggestions, or added here).
  const lessonInput = h('input', { placeholder: 'Something Delta should always (or never) do', maxLength: 300, attrs: { 'aria-label': 'New rule' } });
  const lessonForm = h('form', { class: 'add-row' }, lessonInput, button('Add', { icon: 'add', kind: 'primary', type: 'submit' }));
  lessonForm.addEventListener('submit', async e => {
    e.preventDefault();
    const text = lessonInput.value.trim();
    if (!text) return;
    if (await attempt("Couldn't add it", () => api('POST', '/lessons', { text }))) { lessonInput.value = ''; loadLearning(); }
  });
  els.suggestedLessons = h('div', { class: 'suggested', hidden: true });
  els.lessonList = h('div', { class: 'list facts' });
  els.tuning = h('div', { class: 'suggested tuning', hidden: true });
  els.routines = h('div', { class: 'suggested tuning', hidden: true });
  els.how = h('div', { class: 'about' },
    h('p', { class: 'hint', text: 'Rules Delta follows in every conversation, from what you’ve told it or corrected. You can also say “from now on…” in Chat.' }),
    els.suggestedLessons, lessonForm, els.lessonList);
  els.desks = mountDesks(n => { deskChanges = n; renderTabs(); });
  els.inSettings = h('p', { class: 'hint', hidden: true });
  els.peopleList = h('div', { class: 'person-chips' });
  els.person = h('div', { class: 'person-profile' });
  els.matches = h('div', { class: 'suggested', hidden: true });
  els.theirPeople = h('div', { class: 'their-people' });
  els.sharePeople = h('div', { class: 'people-share', hidden: true }, button('Share from your contacts', { icon: 'people', kind: 'ghost', onclick: () => shareSeveral(loadPeople) }));
  els.people = h('div', { class: 'about', hidden: true },
    h('p', { class: 'hint', text: 'What Delta has learned about the people you deal with, from your texts and email, in every space. It uses this when you talk to them, when you plan something with them, and for birthdays. Facts it notices wait for your OK.' }),
    els.sharePeople, els.matches, els.peopleList, els.person, els.theirPeople);
  els.patternList = h('div', { class: 'list facts' });
  els.routinePicker = workspacePicker(() => loadRoutines());
  els.patterns = h('div', { class: 'about', hidden: true }, workspacePicker(() => loadPatterns()),
    h('p', { class: 'hint', text: 'What Delta has noticed you do regularly, from the last six months. It uses these to spot what’s late, unusual or about to miss a deadline. Hide any you don’t want mentioned; Delta still uses them as a baseline.' }),
    els.patternList);
}

export function mount(section) {
  build();
  section.append(h('header', { class: 'page-head' }, h('h1', { text: 'Memory' })), h('div', { class: 'toolbar' }, els.tabs), els.inSettings,
    els.memories, els.about, els.people, els.patterns);
  renderTabs();
}

/** Your rules, for Settings › What Delta may do. */
/** What Delta tunes about itself (Settings, Advanced, What it learned). */
export function tuned() {
  build();
  loadLearning();
  return els.tuning;
}

export function rules() {
  build();
  loadLearning();
  return els.how;
}

/** What Delta does for you on a schedule, for the same page's Routines. */
export function scheduled() {
  build();
  loadRoutines();
  return els.routines;
}

/** The desks, for Settings › Advanced. */
export function desks() {
  build();
  loadDesks();
  return els.desks;
}

export function show([which] = []) {
  if (TABS.some(([key]) => key === which)) { tab = which; renderTabs(); }
  loadMemories();
  loadFacts();
  loadPatterns();
  loadLearning();
  loadDesks();
  loadPeople();
}

function renderTabs() {
  const suggested = waitingAll().filter(s => !howIWork(s)).length, forRules = waitingAll().length - suggested;
  els.tabs.replaceChildren(...TABS.map(([key, label]) => {
    const n = key === 'facts' ? suggested : key === 'people' ? peoplePending : 0;
    return h('button', {
      class: 'tab', type: 'button', attrs: { role: 'tab', 'aria-selected': String(tab === key), 'aria-label': n ? `${label}, ${n} suggested` : label },
      onclick: () => { tab = key; renderTabs(); },
    }, label, n ? h('span', { class: 'count', text: String(n) }) : null);
  }));
  // What's kept in Settings and waits for an answer is said here too: nothing Delta suggests is out of sight.
  els.inSettings.hidden = !forRules && !deskChanges;
  els.inSettings.replaceChildren(...[forRules ? h('a', { href: '#settings/permissions/rules', text: forRules === 1 ? 'Delta suggests a rule' : `Delta suggests ${forRules} rules` }) : null,
    forRules && deskChanges ? ' · ' : null,
    deskChanges ? h('a', { href: '#settings/desks', text: deskChanges === 1 ? 'A desk has a new brief to look at' : `${deskChanges} desks have a new brief to look at` }) : null].filter(Boolean));
  els.memories.hidden = tab !== 'chats';
  els.about.hidden = tab !== 'facts';
  els.patterns.hidden = tab !== 'habits';
  els.people.hidden = tab !== 'people';
}

// ---- learning: what Delta suggests keeping, and How I work ---------------------------------------------------

let suggestions = [], elsewhere = [], lessons = [], lastRun = null, tuning = null, autoKept = [], deskChanges = 0;

const KIND = { person: 'Someone in your life', preference: 'A preference', default: 'How you usually want it', fact: 'A fact about you', lesson: 'A rule', tuning: 'A change to how Delta works · measured', routine: 'A routine Delta would run for you', detail: 'Your details', autonomyUpgrade: 'How far Delta may go by itself' };
const howIWork = s => s.kind === 'lesson' || s.kind === 'tuning' || s.kind === 'routine' || s.kind === 'autonomyUpgrade';
// Everything waiting: Delta's own, and what each workspace's own reflection proposes (its text from an Open one; a Sealed
// one's is in its card, opened on this device).
const waitingAll = () => [...suggestions, ...elsewhere];

async function loadLearning() {
  try {
    const [s, l, t] = await Promise.all([api('GET', '/suggestions'), api('GET', '/lessons'), api('GET', '/tuning').catch(() => null)]);
    suggestions = s.pending;
    elsewhere = s.elsewhere ?? [];
    lastRun = s.lastRun;
    autoKept = s.autoKept ?? [];
    openElsewhere();
    lessons = l;
    tuning = t;
    renderSuggested();
    renderAutoKept();
    renderLessons();
    renderTuning();
    loadRoutines();
    renderTabs();
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.lessonList, `Couldn't load: ${e.message}`, 'bad');
  }
}

function renderSuggested(editing = null) {
  for (const [box, isLesson] of [[els.suggestedFacts, false], [els.suggestedLessons, true]]) {
    const list = waitingAll().filter(s => howIWork(s) === isLesson);
    box.hidden = list.length === 0;
    if (list.length === 0) { box.replaceChildren(); continue; }
    box.replaceChildren(
      h('div', { class: 'suggested-head' },
        h('h2', { text: 'Delta suggests' }),
        h('span', { class: 'hint', text: `From what Delta saw lately${lastRun ? ` (it last looked ${day(lastRun.time)})` : ''}. Nothing is used until you keep it.` })),
      ...list.map(s => s.gid ? workspaceSuggestionCard(s, s.gid === editing) : suggestionCard(s, s.id === editing)));
  }
}

/** What Delta was sure enough of to keep by itself this week (only from what you said or did), each with Undo. */
function renderAutoKept() {
  els.autoKept.hidden = autoKept.length === 0;
  els.autoKept.replaceChildren(
    h('div', { class: 'suggested-head' },
      h('h2', { text: 'Kept this week' }),
      h('span', { class: 'hint', text: 'You said or did these plainly enough that Delta kept them without asking. Undo one, and it won’t come back.' })),
    ...autoKept.map(s => h('article', { class: 'review-item kept-item' },
      h('div', { class: 'item-main' },
        h('span', { class: 'item-title normal lines', text: s.text }),
        h('span', { class: 'item-sub', text: [day(s.created), s.why].filter(Boolean).join(' · ') })),
      button('Undo', { icon: 'undo', kind: 'ghost small', onclick: async () => {
        if (!await attempt("Couldn't undo it", () => api('POST', `/suggestions/${s.id}/undo`))) { loadLearning(); return; }
        autoKept = autoKept.filter(x => x.id !== s.id);
        toast('Undone. Delta won’t suggest that again.');
        renderAutoKept();
        loadFacts();
      } }))));
}

/** A Sealed workspace's suggestions say what they are once this device opens their cards. */
async function openElsewhere() {
  const sealedOnes = elsewhere.filter(s => s.card && s.text == null);
  if (sealedOnes.length === 0) return;
  await Promise.all(sealedOnes.map(async s => {
    const c = await seal.openRef(s.card);
    if (c.error || !c.title) { s.unopened = c.error ?? 'It couldn’t be opened here.'; return; }
    s.text = c.title;
    s.why = c.fields?.find(f => f.label === 'Detail')?.value ?? '';
    s.value = c.fields?.find(f => f.label === 'Value')?.value;  // a question about one of your details: the answer it proposes
  }));
  renderSuggested();
}

/**
 * One workspace's suggestion: kept there (its agent uses it), kept everywhere (also in Delta's own How I work or About you,
 * which each workspace receives as its settings allow), changed first, or turned down. A Sealed one's text is shown and sent
 * only from this device, and only when the user shares it.
 */
function workspaceSuggestionCard(s, editing) {
  const where = workspaceName(s.workspace);
  const done = (message, reload) => {
    elsewhere = elsewhere.filter(x => x.gid !== s.gid);
    toast(message);
    renderSuggested();
    renderTabs();
    if (reload) { if (howIWork(s)) loadLearning(); else loadFacts(); }
  };
  const keep = async text => {
    if (await attempt("Couldn't save that", () => api('POST', `/items/${encodeURIComponent(s.gid)}/keep`, text ? { text } : null))) done(`Kept in ${where}.`, false);
  };
  const share = async text => {
    if (await attempt("Couldn't save that", () => api('POST', '/suggestions/share', { gid: s.gid, text })))
      done(s.kind === 'lesson' ? 'Kept in Your rules, for every space.' : 'Kept in Facts, for every space.', true);
  };
  const turnDown = async () => {
    if (await attempt("Couldn't save that", () => api('POST', `/items/${encodeURIComponent(s.gid)}/turn-down`))) done(`Got it. ${where} won’t suggest that again.`, false);
  };
  // A question about one of your details is kept in who you are (About you), never in the workspace alone.
  if (s.kind === 'detail') return workspaceDetailCard(s, editing, share, turnDown);
  if (editing && s.text) {
    const text = autogrow(h('textarea', { rows: 2, value: s.text, maxLength: 400, attrs: { 'aria-label': 'In your words' } }));
    const form = h('form', { class: 'review-item' }, text,
      h('div', { class: 'review-actions' },
        button(`Keep in ${where}`, { icon: 'check', kind: 'primary small', type: 'submit' }),
        button('Keep everywhere', { kind: 'ghost small', onclick: () => { if (text.value.trim()) share(text.value.trim()); } }),
        button('Cancel', { kind: 'ghost small', onclick: () => renderSuggested() })));
    form.addEventListener('submit', e => { e.preventDefault(); if (text.value.trim()) keep(text.value.trim()); });
    text.addEventListener('keydown', e => { if (e.key === 'Escape') renderSuggested(); });
    requestAnimationFrame(() => text.focus());
    return form;
  }
  const label = `${KIND[s.kind] ?? 'A fact about you'} · ${where}${s.guess ? ' · a guess' : ''}`;
  return h('article', { class: 'review-item' },
    h('span', { class: 'chip', text: label }),
    h('span', { class: 'item-title normal lines', text: s.text ?? (s.unopened ? `Something ${where} learned (${s.unopened})` : `Something ${where} learned…`) }),
    s.why ? h('span', { class: 'item-sub', text: s.why }) : null,
    h('div', { class: 'review-actions' },
      s.text ? button(`Keep in ${where}`, { icon: 'check', kind: 'primary small', onclick: () => keep() }) : null,
      s.text ? button('Keep everywhere', { kind: 'ghost small', onclick: () => share(s.text) }) : null,
      s.text ? button('Change it', { icon: 'edit', kind: 'ghost small', onclick: () => renderSuggested(s.gid) }) : null,
      button('Not right', { icon: 'close', kind: 'ghost small', onclick: () => turnDown() })));
}

/** A Sealed workspace's question about one of your details, opened on this device: yes, changed first, or no. */
function workspaceDetailCard(s, editing, share, turnDown) {
  const where = workspaceName(s.workspace);
  if (editing && s.value) {
    const text = h('input', { value: s.value, attrs: { maxlength: 400, 'aria-label': 'As it should be' } });
    const form = h('form', { class: 'review-item' }, text,
      h('div', { class: 'review-actions' },
        button('Keep it like this', { icon: 'check', kind: 'primary small', type: 'submit' }),
        button('Cancel', { kind: 'ghost small', onclick: () => renderSuggested() })));
    form.addEventListener('submit', e => { e.preventDefault(); if (text.value.trim()) share(text.value.trim()); });
    text.addEventListener('keydown', e => { if (e.key === 'Escape') renderSuggested(); });
    requestAnimationFrame(() => text.focus());
    return form;
  }
  return h('article', { class: 'review-item' },
    h('span', { class: 'chip', text: `${KIND.detail} · ${where}${s.guess ? ' · a guess' : ''}` }),
    h('span', { class: 'item-title normal lines', text: s.text ?? (s.unopened ? `Something ${where} learned (${s.unopened})` : `Something ${where} learned…`) }),
    s.why ? h('span', { class: 'item-sub', text: s.why }) : null,
    h('div', { class: 'review-actions' },
      s.value ? button('Yes', { icon: 'check', kind: 'primary small', onclick: () => share(s.value) }) : null,
      s.value ? button('Change it', { icon: 'edit', kind: 'ghost small', onclick: () => renderSuggested(s.gid) }) : null,
      button('No', { icon: 'close', kind: 'ghost small', onclick: () => turnDown() })));
}

function suggestionCard(s, editing) {
  const answer = async (keep, text) => {
    const body = { answer: keep ? 'keep' : 'turnDown', text };
    if (!await attempt("Couldn't save that", () => api('POST', `/suggestions/${s.id}`, body))) return;
    suggestions = suggestions.filter(x => x.id !== s.id);
    toast(keep ? (s.kind === 'autonomyUpgrade' ? 'Changed. You can change it back in Settings, What Delta may do.' : s.kind === 'tuning' ? 'Changed. You can undo it in Settings, Advanced, What it learned.' : s.kind === 'routine' ? 'Done: Delta will do it from now on.'
      : s.kind === 'lesson' ? 'Kept in Your rules.' : s.kind === 'detail' ? 'Kept in About you.' : 'Kept in Facts.') : 'Got it. Delta won’t suggest that again.');
    renderSuggested();
    renderTabs();
    if (keep) { if (howIWork(s)) loadLearning(); else loadFacts(); }
  };
  if (editing) {
    const text = autogrow(h('textarea', { rows: 2, value: s.text, maxLength: s.kind === 'tuning' ? 1500 : 400, attrs: { 'aria-label': 'In your words' } }));
    const form = h('form', { class: 'review-item' }, text,
      h('div', { class: 'review-actions' },
        button('Keep it like this', { icon: 'check', kind: 'primary small', type: 'submit' }),
        button('Cancel', { kind: 'ghost small', onclick: () => renderSuggested() })));
    form.addEventListener('submit', e => { e.preventDefault(); if (text.value.trim()) answer(true, text.value.trim()); });
    text.addEventListener('keydown', e => {
      if (e.key === 'Escape') renderSuggested();
      if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); form.requestSubmit(); }
    });
    requestAnimationFrame(() => text.focus());
    return form;
  }
  // It did one kind of thing well a few times in a row, and asks to do it with less asking.
  if (s.kind === 'autonomyUpgrade') {
    const u = s.upgrade;
    return h('article', { class: 'review-item' },
      h('span', { class: 'chip', text: KIND.autonomyUpgrade }),
      h('span', { class: 'item-title normal lines', text: u?.title || s.text }),
      u ? h('div', { class: 'tier-step' }, h('span', { text: TIER_NAMES[u.fromTier] ?? u.fromTier }), icon('chevron', 16), h('strong', { text: TIER_NAMES[u.toTier] ?? u.toTier })) : null,
      s.why ? h('span', { class: 'item-sub', text: s.why }) : null,
      h('div', { class: 'review-actions' },
        button('Let it', { icon: 'check', kind: 'primary small', onclick: () => answer(true) }),
        button('Leave it as it is', { icon: 'close', kind: 'ghost small', onclick: () => answer(false) })));
  }
  return h('article', { class: 'review-item' },
    h('span', { class: 'chip', text: `${KIND[s.kind] ?? 'A fact about you'}${s.confidence === 'medium' ? ' · a guess' : ''}` }),
    h('span', { class: 'item-title normal lines', text: s.text }),
    s.why ? h('span', { class: 'item-sub', text: s.why }) : null,
    h('div', { class: 'review-actions' },
      button(s.kind === 'tuning' ? 'Switch' : 'Keep', { icon: 'check', kind: 'primary small', onclick: () => answer(true) }),
      // A number or a time is kept as measured; only rules can be reworded.
      // A detail is changed where its kind can be edited (an address in its parts): About you.
      s.kind === 'detail' ? button('Change it', { icon: 'edit', kind: 'ghost small', onclick: () => { location.hash = '#settings/you'; } })
      : (s.kind !== 'tuning' && s.kind !== 'routine') || s.setting === 'ExtractionGuidance'
        ? button('Change it', { icon: 'edit', kind: 'ghost small', onclick: () => renderSuggested(s.id) }) : null,
      button(s.kind === 'tuning' ? 'Keep it as it is' : s.kind === 'routine' ? 'No thanks' : 'Not right', { icon: 'close', kind: 'ghost small', onclick: () => answer(false) })));
}

// ---- Delta's own settings: what it may tune, what it changed, and what it measured ---------------------------

/**
 * Habits and routines are each process's: the chosen workspace's (from its activity), and Delta's own (what it does in chat,
 * such as alarms). Each row keeps where it's from (null: the workspace; 'delta': Delta's own).
 */
async function habits(path) {
  const [theirs, own] = await Promise.all([
    engineApi('GET', path).catch(e => { if (e instanceof SignedOut) throw e; return null; }),
    api('GET', `/delta${path}`).catch(e => { if (e instanceof SignedOut) throw e; return null; }),
  ]);
  if (!theirs && !own) throw new Error("Couldn't reach them.");
  return [...(own ?? []).map(x => ({ ...x, where: 'delta' })), ...(theirs ?? []).map(x => ({ ...x, where: null }))];
}

/** The workspace's own page, or Delta's own (/delta) for one of Delta's. */
const habitApi = (x, method, path, body) => x.where === 'delta' ? api(method, `/delta${path}`, body) : engineApi(method, path, body);

// Routines Delta runs for you (kept from a habit it noticed): when, what, and Remove.
async function loadRoutines() {
  let routines;
  try {
    routines = await habits('/routines');
  } catch {
    els.routines.hidden = true;
    return;
  }
  els.routines.hidden = routines.length === 0;
  els.routines.replaceChildren(
    h('div', { class: 'suggested-head' }, h('h2', { text: 'On a schedule' }),
      h('span', { class: 'hint', text: 'Things Delta does for you on a schedule: alarms go on your phone the evening before; home commands run at their time.' }),
      els.routinePicker),
    ...routines.map(r => h('div', { class: 'item fact' }, h('div', { class: 'item-row' },
      h('div', { class: 'item-main' }, h('span', { class: 'item-title normal', text: r.text }),
        h('span', { class: 'item-sub', text: `${r.where === 'delta' ? 'Delta’s · ' : ''}Since ${day(r.created)}` })),
      button('Remove', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: async () => {
        if (!await confirmDialog('Stop this routine?', `${r.text}. Delta stops doing it.`, { ok: 'Stop', danger: true })) return;
        if (await attempt("Couldn't remove it", () => habitApi(r, 'DELETE', `/routines/${r.id}`))) loadRoutines();
      } })))));
}

function renderTuning() {
  if (!tuning) { els.tuning.hidden = true; return; }
  els.tuning.hidden = false;
  // What it tried for a setting is with that setting; the rest (a desk's brief, something no longer tuned) below.
  const own = new Set(tuning.settings.map(s => s.key));
  const tried = t => h('p', { class: 'item-sub', text: `${day(t.at)} · ${own.has(t.key) ? '' : `${t.name ?? DESK(t.key) ?? t.key}: `}${OUTCOME[t.outcome] ?? t.outcome}. ${t.detail}` });
  const rows = tuning.settings.map(s => h('div', { class: 'item fact' },
    h('div', { class: 'item-row' },
      h('div', { class: 'item-main' },
        h('span', { class: 'item-title normal lines', text: `${s.name}: ${s.shown}` }),
        h('span', { class: 'item-sub', text: s.last
          ? `${s.last.action === 'undo' ? 'Undone by you' : s.last.by === 'delta' ? 'Changed by Delta' : 'You switched it'} · ${day(s.last.at)}` +
            ` · was ${s.last.was}${s.last.why && s.last.action !== 'undo' ? ` · ${s.last.why}` : ''}`
          : 'As it started' })),
      s.canUndo ? button('Undo', { icon: 'undo', kind: 'ghost small', onclick: async () => {
        if (!await confirmDialog('Undo this change?', `${s.name} goes back to ${s.last.was}. Delta won’t make this change again for a while.`, { ok: 'Undo' })) return;
        if (await attempt("Couldn't undo it", () => api('POST', `/tuning/${encodeURIComponent(s.key)}/undo`))) { toast('Undone.'); loadLearning(); }
      } }) : null),
    tuning.trials.some(t => t.key === s.key) ? h('details', { class: 'trials in-item' }, h('summary', { text: 'What Delta tried' }),
      ...tuning.trials.filter(t => t.key === s.key).slice(0, 5).map(tried)) : null));
  const trials = tuning.trials.filter(t => !own.has(t.key)).slice(0, 8);
  els.tuning.replaceChildren(...[
    h('div', { class: 'suggested-head' },
      h('div', { class: 'person-part-head' }, h('h2', { text: 'Delta’s own settings' }), button('Run tuning now', { icon: 'refresh', kind: 'ghost small', onclick: runTuning })),
      h('span', { class: 'hint', text: 'What Delta tunes about itself from what you do. It changes when it sends nudges and briefs by itself (and says so in the brief); anything else it measures first and asks you.' })),
    ...rows,
    trials.length ? h('details', { class: 'trials' },
      h('summary', { text: 'What else Delta looked at' }), ...trials.map(tried)) : null,
    tuning.lastRun ? h('p', { class: 'hint', text: `Delta last went over these ${day(tuning.lastRun.at)}.` }) : null].filter(Boolean));
}

const DESK = key => key.startsWith('specialist:') ? `The ${key.slice('specialist:'.length)} desk’s brief` : null;

async function runTuning() {
  let report = [];
  if (!await attempt("Couldn't run it", async () => { report = await api('POST', '/tuning/run'); })) return;
  loadLearning();
  loadDesks();
  dialog({ title: 'What Delta looked at', body: [h('ul', { class: 'plain-list' }, ...report.map(text => h('li', { text })))], actions: [{ label: 'OK', kind: 'primary', onclick: () => true }] });
}

// ---- people: what Delta learned about the people you deal with ------------------------------------------------

// The forms of the person shown (person.js, and the new fact) stay while the rest is drawn again: what's being typed isn't lost.
let people = [], peoplePending = 0, person = null, parts = null;
let personIn = null;  // the workspace the person shown is read in, once it's settled: it stays there till another is chosen

async function loadPeople() {
  try {
    const r = await api('GET', '/people');
    people = r.people;
    peoplePending = r.pending.length + (r.matches ?? 0) + (r.relations ?? 0);
    loadMatches(r.matches ?? 0);
    els.sharePeople.hidden = !r.sharing;
    els.theirPeople.replaceChildren(...theirPeople(r.theirs));
    renderPeople();
    renderTabs();
    if (person) loadPerson(person);
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.peopleList, `Couldn't load: ${e.message}`, 'bad');
  }
}

function renderPeople() {
  if (people.length === 0) {
    placeholder(els.peopleList, 'Nothing yet. Each night Delta reads the day’s texts and email and notes what’s worth remembering about the people in them.');
    return;
  }
  if (!person || !people.some(p => p.person === person)) { person = people[0].person; personIn = null; loadPerson(person); }
  els.peopleList.replaceChildren(...people.map(p => h('button', {
    class: `chip-button${p.person === person ? ' on' : ''}`, type: 'button',
    onclick: () => { if (person !== p.person) personIn = null; person = p.person; renderPeople(); loadPerson(p.person); },
  }, p.person, p.workspaces ? h('span', { class: 'count', text: ` · ${p.workspaces.map(workspaceName).join(', ')}` }) : null,
    p.pending ? h('span', { class: 'count', text: ` · ${p.pending} new` }) : null)));
}

// The same name in two workspaces, with no address or number in common: Delta never joins them on a name alone.
async function loadMatches(count) {
  if (!count) { els.matches.hidden = true; return; }
  let matches;
  try { matches = await api('GET', '/people/matches'); } catch { return; }
  const decide = async (m, same) => {
    if (await attempt("Couldn't save that", () => api('POST', '/people/matches', { a: m.a, b: m.b, same }))) loadPeople();
  };
  els.matches.hidden = matches.length === 0;
  els.matches.replaceChildren(
    h('div', { class: 'suggested-head' }, h('h2', { text: 'The same person?' }),
      h('span', { class: 'hint', text: 'The same name in two spaces, and nothing else in common. Joined, what each knows makes one profile.' })),
    ...matches.map(m => h('article', { class: 'review-item' },
      h('span', { class: 'item-title normal', text: `${m.nameA} (${workspaceName(m.workspaceA)}) and ${m.nameB} (${workspaceName(m.workspaceB)})` }),
      h('div', { class: 'review-actions' },
        button('Same person', { icon: 'check', kind: 'primary small', onclick: () => decide(m, true) }),
        button('Two people', { icon: 'close', kind: 'ghost small', onclick: () => decide(m, false) })))));
}

/**
 * Someone's profile, read in the workspace that knows them: Delta's own engine's, else one of theirs that serves its pages (an
 * Open one), the first with something waiting for an answer unless another is chosen. What the other workspaces know comes
 * from Delta. Known only to Sealed ones: only that.
 */
async function loadPerson(name) {
  const entry = people.find(x => x.person === name);
  const places = await pageWorkspaces().catch(() => null);
  const choices = entry?.workspaces?.filter(w => places?.list.some(x => x.name === w)) ?? [];
  const where = choices.includes(personIn) ? personIn : choices[0] ?? null;
  const enc = encodeURIComponent;
  let p;
  try {
    p = where ? await engineApi('GET', `/people/${enc(name)}`, undefined, where)
      : { person: name, relation: null, pending: [], facts: [], now: [], needs: [], howYouWork: [], between: [], elsewhere: null };
    p.elsewhere ??= await api('GET', `/people/${enc(name)}/elsewhere${where ? `?except=${enc(where)}` : ''}`);
  } catch (e) {
    if (e instanceof SignedOut || person !== name) return;
    // Theirs is on the page already: it stays, with what's being typed in it.
    if (parts?.of === `${where}/${name}`) { toast(`Couldn’t load: ${e.message}`); return; }
    parts = null;
    placeholder(els.person, `Couldn't load: ${e.message}`, 'bad');
    return;
  }
  if (person !== name || (personIn && personIn !== where && choices.includes(personIn))) return;  // someone else, or another workspace, was chosen since
  personIn = where;
  const answer = async (id, keep) => {
    if (await attempt("Couldn't save that", () => engineApi('POST', `/people/notes/${id}`, { answer: keep ? 'keep' : 'turnDown' }, where))) loadPeople();
  };
  const forget = async n => {
    if (!await confirmDialog('Forget this?', `Delta stops knowing "${n.text}".`, { ok: 'Forget', danger: true })) return;
    if (await attempt("Couldn't delete it", () => engineApi('DELETE', `/people/notes/${n.id}`, undefined, where))) loadPeople();
  };
  if (parts?.of !== `${where}/${p.person}`) {
    const input = h('input', { placeholder: `Something to remember about ${p.person.split(' ')[0]}`, maxLength: 200, attrs: { 'aria-label': 'New fact' } });
    const form = h('form', { class: 'add-row' }, input, button('Add', { icon: 'add', kind: 'primary', type: 'submit' }));
    form.addEventListener('submit', async e => {
      e.preventDefault();
      const text = input.value.trim();
      if (text && await attempt("Couldn't add it", () => engineApi('POST', `/people/${encodeURIComponent(p.person)}/facts`, { text }, where))) { input.value = ''; loadPeople(); }
    });
    // Only a workspace whose pages open here has them to give (an older one doesn't say).
    parts = { of: `${where}/${p.person}`, form, relations: where && p.relations ? personParts.relations(p.person, where, loadPeople, people.map(x => x.person)) : null,
      style: where && p.style ? personParts.style(p.person, where) : null };
  }
  const { form } = parts;
  parts.relations?.draw(p.relations);
  parts.style?.draw(p.style);
  const row = n => h('div', { class: 'item fact' }, h('div', { class: 'item-row' },
    h('div', { class: 'item-main' }, h('span', { class: 'item-title normal', text: n.text }),
      n.why || n.ask || n.until ? h('span', { class: 'item-sub wrap', text: [
        n.happens && new Date(`${n.happens}T23:59:59`) >= new Date() ? `Coming up ${day(`${n.happens}T12:00:00`)}` : '',
        n.ask ? (n.happens && new Date(`${n.happens}T23:59:59`) >= new Date() ? `Worth asking after: ${n.ask}` : `Worth asking: ${n.ask}`) : '',
        n.until ? `until ${day(`${n.until}T12:00:00`)}` : '', n.why].filter(Boolean).join(' · ') }) : null),
    where ? button('History', { icon: 'history', iconOnly: true, kind: 'ghost', onclick: () => openHistory({ kind: 'personNote', item: n.id, place: where, onchange: loadPeople }) }) : null,
    button('Forget', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: () => forget(n) })));
  const section = (title, items) => items.length ? [h('h2', { class: 'section-title', text: title }), ...items] : [];
  const typing = els.person.contains(document.activeElement) ? document.activeElement : null;
  els.person.replaceChildren(...[
    h('h2', { class: 'person-name', text: p.person + (p.relation ? ` · your ${p.relation.replace('_', ' ')}` : '') }),
    entry?.gid ? h('div', { class: 'review-actions' }, entry.seen ? h('span', { class: 'hint', text: entry.seen }) : null,
      button(entry.seen ? 'Change who sees them' : 'Share', { icon: 'people', kind: 'ghost small', onclick: () => sharePerson(entry.gid, loadPeople) })) : null,
    choices.length > 1 ? h('div', { class: 'chips', attrs: { role: 'group', 'aria-label': 'What each space knows' } }, ...choices.map(w => h('button', {
      class: `chip-button${w === where ? ' on' : ''}`, type: 'button', text: workspaceTitle(w), attrs: { 'aria-pressed': String(w === where) },
      onclick: () => { personIn = w; loadPerson(name); },
    }))) : null,
    p.pending.length ? h('div', { class: 'suggested' },
      h('div', { class: 'suggested-head' }, h('h2', { text: 'Delta noticed' }), h('span', { class: 'hint', text: 'From their messages. Nothing is used until you keep it.' })),
      ...p.pending.map(n => h('article', { class: 'review-item' },
        h('span', { class: 'chip', text: n.topic }), h('span', { class: 'item-title normal', text: n.text }), n.why ? h('span', { class: 'item-sub', text: n.why }) : null,
        h('div', { class: 'review-actions' },
          button('Keep', { icon: 'check', kind: 'primary small', onclick: () => answer(n.id, true) }),
          button('Not right', { icon: 'close', kind: 'ghost small', onclick: () => answer(n.id, false) }))))) : null,
    h('h2', { class: 'section-title', text: where && entry?.workspaces ? `Known in ${workspaceTitle(where)}` : 'Known' }), where ? form : null,
    p.facts.length ? h('div', { class: 'list facts' }, ...p.facts.map(row)) : h('p', { class: 'empty', text: 'Nothing kept yet.' }),
    ...section('Going on lately', p.now.length ? [h('div', { class: 'list facts' }, ...p.now.map(row))] : []),
    parts.relations?.el, parts.style?.el,
    ...section('Usually needs from you', (p.needs ?? []).length ? [h('div', { class: 'list facts' }, ...p.needs.map(n =>
      h('div', { class: 'item fact' }, h('div', { class: 'item-row' },
        h('div', { class: 'item-main' }, h('span', { class: 'item-title normal', text: n.text })),
        button('Not right', { icon: 'close', iconOnly: true, kind: 'ghost', onclick: async () => {
          if (await confirmDialog('Not right?', `Delta stops thinking ${p.person.split(' ')[0]} usually needs ${n.need}.`, { ok: 'Not right', danger: true })
            && await attempt("Couldn't remove it", () => engineApi('DELETE', `/people/needs/${n.id}`, undefined, where))) loadPeople();
        } })))))] : []),
    ...(p.elsewhere ?? []).flatMap(w => section(`In ${workspaceName(w.workspace)}`, [
      w.known.length || w.goingOn.length ? h('ul', { class: 'plain-list' }, ...w.known.map(t => h('li', { text: t })), ...w.goingOn.map(t => h('li', { text: `Lately: ${t}` }))) : null,
      // A Sealed workspace's: what it keeps about them, opened on this browser if it's approved.
      w.card ? cardsNode([{ kind: 'sealed', data: { id: w.card, ref: w.card } }]) : null,
      h('p', { class: 'hint', text: [
        w.sealed && w.facts + w.now ? `${w.facts + w.now} note(s), on your devices only` : '',
        w.emails ? `${w.emails} email(s) from them in 90 days, the last ${day(w.lastEmail)}` : ''].filter(Boolean).join(' · ') || null }),
    ].filter(Boolean))),
    ...section('How you two are in touch', p.howYouWork.length ? [h('ul', { class: 'plain-list' }, ...p.howYouWork.map(t => h('li', { text: t })))] : []),
    ...section('Open between you', p.between.length ? [h('ul', { class: 'plain-list' }, ...p.between.map(t => h('li', { text: t })))] : [])].filter(Boolean));
  if (typing?.isConnected) typing.focus();
}

const OUTCOME = { offered: 'offered to you', applied: 'changed', notBetter: 'not better, kept as it is', notOffered: 'already answered' };

function renderLessons(editing = null) {
  if (lessons.length === 0) { placeholder(els.lessonList, 'Nothing yet. Add a rule above, or tell Delta “from now on…” in Chat.'); return; }
  els.lessonList.replaceChildren(...[...lessons].reverse().map(l => {
    if (l.id === editing) {
      const text = autogrow(h('textarea', { rows: 2, value: l.text, maxLength: 300, attrs: { 'aria-label': 'Rule' } }));
      const form = h('form', { class: 'item fact editing' }, text,
        h('div', { class: 'editor-foot' }, historyButton({ kind: 'lesson', item: l.id, onchange: loadLearning }), h('span', { class: 'grow' }),
          button('Cancel', { kind: 'ghost', onclick: () => renderLessons() }),
          button('Save', { kind: 'primary', type: 'submit' })));
      form.addEventListener('submit', async e => {
        e.preventDefault();
        if (!text.value.trim()) return;
        if (await attempt("Couldn't save", () => api('PUT', `/lessons/${l.id}`, { text: text.value.trim() }))) { l.text = text.value.trim(); renderLessons(); }
      });
      text.addEventListener('keydown', e => {
        if (e.key === 'Escape') renderLessons();
        if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); form.requestSubmit(); }
      });
      requestAnimationFrame(() => text.focus());
      return form;
    }
    return h('div', { class: 'item fact' },
      h('div', { class: 'item-row' },
        h('button', { class: 'item-main', type: 'button', onclick: () => renderLessons(l.id), attrs: { title: 'Change it' } },
          h('span', { class: 'item-title normal', text: l.text }),
          h('span', { class: 'item-sub', text: `${l.suggestionId != null || l.sharedFrom != null ? 'You kept this from Delta' : 'You added this'} · ${day(l.created)}` })),
        button('Change it', { icon: 'edit', iconOnly: true, kind: 'ghost', onclick: () => renderLessons(l.id) }),
        button('Delete', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: async () => {
          if (!await confirmDialog('Delete this rule?', `Delta stops following "${l.text}".`, { ok: 'Delete', danger: true })) return;
          if (await attempt("Couldn't delete it", () => api('DELETE', `/lessons/${l.id}`))) { lessons = lessons.filter(x => x.id !== l.id); renderLessons(); }
        } })));
  }));
}

// ---- patterns ----------------------------------------------------------------------------------------------

let patterns = [];

async function loadPatterns() {
  try {
    patterns = await habits('/patterns');
    renderPatterns();
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.patternList, `Couldn't load: ${e.message}`, 'bad');
  }
}

function renderPatterns() {
  if (patterns.length === 0) { placeholder(els.patternList, 'Nothing yet. Habits show up once Delta has seen something happen a few times.'); return; }
  // The ones Delta isn't sure of: asked about first ("is this right?").
  const thin = patterns.filter(p => p.thin);
  const verdict = async (p, right) => {
    if (await attempt("Couldn't save that", () => habitApi(p, 'POST', '/patterns/verdict', { key: p.key, right }))) loadPatterns();
  };
  const ask = thin.length ? h('div', { class: 'suggested' },
    h('div', { class: 'suggested-head' }, h('h2', { text: 'Is this right?' }),
      h('span', { class: 'hint', text: 'Delta isn’t sure of these yet. A yes means it relies on them; a no means it stops using them.' })),
    ...thin.map(p => h('article', { class: 'review-item' },
      h('span', { class: 'item-title normal', text: p.text }),
      h('span', { class: 'item-sub', text: `Seen ${p.support}×` }),
      h('div', { class: 'review-actions' },
        button('Yes', { icon: 'check', kind: 'primary small', onclick: () => verdict(p, true) }),
        button('No', { icon: 'close', kind: 'ghost small', onclick: () => verdict(p, false) }))))) : null;
  els.patternList.replaceChildren(...[ask, ...patterns.filter(p => !p.thin).map(p => h('article', { class: `item${p.hidden ? ' closed' : ''}` },
    h('div', { class: 'item-row' },
      h('div', { class: 'item-main' },
        h('span', { class: 'item-title', text: p.text }),
        h('span', { class: 'item-sub', text: `${p.where === 'delta' ? 'Delta’s · ' : ''}Seen ${p.support}× · ${p.right === true ? 'you said it’s right' : `${Math.round(p.confidence * 100)}% regular`}${p.hidden ? ' · hidden' : ''}` })),
      button(p.hidden ? 'Show' : 'Hide', {
        icon: p.hidden ? 'undo' : 'close', iconOnly: true, kind: 'ghost',
        onclick: async () => {
          if (await attempt("Couldn't change it", () => habitApi(p, 'POST', '/patterns/hide', { key: p.key, hidden: !p.hidden }))) { p.hidden = !p.hidden; renderPatterns(); }
        },
      }))))].filter(Boolean));
}

// ---- memories ----------------------------------------------------------------------------------------------

async function loadMemories() {
  if (topics.length === 0) placeholder(els.list, 'Loading…');
  try {
    const result = await api('GET', `/memories?limit=100${query ? `&q=${encodeURIComponent(query)}` : ''}`);
    topics = result;
    renderList();
    if (selected !== null) {
      const t = topics.find(x => x.id === selected);
      if (t) renderDetail(t); else { selected = null; renderDetail(null); }
    } else renderDetail(null);
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.list, `Couldn't load your past chats: ${e.message}`, 'bad');
  }
}

const span = t => {
  const a = day(t.started), b = t.ended ? day(t.ended) : 'now';
  return a === b ? a : `${a} – ${b}`;
};

function renderList() {
  if (topics.length === 0) { placeholder(els.list, query ? 'No past chats match.' : 'No past chats yet. Each conversation is kept here when it ends, in short.'); return; }
  els.list.replaceChildren(...topics.map(t => h('button', {
    class: `memory-card${t.id === selected ? ' on' : ''}`, type: 'button',
    onclick: () => { selected = t.id; renderList(); renderDetail(t); },
  },
  h('span', { class: 'memory-top' }, h('span', { class: 'item-title', text: t.title || (t.ended ? 'Untitled' : 'The conversation now') }),
    h('span', { class: 'hint', text: span(t) })),
  t.summary ? h('span', { class: 'item-sub clamp', text: t.summary }) : null,
  t.category && t.category !== 'general' ? h('span', { class: 'chip', text: t.category }) : null)));
}

function renderDetail(t) {
  els.memories.classList.toggle('showing', !!t);
  if (!t) {
    els.detail.replaceChildren(h('p', { class: 'empty', text: 'Pick a past chat to read or change what Delta kept of it.' }));
    return;
  }
  const back = button('Past chats', { icon: 'back', kind: 'ghost small back', onclick: () => { selected = null; renderList(); renderDetail(null); } });
  if (!t.ended) {
    els.detail.replaceChildren(back, h('div', { class: 'card' },
      h('h2', { text: 'The conversation now' }),
      h('p', { class: 'secondary', text: "This is the conversation that's going on. What Delta keeps of it is here when it ends (after a quiet while, or New conversation in Chat)." })));
    return;
  }
  const title = h('input', { value: t.title ?? '', maxLength: 120 });
  const summary = autogrow(h('textarea', { rows: 4, value: t.summary ?? '' }));
  const factsBox = autogrow(h('textarea', { rows: 4, value: (t.facts ?? []).join('\n') }));
  const open = autogrow(h('textarea', { rows: 2, value: (t.openItems ?? []).join('\n') }));
  const lines = area => area.value.split('\n').map(s => s.trim()).filter(Boolean);
  const save = async () => {
    if (!title.value.trim()) { toast('It needs a title.'); title.focus(); return; }
    const body = { title: title.value.trim(), summary: summary.value.trim(), facts: lines(factsBox), openItems: lines(open) };
    if (await attempt("Couldn't save", () => api('PUT', `/memories/${t.id}`, body))) {
      Object.assign(t, body);
      renderList();
      toast('Saved.');
    }
  };
  const remove = async () => {
    if (!await confirmDialog('Forget this chat?', `Delta forgets "${t.title}", and the conversation it came from is gone for good. What Delta kept of it stays in History until you erase it there.`, { ok: 'Forget', danger: true })) return;
    if (await attempt("Couldn't delete it", () => api('DELETE', `/memories/${t.id}`))) {
      topics = topics.filter(x => x.id !== t.id);
      selected = null;
      renderList();
      renderDetail(null);
      toast('Forgotten.');
    }
  };
  const form = h('form', { class: 'card editor' },
    h('p', { class: 'hint' }, span(t), t.category ? ` · ${t.category}` : ''),
    field('Title', title),
    field('Summary', summary),
    field('What Delta learned', factsBox, { hint: 'One per line.' }),
    field('Still open', open, { hint: 'One per line: things left to do or find out.' }),
    h('div', { class: 'editor-foot' },
      button('Forget', { icon: 'delete', kind: 'ghost danger-text', onclick: remove }),
      historyButton({ kind: 'memory', item: t.id, name: t.title, onchange: loadMemories }),
      h('span', { class: 'grow' }),
      button('Save', { kind: 'primary', type: 'submit' })));
  form.addEventListener('submit', e => { e.preventDefault(); save(); });
  form.addEventListener('keydown', e => { if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); save(); } });
  els.detail.replaceChildren(back, form);
  els.detail.scrollTop = 0;
}

// ---- about the house: its workspace's facts, which everyone it's shared with reads -----------------------------

/** The house's facts as its workspace has them now; Delta's own copy, shown until then, can be a moment behind. */
async function loadHouse(quiet = false) {
  if (!house) return;
  const { workspace } = house;
  try {
    const { facts: now } = await engineApi('GET', '/house-facts', undefined, workspace);
    if (house?.workspace !== workspace) return;
    house = { workspace, facts: now };
    if (!quiet || !els.house.querySelector('.editing')) renderHouse();  // not from under someone typing
  } catch (e) {
    if (e instanceof SignedOut || house?.workspace !== workspace) return;
    house.away = e.message;
    renderHouse();
  }
}

const changeHouse = async (failed, method, path, body) => {
  if (!await attempt(failed, () => engineApi(method, `/house-facts${path}`, body, house.workspace))) return false;
  await loadHouse();
  return true;
};

function renderHouse(editing = null) {
  els.house.hidden = !house;
  if (!house) return;
  const typed = els.house.querySelector('.add-row input')?.value ?? '';
  const input = h('input', { value: typed, placeholder: 'Something everyone’s Delta should know about the house', maxLength: 400, attrs: { 'aria-label': 'New fact about the house' } });
  const form = h('form', { class: 'add-row' }, input, button('Add', { icon: 'add', kind: 'primary', type: 'submit' }));
  form.addEventListener('submit', async e => {
    e.preventDefault();
    const text = input.value.trim();
    if (text && await attempt("Couldn't add it", () => engineApi('POST', '/house-facts', { text }, house.workspace))) { input.value = ''; loadHouse(); }
  });
  const list = h('div', { class: 'list facts' }, ...house.facts.map(f => f.id === editing ? editor(f) : row(f)));
  if (!house.facts.length) placeholder(list, 'Nothing yet.');
  els.house.replaceChildren(
    h('h2', { class: 'label', text: 'About the house' }),
    h('p', { class: 'hint', text: `Kept in ${workspaceTitle(house.workspace)}${sharedWith(house.workspace, 'lists').length ? `. ${whereIs(house.workspace, 'lists')}: everyone’s Delta knows these.` : ', for everyone you share its lists with.'}` }),
    house.away ? h('p', { class: 'hint tone-warn', text: `These may be out of date, and can’t be changed now: ${house.away}` }) : '',
    form, list,
    facts.length ? h('div', { class: 'editor-foot' }, button('Move facts here from yours…', { kind: 'soft', onclick: pickForHouse })) : '');

  function row(f) {
    return h('div', { class: `item fact${f.pinned ? ' pinned' : ''}` }, h('div', { class: 'item-row' },
      h('button', { class: 'item-main', type: 'button', onclick: () => renderHouse(f.id), attrs: { title: 'Change it' } },
        h('span', { class: 'item-title normal', text: f.text }), h('span', { class: 'item-sub', text: `${whereIs(house.workspace, 'lists')} · ${day(f.created)}` })),
      button(f.pinned ? 'Unpin' : 'Pin: always keep in mind, for everyone', { icon: 'pin', iconOnly: true, kind: `ghost${f.pinned ? ' on' : ''}`,
        onclick: () => changeHouse("Couldn't change it", 'POST', `/${f.id}/pin`, { pinned: !f.pinned }) }),
      button('Change it', { icon: 'edit', iconOnly: true, kind: 'ghost', onclick: () => renderHouse(f.id) }),
      button('Delete', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: async () => {
        if (await confirmDialog('Delete this?', `Everyone’s Delta stops knowing "${f.text}".`, { ok: 'Delete', danger: true })) {
          await changeHouse("Couldn't delete it", 'DELETE', `/${f.id}`);
        }
      } })));
  }

  function editor(f) {
    const text = autogrow(h('textarea', { rows: 2, value: f.text, maxLength: 1000, attrs: { 'aria-label': 'Fact about the house' } }));
    const edit = h('form', { class: 'item fact editing' }, text, h('div', { class: 'editor-foot' }, h('span', { class: 'grow' }),
      button('Cancel', { kind: 'ghost', onclick: () => renderHouse() }), button('Save', { kind: 'primary', type: 'submit' })));
    edit.addEventListener('submit', async e => {
      e.preventDefault();
      if (text.value.trim()) await changeHouse("Couldn't save", 'PUT', `/${f.id}`, { text: text.value.trim() });
    });
    text.addEventListener('keydown', e => {
      if (e.key === 'Escape') renderHouse();
      if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); edit.requestSubmit(); }
    });
    requestAnimationFrame(() => text.focus());
    return edit;
  }
}

/** Facts about you that are really the house's: you pick, and nothing is picked for you. */
async function pickForHouse() {
  const title = workspaceTitle(house.workspace);
  const picks = facts.map(f => ({ id: f.id, box: h('input', { type: 'checkbox' }), text: f.text }));
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  let any = false;
  await dialog({
    title: 'Move facts to the house',
    body: [
      h('p', { class: 'hint', text: `Pick the ones about the house. They leave your own facts, and everyone you share ${title}’s lists with sees them.` }),
      ...picks.map(p => h('label', { class: 'written-down' }, p.box, ` ${p.text}`)), status],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => null },
      { label: 'Move', kind: 'primary', onclick: async () => {
        const ids = picks.filter(p => p.box.checked && !p.box.disabled).map(p => p.id);
        if (!ids.length) { status.textContent = 'Choose a fact to move.'; return false; }
        try {
          const { moved, error } = await api('POST', '/delta/house-facts/move', { ids });
          any ||= moved.length > 0;
          for (const p of picks) if (moved.includes(p.id)) p.box.disabled = true;
          if (!error) return true;
          status.textContent = `${moved.length ? `Moved ${moved.length}. The rest stayed` : 'Nothing moved'}: ${error}`;
        } catch (e) {
          if (e instanceof SignedOut) return null;
          status.textContent = `Couldn’t move them: ${e.message}`;
        }
        return false;
      } },
    ],
  });
  if (any) loadFacts();
}

// ---- about you (facts) ---------------------------------------------------------------------------------------

async function loadFacts() {
  try {
    const notebook = await api('GET', '/notebook?q=');
    facts = notebook.profile;
    house = notebook.house;
    renderFacts();
    renderHouse();
    loadHouse(true);
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.facts, `Couldn't load: ${e.message}`, 'bad');
  }
}

function renderFacts(editing = null) {
  if (facts.length === 0) { placeholder(els.facts, 'Nothing yet. Add something above, or tell Delta in Chat.'); return; }
  const sorted = [...facts].sort((a, b) => Number(b.pinned) - Number(a.pinned) || b.created.localeCompare(a.created));
  els.facts.replaceChildren(...sorted.map(f => {
    if (f.id === editing) {
      const text = autogrow(h('textarea', { rows: 2, value: f.text, maxLength: 400, attrs: { 'aria-label': 'Fact' } }));
      const form = h('form', { class: 'item fact editing' }, text,
        h('div', { class: 'editor-foot' }, historyButton({ kind: 'fact', item: f.id, onchange: loadFacts }), h('span', { class: 'grow' }),
          button('Cancel', { kind: 'ghost', onclick: () => renderFacts() }),
          button('Save', { kind: 'primary', type: 'submit' })));
      form.addEventListener('submit', async e => {
        e.preventDefault();
        if (!text.value.trim()) return;
        if (await attempt("Couldn't save", () => api('PUT', `/profile/${f.id}`, { text: text.value.trim() }))) { f.text = text.value.trim(); renderFacts(); }
      });
      text.addEventListener('keydown', e => {
        if (e.key === 'Escape') renderFacts();
        if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); form.requestSubmit(); }
      });
      requestAnimationFrame(() => text.focus());
      return form;
    }
    return h('div', { class: `item fact${f.pinned ? ' pinned' : ''}` },
      h('div', { class: 'item-row' },
        h('button', { class: 'item-main', type: 'button', onclick: () => renderFacts(f.id), attrs: { title: 'Change it' } },
          h('span', { class: 'item-title normal', text: f.text }),
          h('span', { class: 'item-sub', text: `${f.suggestionId != null ? 'You kept this from Delta' : f.topicId != null || f.sharedFrom != null ? 'Delta noted this' : 'You added this'} · ${day(f.created)}` })),
        button(f.pinned ? 'Unpin' : 'Pin: always keep in mind', { icon: 'pin', iconOnly: true, kind: `ghost${f.pinned ? ' on' : ''}`, onclick: async () => {
          if (await attempt("Couldn't change it", () => api('POST', `/profile/${f.id}/pin`, { pinned: !f.pinned }))) { f.pinned = !f.pinned; renderFacts(); }
        } }),
        button('Change it', { icon: 'edit', iconOnly: true, kind: 'ghost', onclick: () => renderFacts(f.id) }),
        button('Delete', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: async () => {
          if (!await confirmDialog('Delete this?', `Delta stops knowing "${f.text}".`, { ok: 'Delete', danger: true })) return;
          if (await attempt("Couldn't delete it", () => api('DELETE', `/profile/${f.id}`))) { facts = facts.filter(x => x.id !== f.id); renderFacts(); }
        } })));
  }));
}
