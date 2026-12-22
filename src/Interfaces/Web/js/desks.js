// The Notebook's Desks: the specialists that look over one part of your life each day, and the brief each goes by. A desk belongs
// to where it runs (a workspace reads its own data with the brief it has there; the daily review is Delta's own), so the same
// desk in two workspaces is two here (DesksApi.cs).
import { api, engineApi, h, icon, button, toast, attempt, placeholder, confirmDialog, dialog, pageWorkspaces, workspaceTitle, day, when, words, SignedOut } from './ui.js';
import { historyButton } from './history.js';
import { changes, flowing } from './diff.js';

const HUB = '';  // Delta itself, among the places

let els, onCount, loading = 0, found = [], limits = { min: 80, max: 8000 };
const open = new Set();        // the desks opened, by place and name
const drafts = new Map();      // what's being typed into a brief, kept while the page draws again

/** The tab's content; count hears how many changes wait for an answer. */
export function mountDesks(count) {
  onCount = count;
  els = { note: h('p', { class: 'hint tone-warn', hidden: true }), list: h('div', { class: 'list desks' }) };
  return h('div', { class: 'about', hidden: true },
    h('p', { class: 'hint', text: 'Each desk looks over one part of your life every day and says what it finds. Its brief is what it goes by, and what you told it (“skip the parking, we’re getting a ride”) comes on top. Delta may draft a better brief from what you tell it and how you rate its findings; nothing changes until you say so.' }),
    els.note, els.list);
}

const placeName = place => place === HUB ? 'Delta itself' : workspaceTitle(place);
const ask = (place, method, path, body) => place === HUB ? api(method, `/delta${path}`, body) : engineApi(method, path, body, place);

export async function loadDesks() {
  const mine = ++loading, lost = [];
  if (!els.list.childElementCount) placeholder(els.list, 'Loading…');
  try {
    const places = [HUB, ...(await pageWorkspaces()).list.map(p => p.name)];
    const answers = await Promise.all(places.map(async place => {
      try {
        const r = await ask(place, 'GET', '/specialists');
        limits = { min: r.minBrief, max: r.maxBrief };
        return r.desks.map(d => ({ ...d, place, key: `${place}/${d.name}` }));
      } catch (e) {
        if (e instanceof SignedOut) throw e;
        lost.push(place);
        return [];
      }
    }));
    if (mine !== loading) return;
    found = answers.flat();
    els.note.hidden = !lost.length;
    els.note.textContent = lost.length ? `Out of touch, so not shown: ${lost.map(placeName).join(', ')}.` : '';
    onCount(found.filter(d => d.proposal).length);
    render();
  } catch (e) {
    if (mine === loading && !(e instanceof SignedOut)) placeholder(els.list, `Couldn't load: ${e.message}`, 'bad');
  }
}

/** Does something to a desk, says so, and shows what came of it. */
async function change(what, d, method, path, body, says) {
  const ok = await attempt(what, () => ask(d.place, method, path, body));
  if (ok && says) toast(says);
  await loadDesks();
  return ok;
}

function render() {
  const on = found.filter(d => d.on), off = new Map();
  for (const d of found.filter(x => !x.on)) off.set(d.title, [...(off.get(d.title) ?? []), d.place]);
  if (!found.length) { placeholder(els.list, 'No desks answered.'); return; }
  on.sort((a, b) => a.title.localeCompare(b.title) || placeName(a.place).localeCompare(placeName(b.place)));
  els.list.replaceChildren(...on.map(card),
    ...(off.size ? [h('h2', { class: 'section-title', text: 'Not on' }),
      ...[...off].map(([title, places]) => h('p', { class: 'hint' }, `${title}: turn it on in `, ...places.flatMap((place, n) => [n ? ', ' : '', place === HUB ? 'Delta itself'
        : h('a', { href: `#settings/workspace/${encodeURIComponent(place)}/model`, text: `${placeName(place)}’s settings` })])))] : []));
}

const clock = hhmm => { const [hour, minute] = hhmm.split(':').map(Number); return new Date(2000, 0, 1, hour, minute).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' }); };

function card(d) {
  const body = h('div', { class: 'desk-body' });
  const box = h('article', { class: 'item desk' });
  const head = h('button', { class: 'item-main', type: 'button', attrs: { 'aria-expanded': 'false' }, onclick: () => show(!open.has(d.key)) },
    h('span', { class: 'item-title', text: d.title }),
    h('span', { class: 'item-sub wrap', text: [placeName(d.place), `every day at ${clock(d.time)}`, d.lastRun ? `last looked ${when(d.lastRun)}` : 'hasn’t looked yet'].join(' · ') }));
  const show = yes => {
    if (yes) open.add(d.key); else open.delete(d.key);
    head.setAttribute('aria-expanded', String(yes));
    box.classList.toggle('open', yes);
    body.replaceChildren(...(yes ? inside(d) : []));
  };
  box.append(h('div', { class: 'item-row' }, head,
    d.proposal ? h('span', { class: 'chip', text: 'A change waits' }) : d.changed ? h('span', { class: 'chip', text: 'Changed' }) : null,
    icon('chevron', 18)), body);
  show(open.has(d.key));
  return box;
}

function inside(d) {
  const using = d.notes.filter(n => n.active), aside = d.notes.filter(n => !n.active);
  return [
    d.sources.length ? h('p', { class: 'hint', text: `Reads: ${d.sources.map(words).join(', ')}.${d.busyWhen && d.busyEvery ? ` With a ${words(d.busyWhen)} on, it looks every ${d.busyEvery} hours.` : ''}` }) : null,
    d.proposal ? proposal(d) : null,
    ...brief(d),
    h('h3', { class: 'section-title', text: 'What you told it' }),
    using.length ? h('div', { class: 'list' }, ...using.map(n => note(d, n)))
      : h('p', { class: 'hint', text: 'Nothing now. Answer one of its findings, or tell Delta in Chat, and it’s kept here.' }),
    aside.length ? h('details', { class: 'trials' }, h('summary', { text: `Set aside (${aside.length})` }), h('div', { class: 'list' }, ...aside.map(n => note(d, n)))) : null,
  ].filter(Boolean);
}

/** The change Delta drafted, against the brief as it is now. */
function proposal(d) {
  const p = d.proposal;
  const answer = keep => change("Couldn't save that", d, 'POST', `/specialists/proposals/${p.id}`, { keep }, keep ? 'The desk goes by it from its next look. You can undo it here.' : 'Got it. The brief stays as it is.');
  return h('div', { class: 'review-item' },
    h('span', { class: 'chip', text: 'Delta suggests a change to its brief' }),
    h('span', { class: 'item-title normal lines', text: p.summary }),
    h('span', { class: 'item-sub', text: `${p.why}${p.absorbs.length ? ` It takes in ${p.absorbs.length === 1 ? 'one of the notes' : `${p.absorbs.length} of the notes`} below, which ${p.absorbs.length === 1 ? 'is' : 'are'} then set aside.` : ''}` }),
    changes(d.brief, p.brief),
    h('div', { class: 'review-actions' },
      button('Use it', { icon: 'check', kind: 'primary small', onclick: async () => {
        if (drafts.has(d.key) && !await confirmDialog('Use Delta’s brief?', 'You’re in the middle of changing this brief. What you typed is lost.', { ok: 'Use Delta’s' })) return;
        drafts.delete(d.key);
        await answer(true);
      } }),
      button('Keep it as it is', { icon: 'close', kind: 'ghost small', onclick: () => answer(false) })));
}

function brief(d) {
  const now = flowing(d.brief);
  const text = h('textarea', { class: 'desk-brief', rows: 14, value: drafts.get(d.key) ?? now, maxLength: limits.max, attrs: { 'aria-label': `The ${d.title}’s brief`, spellcheck: 'true' } });
  const save = button('Save', { kind: 'primary', onclick: async () => {
    const typed = text.value.trim();
    if (typed.length < limits.min) { toast(`A brief needs at least ${limits.min} characters: say what to look for and what to leave out.`); text.focus(); return; }
    if (await attempt("Couldn't save it", () => ask(d.place, 'PUT', `/specialists/${encodeURIComponent(d.name)}/brief`, { brief: typed }))) {
      if (text.value.trim() === typed) drafts.delete(d.key);  // else more was typed while it saved
      toast('Saved. The desk goes by it from its next look.');
      await loadDesks();
    }
  } });
  const cancel = button('Cancel', { kind: 'ghost', onclick: () => { drafts.delete(d.key); text.value = now; typing(); } });
  const typing = () => { save.disabled = cancel.hidden = !drafts.has(d.key); };
  text.addEventListener('input', () => { if (text.value === now) drafts.delete(d.key); else drafts.set(d.key, text.value); typing(); });
  typing();
  const path = `/specialists/${encodeURIComponent(d.name)}`;
  const back = async (title, says, method, where) => {
    if (await confirmDialog(title, `${says}${drafts.has(d.key) ? ' What you’re typing now is lost.' : ''}`, { ok: 'Go back' })) {
      drafts.delete(d.key);
      await change("Couldn't go back", d, method, where, undefined, 'Done. The desk goes by it from its next look.');
    }
  };
  return [
    h('h3', { class: 'section-title', text: 'Its brief' }), text,
    h('div', { class: 'editor-foot' },
      d.canUndo ? button('Go back one', { icon: 'undo', kind: 'ghost', onclick: () => back('Go back to the brief before this one?', 'Notes of yours that were folded into this one count again.', 'POST', `${path}/undo`) }) : null,
      d.changed ? button('The original', { kind: 'ghost', onclick: () => back('Go back to the brief it came with?', 'The one it has now is kept: “Go back one” brings it back. Notes of yours that were folded into it count again.', 'DELETE', `${path}/brief`) }) : null,
      historyButton({ kind: 'deskBrief', item: d.name, name: `${d.title}’s brief`, place: d.place || undefined, onchange: loadDesks }),
      h('span', { class: 'grow' }), cancel, save),
    h('div', { class: 'desk-tune' },
      h('p', { class: 'hint', text: d.tuned ? `Delta last went over it ${day(d.tuned.at)}: ${d.tuned.outcome === 'offered' ? 'it drafted a change' : 'nothing to change'}.` : 'Delta goes over it every couple of weeks, once there’s enough to go on.' }),
      button('Look for a better brief now', { icon: 'refresh', kind: 'ghost small', disabled: !!d.proposal, onclick: () => tune(d) })),
  ];
}

async function tune(d) {
  let report = [];
  if (!await attempt("Couldn't look", async () => { ({ report } = await ask(d.place, 'POST', `/specialists/tune?force=true&desk=${encodeURIComponent(d.name)}`)); })) return;
  await loadDesks();
  const said = report.map(line => line.replace(/^Specialist brief \([^)]*\): /, '')).map(line => line[0].toUpperCase() + line.slice(1));
  dialog({ title: d.title, body: [...said.map(text => h('p', { class: 'secondary', text: `${text}.` }))], actions: [{ label: 'OK', kind: 'primary', onclick: () => true }] });
}

function note(d, n) {
  const path = `/specialists/notes/${n.id}`;
  return h('div', { class: `item fact${n.active ? '' : ' closed'}` }, h('div', { class: 'item-row' },
    h('div', { class: 'item-main' },
      h('span', { class: 'item-title normal lines', text: n.note }),
      h('span', { class: 'item-sub wrap', text: [day(n.created), n.aboutTitle ? `about “${n.aboutTitle}”` : '', n.said && n.said !== n.note ? `you said “${n.said}”` : '',
        d.proposal?.absorbs.includes(n.id) ? 'taken in by the change above' : '', n.old ? 'over a year old, so it’s no longer read' : ''].filter(Boolean).join(' · ') })),
    n.active ? button('Set aside', { icon: 'close', iconOnly: true, kind: 'ghost', onclick: () => change("Couldn't set it aside", d, 'POST', `${path}/retire`, undefined, 'Set aside. The desk stops counting it.') })
      : n.old ? null : button('Use it again', { icon: 'undo', iconOnly: true, kind: 'ghost', onclick: () => change("Couldn't bring it back", d, 'POST', `${path}/restore`, undefined, 'It counts again.') }),
    button('Delete', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: async () => {
      if (await confirmDialog('Delete this note?', `The desk forgets “${n.note}”. You can bring it back from History.`, { ok: 'Delete', danger: true })) await change("Couldn't delete it", d, 'DELETE', path);
    } })));
}
