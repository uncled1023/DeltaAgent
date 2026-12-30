// Notes: what you've given Delta to keep (Captures.cs): meeting transcripts (a Zoom .vtt, or one copied from Zoom's page),
// recordings (transcribed on Delta's own machine), notes, documents and photos. Each is read once: a summary, what was
// decided, what you owe and what you're waiting on (to Loops), and it can be searched by meaning later.
// #notes is the list (and search); #notes/<id> is one note, #notes/<id>/<workspace> one of another workspace's (a link from
// its loop). The list is the chosen workspace's (each keeps its own notes).
import { api, engineApi, workspacePicker, withIn, chosenWorkspace, workspaceTitle, h, icon, button, toast, attempt, confirmDialog, dialog, field, autogrow, placeholder, SignedOut, askSharing, sharePlace, sharedWith, whereIs, ownerOf } from './ui.js';
import { canShare, shareItem, stopSharing, sharedByMe, notePage } from './share.js';
import { hideState, hideButton } from './hide.js';

const KINDS = { meeting: 'Meeting', conversation: 'Conversation', note: 'Note', document: 'Document', photo: 'Photo' };
const KIND_ICON = { meeting: 'people', conversation: 'sms', note: 'edit', document: 'notebook', photo: 'camera' };
const PIECE = 4 * 1024 * 1024;  // the reverse proxy takes 5 MB a request

let els, kind = '', query = '', searchTimer = 0, poll = 0, currentId = null, objectUrls = [];
/** The workspace of the note shown (from a link to another's), else null: the chosen one. */
let here = null;
const call = (method, path, body) => engineApi(method, path, body, here ?? undefined);

export function mount(section) {
  const search = h('input', { type: 'search', placeholder: 'Search what was said or written', attrs: { 'aria-label': 'Search notes' } });
  search.addEventListener('input', () => {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(() => { query = search.value.trim(); showList(); }, 350);
  });
  els = {
    head: h('header', { class: 'page-head' }),
    toolbar: h('div', { class: 'toolbar' }, h('div', { class: 'tabs', attrs: { role: 'tablist' } }), h('label', { class: 'search' }, icon('search', 18), search)),
    body: h('div', { class: 'notes' }),
    files: h('input', { type: 'file', attrs: { multiple: '', hidden: '' } }),
    picker: workspacePicker(() => { if (currentId == null) showList(); else location.hash = '#notes'; }, false, 'lists'),
  };
  els.files.addEventListener('change', () => { const f = [...els.files.files]; els.files.value = ''; if (f.length) addDialog(f); });
  section.append(els.head, els.toolbar, els.body, els.files);
  // A file dropped anywhere on the page: add it.
  section.addEventListener('dragover', e => { if (e.dataTransfer?.types?.includes('Files')) { e.preventDefault(); section.classList.add('dropping'); } });
  section.addEventListener('dragleave', e => { if (e.target === section) section.classList.remove('dropping'); });
  section.addEventListener('drop', e => {
    section.classList.remove('dropping');
    const files = [...(e.dataTransfer?.files ?? [])];
    if (files.length && !document.querySelector('dialog[open]')) { e.preventDefault(); addDialog(files); }
  });
}

/** #notes: the list; #notes/<id>: one note; #notes/<id>/<workspace>: one of that workspace's. */
export function show([id, workspace] = []) {
  clearTimeout(poll);
  here = workspace ? decodeURIComponent(workspace) : null;
  if (id) { showNote(Number(id)); return; }
  currentId = null;
  showList();
}

export function hide() { clearTimeout(poll); }

// ---- the list ----------------------------------------------------------------------------------------------------

async function showList() {
  els.toolbar.hidden = false;
  els.head.replaceChildren(h('h1', { text: 'Notes' }), els.picker, h('div', { class: 'page-actions' },
    button('Add', { icon: 'add', kind: 'primary', onclick: () => addDialog([]) })));
  renderTabs();
  if (!els.body.childElementCount) placeholder(els.body, 'Loading…');
  try {
    if (query) {
      const hits = await everywhere(`/captures/search?q=${encodeURIComponent(query)}${kind ? `&kind=${kind}` : ''}`);
      renderHits(hits.sort((a, b) => b.score - a.score));
    } else {
      const list = await everywhere(`/captures?max=200${kind ? `&kind=${kind}` : ''}`);
      renderList(list.sort((a, b) => new Date(b.at) - new Date(a.at)));
      if (list.some(c => busy(c))) poll = setTimeout(showList, 5000);
    }
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.body, `Couldn't load: ${e.message}`, 'bad');
  }
}

/** The chosen workspace's, and with the user's own chosen, the house's too (`shared`: its workspace). Out of touch, those are left out. */
async function everywhere(path) {
  const places = await askSharing();
  const home = !here && places && chosenWorkspace() === places.default && places.house !== places.default ? places.house : null;
  const [own, shared] = await Promise.all([call('GET', path), home ? engineApi('GET', path, undefined, home).catch(e => { if (e instanceof SignedOut) throw e; return []; }) : []]);
  return [...own, ...shared.map(c => ({ ...c, shared: home }))];
}

const hrefOf = (id, shared) => `#notes/${id}${shared ? `/${encodeURIComponent(shared)}` : ''}`;

function renderTabs() {
  els.toolbar.firstChild.replaceChildren(...[['', 'All'], ...Object.entries(KINDS).map(([k, v]) => [k, `${v}s`])].map(([key, label]) =>
    h('button', { class: 'tab', type: 'button', attrs: { role: 'tab', 'aria-selected': String(kind === key) }, text: label,
      onclick: () => { kind = key; showList(); } })));
}

const busy = c => c.status !== 'done' && c.status !== 'failed';

function renderList(list) {
  if (list.length === 0) {
    els.body.replaceChildren(h('div', { class: 'empty notes-empty' },
      h('p', { text: kind ? `No ${KINDS[kind].toLowerCase()}s yet.` : 'Nothing saved yet.' }),
      h('p', { class: 'hint', text: 'Paste a Zoom transcript or meeting notes, drop a .vtt, PDF, Word file, photo or recording here, or tell Delta "take a note: …" in Chat. Delta reads each one: what you owe goes to Loops, and you can search what was said later.' })));
    return;
  }
  els.body.replaceChildren(h('div', { class: 'note-grid' }, ...list.map(card)));
}

function card(c) {
  return h('a', { class: 'note-card', href: hrefOf(c.id, c.shared) },
    h('span', { class: 'package-icon' }, icon(KIND_ICON[c.kind] ?? 'edit', 20)),
    h('span', { class: 'note-card-text' },
      h('span', { class: 'item-title', text: c.title || (busy(c) ? 'Reading…' : 'Untitled') }),
      h('span', { class: 'hint', text: [KINDS[c.kind], when(c.at), c.shared ? whereIs(c.shared, 'lists', c.hidden) : null, c.eventTitle].filter(Boolean).join(' · ') }),
      c.summary ? h('span', { class: 'item-sub clamp', text: c.summary }) : null,
      status(c)));
}

function status(c) {
  if (c.status === 'failed') return h('span', { class: 'pill bad', text: "Couldn't read it" });
  if (busy(c)) return h('span', { class: 'pill warn', text: c.progress || (c.status === 'pending' ? 'Waiting to be read' : 'Reading…') });
  return null;
}

function renderHits(hits) {
  if (hits.length === 0) { placeholder(els.body, `Nothing matching “${query}”.`); return; }
  els.body.replaceChildren(h('div', { class: 'list' }, ...hits.map(x => h('a', { class: 'item hit', href: hrefOf(x.captureId, x.shared) },
    h('div', { class: 'hit-head' }, icon(KIND_ICON[x.kind] ?? 'edit', 16), h('span', { class: 'item-title normal', text: x.title || 'Untitled' }),
      h('span', { class: 'hint', text: [when(x.at), x.start != null ? clock(x.start) : null, x.shared ? whereIs(x.shared, 'lists', x.hidden) : null].filter(Boolean).join(' · ') })),
    h('p', { class: 'hit-text' }, ...marked(x.text.length > 600 ? `${x.text.slice(0, 600)}…` : x.text))))));
}

/** The text with the query's words marked (as text nodes and <mark>s, never HTML). */
function marked(text) {
  const words = query.toLowerCase().split(/\W+/).filter(w => w.length > 3);
  if (!words.length) return [text];
  const re = new RegExp(`(${words.map(w => w.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|')})`, 'gi');
  return text.split(re).map((part, i) => i % 2 ? h('mark', { text: part }) : part);
}

// ---- adding ------------------------------------------------------------------------------------------------------

function addDialog(files) {
  const text = autogrow(h('textarea', { rows: 6, maxLength: 1_000_000, placeholder: 'Paste a transcript or meeting notes, or type a note' }));
  const title = h('input', { maxLength: 120, placeholder: 'Optional: Delta names it otherwise' });
  const kindSelect = h('select', {}, h('option', { value: '', text: 'Work it out' }), ...Object.entries(KINDS).map(([k, v]) => h('option', { value: k, text: v })));
  const at = h('input', { type: 'datetime-local', value: localInput(new Date()) });
  const note = h('input', { maxLength: 500, placeholder: 'e.g. “Book club meeting; I’m the treasurer”' });
  // Where it goes: Delta, or a workspace (sealed here for it: Delta's model never reads it). Filled in once it's known.
  const target = h('select', {}, h('option', { value: '', text: chosenWorkspace() ? `Notes in ${workspaceTitle(chosenWorkspace())}` : 'Notes' }));
  const targetField = field('Save to', target, { hint: 'A workspace gets it end-to-end encrypted; Delta only passes it on.' });
  targetField.hidden = true;
  (async () => {
    const names = await (await import('./seal.js')).noteTargets().catch(() => []);
    if (!names.length) return;
    target.append(...names.map(n => h('option', { value: n, text: `The ${n} workspace` })));
    targetField.hidden = false;
  })();
  let chosen = [...files];
  const fileList = h('div', { class: 'file-list' });
  const pick = h('input', { type: 'file', attrs: { multiple: '', hidden: '' } });
  const drop = h('div', { class: 'drop-zone', attrs: { tabindex: '0', role: 'button' } }, icon('add', 22),
    h('span', { text: 'Drop files here or choose them' }),
    h('span', { class: 'hint', text: 'Zoom transcript (.vtt), PDF, Word, text, photos, recordings' }));
  const renderFiles = () => fileList.replaceChildren(...chosen.map((f, i) => h('div', { class: 'file-row' }, icon(fileIcon(f), 18),
    h('span', { class: 'grow', text: f.name }), h('span', { class: 'hint', text: size(f.size) }),
    button('Remove', { icon: 'close', iconOnly: true, kind: 'ghost small', onclick: () => { chosen.splice(i, 1); renderFiles(); } }))));
  drop.addEventListener('click', () => pick.click());
  drop.addEventListener('keydown', e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); pick.click(); } });
  drop.addEventListener('dragover', e => { e.preventDefault(); drop.classList.add('on'); });
  drop.addEventListener('dragleave', () => drop.classList.remove('on'));
  drop.addEventListener('drop', e => { e.preventDefault(); e.stopPropagation(); drop.classList.remove('on'); chosen.push(...e.dataTransfer.files); renderFiles(); });
  pick.addEventListener('change', () => { chosen.push(...pick.files); pick.value = ''; renderFiles(); });
  renderFiles();
  const progress = h('p', { class: 'hint', attrs: { 'aria-live': 'polite' } });

  dialog({
    title: 'Add to Notes',
    wide: true,
    body: [
      field('Text', text, { wide: true, hint: 'A transcript copied from Zoom keeps who said what. Leave empty if you’re adding files.' }),
      drop, pick, fileList,
      h('div', { class: 'grid' },
        field('Title', title), field('What is it?', kindSelect),
        field('When it happened', at, { hint: 'For a meeting: when it was, so Delta finds it on your calendar.' }),
        field('Anything Delta should know?', note), targetField),
      sharedWith(here ?? chosenWorkspace(), 'lists').length ? h('p', { class: 'hint', text: `${whereIs(here ?? chosenWorkspace(), 'lists')}, once it’s saved here.` }) : null,
      progress,
    ],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Save', kind: 'primary', onclick: async close => {
        if (!text.value.trim() && !chosen.length) { toast('Paste something or add a file.'); return false; }
        const common = { title: title.value.trim() || null, kind: kindSelect.value || null, at: new Date(at.value || Date.now()).toISOString(),
          note: note.value.trim() || null, source: 'web' };
        if (target.value) return sendToWorkspace(target.value, common, text.value.trim() ? text.value : null, chosen, progress, close);
        const saved = [];
        try {
          if (text.value.trim()) saved.push(await call('POST', '/captures', { ...common, text: text.value }));
          for (const [i, f] of chosen.entries()) {
            const upload = await sendFile(f, done => { progress.textContent = `Sending ${f.name}${chosen.length > 1 ? ` (${i + 1} of ${chosen.length})` : ''}: ${Math.round(done * 100)}%`; });
            saved.push(await call('POST', '/captures', { ...common, title: chosen.length > 1 ? null : common.title, upload, fileName: f.name, mediaType: f.type || null }));
          }
        } catch (e) {
          if (!(e instanceof SignedOut)) toast(`Couldn't save it: ${e.message}`);
          if (!saved.length) return false;
        }
        close();
        toast(saved.length > 1 ? `Saved ${saved.length}. Delta is reading them.` : 'Saved. Delta is reading it.');
        location.hash = saved.length === 1 ? `#notes/${saved[0].id}` : '#notes';
        if (saved.length > 1) showList();
        return undefined;
      } },
    ],
  });
}

/** Sends what was written and chosen to a workspace, each sealed here for it (seal.js); nothing of it is kept in Delta's notes. */
async function sendToWorkspace(name, common, text, files, progress, close) {
  const seal = await import('./seal.js');
  const base = `/workspaces/${encodeURIComponent(name)}/inbound/uploads`;
  let sent = 0;
  try {
    if (text) { progress.textContent = 'Encrypting…'; await seal.sendNote(name, { ...common, text }, null); sent++; }
    for (const [i, f] of files.entries()) {
      progress.textContent = `Encrypting ${f.name}…`;
      await seal.sendNote(name, { ...common, title: files.length > 1 ? null : common.title, fileName: f.name, mediaType: f.type || null }, f,
        bytes => sendFile(new Blob([bytes]), done => {
          progress.textContent = `Sending ${f.name}${files.length > 1 ? ` (${i + 1} of ${files.length})` : ''}: ${Math.round(done * 100)}%`;
        }, base));
      sent++;
    }
  } catch (e) {
    if (!(e instanceof SignedOut)) toast(`Couldn't send it: ${e.message}`);
    if (!sent) return false;
  }
  close();
  toast(`Sent to the ${name} workspace, encrypted for it. It reads ${sent > 1 ? 'them' : 'it'} there; ask Delta about it any time.`);
  return undefined;
}

/** Sends a file in pieces (to Delta's notes, or encrypted to a workspace's queue); returns the upload's id. */
async function sendFile(file, onProgress, base = '/captures/uploads') {
  // Into the notes of the workspace shown (an engine page), or a Sealed workspace's queue on Delta.
  const own = base.startsWith('/captures');
  const { id } = await (own ? call('POST', base) : api('POST', base));
  const into = own ? here ?? chosenWorkspace() : null;
  for (let offset = 0; offset < file.size || offset === 0; offset += PIECE) {
    const piece = file.slice(offset, offset + PIECE);
    let tries = 0;
    for (;;) {
      try {
        const r = await fetch(withIn(`/api${base}/${id}?offset=${offset}`, into), { method: 'PUT', body: piece, credentials: 'same-origin',
          headers: { 'X-Delta-Web': '1', 'Content-Type': 'application/octet-stream' } });
        if (r.status === 401) throw new SignedOut('Signed out. Sign in again.');
        if (!r.ok) throw new Error((await r.json().catch(() => null))?.error ?? `HTTP ${r.status}`);
        break;
      } catch (e) {
        if (e instanceof SignedOut || ++tries >= 4) throw e;
        await new Promise(res => setTimeout(res, 1000 * tries));
      }
    }
    onProgress(Math.min(1, (offset + piece.size) / Math.max(1, file.size)));
    if (file.size === 0) break;
  }
  return id;
}

// ---- one note ------------------------------------------------------------------------------------------------------

async function showNote(id) {
  els.toolbar.hidden = true;
  els.head.replaceChildren(h('a', { class: 'btn ghost small back-link', href: '#notes' }, icon('back', 18), h('span', { text: 'Notes' })));
  if (currentId !== id) { placeholder(els.body, 'Loading…'); releaseUrls(); }
  currentId = id;
  let data, byMe = new Set(), hidden = null;
  try {
    await askSharing();
    if (sharePlace()) {
      // It may have moved since this address was made.
      const asked = `${here ?? chosenWorkspace()}:note:${id}`;
      const [at, mine] = await Promise.all([api('GET', `/shares/where/${encodeURIComponent(asked)}`).catch(() => null), sharedByMe()]);
      if (currentId !== id) return;
      if (at?.now && at.now !== asked) { location.replace(notePage(at.now)); return; }
      byMe = mine;
      hidden = await hideState(asked);
    }
    data = await call('GET', `/captures/${id}`);
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.body, e.message.includes('gone') ? 'This note isn’t there any more.' : `Couldn't load: ${e.message}`, 'bad');
    return;
  }
  if (currentId !== id) return;
  renderNote(data, byMe, hidden);
  if (busy(data.capture)) poll = setTimeout(() => { if (currentId === id) showNote(id); }, 3000);
}

function renderNote({ capture: c, text, items }, byMe, hidden) {
  const gid = `${here ?? chosenWorkspace()}:note:${c.id}`;
  const place = whereIs(ownerOf(gid), 'lists', c.hidden);
  const parts = [];
  const title = h('h1', { class: 'note-title', text: c.title || (busy(c) ? 'Reading…' : 'Untitled') });
  parts.push(h('div', { class: 'card note-main' },
    h('div', { class: 'note-title-row' }, title,
      button('Rename', { icon: 'edit', iconOnly: true, kind: 'ghost small', onclick: () => rename(c) })),
    h('p', { class: 'hint', text: [KINDS[c.kind], whenLong(c.at), c.duration ? `${Math.round(c.duration / 60)} min` : null,
      c.source === 'chat' ? 'from Chat' : c.source === 'phone' ? 'from the phone' : null, place.startsWith('Shared') ? place : null, c.hidden && !hidden?.until ? null : hidden?.text].filter(Boolean).join(' · ') }),
    c.status === 'failed' ? h('div', { class: 'note warn' }, icon('warning', 18), h('span', { text: `Delta couldn't read it: ${c.error ?? 'unknown error'}` })) : null,
    busy(c) ? h('div', { class: 'note' }, icon('hourglass', 18), h('span', { text: c.progress || 'Waiting to be read…' })) : null,
    c.summary ? h('p', { class: 'note-summary', text: c.summary }) : null,
    list('Decided', c.decisions), list('Left open', c.questions)));

  if (items.length) {
    parts.push(h('div', { class: 'card' }, h('h2', { text: 'From this' }),
      h('div', { class: 'note-items' }, ...items.map(l => h('a', { class: `note-item${l.status === 'open' ? '' : ' closed'}`, href: '#loops' },
        h('span', { class: `pill ${l.direction === 'mine' ? 'warn' : 'off'}`, text: l.direction === 'mine' ? 'You' : l.person }),
        h('span', { class: 'grow', text: l.what }),
        l.due || l.deadline ? h('span', { class: 'hint', text: [l.due, l.deadline ? `deadline ${l.deadline}` : null].filter(Boolean).join(' · ') }) : null,
        l.status !== 'open' ? h('span', { class: 'hint', text: { wontDo: "won't do", notMine: 'not yours' }[l.status] ?? l.status }) : null))),
      h('p', { class: 'hint', text: 'These are in Loops. Mark them done or not yours there.' })));
  }

  parts.push(details(c));
  if (c.fileName) parts.push(fileCard(c));
  if (text) parts.push(textCard(c, text));
  parts.push(h('div', { class: 'package-actions' },
    button('Read it again', { icon: 'refresh', onclick: async () => { if (await attempt("Couldn't", () => call('POST', `/captures/${c.id}/reread`))) showNote(c.id); } }),
    byMe.has(gid) ? button('Stop sharing', { icon: 'person', onclick: () => stopSharing({ gid, name: c.title || 'This note' }, now => { location.hash = now ? notePage(now) : '#notes'; }) })
      : !busy(c) && canShare(gid) && !hidden?.text ? button('Share', { icon: 'people', onclick: () => shareItem({ gid, name: c.title || 'This note', note: true }, now => { location.hash = now ? notePage(now) : '#notes'; }) }) : null,
    busy(c) ? null : hideButton(hidden, { gid, name: c.title || 'This note' }, now => { location.hash = now ? notePage(now) : '#notes'; }),
    button('Delete', { icon: 'delete', kind: 'danger-text', onclick: async () => {
      if (!await confirmDialog('Delete this note?', 'Its text, its file and the open items it made in Loops go too. Items you already acted on stay.', { ok: 'Delete', danger: true })) return;
      if (await attempt("Couldn't delete it", () => call('DELETE', `/captures/${c.id}`))) { toast('Deleted.'); location.hash = '#notes'; }
    } })));
  els.body.replaceChildren(h('div', { class: 'note-page' }, ...parts));
}

const list = (label, items) => items?.length ? h('div', { class: 'note-list' }, h('h2', { text: label }),
  h('ul', {}, ...items.map(t => h('li', { text: t })))) : null;

/** Who you are among the speakers, the calendar event, what kind it is, and your note: changing any reads it again. */
function details(c) {
  const rows = [];
  if (c.speakers.length) {
    const me = h('select', {}, h('option', { value: '', text: 'None of them' }), ...c.speakers.map(s => h('option', { value: s, text: s, selected: s === c.me })));
    me.addEventListener('change', () => save(c.id, { me: me.value }, 'Got it. Reading it again with that.'));
    rows.push(field('Which speaker is you?', me, { hint: c.me ? 'Your words and to-dos are told apart by this.' : 'Delta couldn’t tell by name: pick yourself so your to-dos are right.' }));
  }
  const ev = h('select', {}, h('option', { value: '', text: c.eventTitle ? c.eventTitle : 'None' }));
  ev.addEventListener('focus', async () => {
    if (ev.dataset.loaded) return;
    ev.dataset.loaded = '1';
    try {
      const events = await call('GET', `/captures/events?at=${encodeURIComponent(c.at)}`);
      ev.replaceChildren(h('option', { value: '', text: c.eventTitle ? `${c.eventTitle} (now)` : 'None', selected: true }),
        ...(c.eventTitle ? [h('option', { value: '__none', text: 'None' })] : []),
        ...events.map((e, i) => h('option', { value: String(i), text: `${e.title} · ${when(e.start)}` })));
      ev.events = events;
    } catch { /* no calendar: nothing to pick */ }
  });
  ev.addEventListener('change', () => {
    if (ev.value === '') return;
    if (ev.value === '__none') { save(c.id, { noEvent: true }, 'Taken off the calendar event.'); return; }
    const e = ev.events[Number(ev.value)];
    save(c.id, { eventTitle: e.title, eventStart: new Date(e.start).toISOString() }, 'Matched. Reading it again with that.');
  });
  if (c.kind === 'meeting' || c.kind === 'conversation' || c.eventTitle) rows.push(field('Calendar event', ev));
  const kindSelect = h('select', {}, ...Object.entries(KINDS).map(([k, v]) => h('option', { value: k, text: v, selected: k === c.kind })));
  kindSelect.addEventListener('change', () => save(c.id, { kind: kindSelect.value }, 'Changed. Reading it again.'));
  rows.push(field('What it is', kindSelect));
  const note = h('textarea', { rows: 2, maxLength: 2000, value: c.note ?? '', placeholder: 'Anything Delta should know about it' });
  const noteSave = button('Save', { kind: 'small', onclick: () => save(c.id, { note: note.value.trim() }, 'Saved. Reading it again with that.') });
  rows.push(field('Your note about it', h('div', { class: 'note-edit' }, autogrow(note), noteSave), { wide: true }));
  return h('div', { class: 'card' }, h('h2', { text: 'Details' }), h('div', { class: 'grid' }, ...rows));
}

async function save(id, body, done) {
  if (await attempt("Couldn't save that", () => call('PUT', `/captures/${id}`, body))) { toast(done); showNote(id); }
}

async function rename(c) {
  const input = h('input', { value: c.title, maxLength: 120 });
  const title = await dialog({ title: 'Rename', body: [field('Title', input)], actions: [
    { label: 'Cancel', kind: 'ghost', onclick: () => true },
    { label: 'Save', kind: 'primary', onclick: () => input.value.trim() || false },
  ] });
  if (typeof title === 'string' && title !== c.title) save(c.id, { title }, 'Renamed.');
}

function fileCard(c) {
  const box = h('div', { class: 'card note-file' }, h('div', { class: 'file-row' }, icon(fileIcon({ name: c.fileName, type: c.mediaType }), 18),
    h('span', { class: 'grow', text: c.fileName }), h('span', { class: 'hint', text: size(c.fileSize) }),
    button('Open', { icon: 'open', kind: 'small', onclick: () => openFile(c) })));
  // Pictures and recordings show here (fetched with the sign-in header, so as a blob).
  const type = c.mediaType ?? '';
  if (type.startsWith('image/') || type.startsWith('audio/') || type.startsWith('video/')) {
    fileUrl(c).then(url => {
      if (!url) return;
      box.append(type.startsWith('image/') ? h('img', { class: 'note-photo', src: url, alt: c.title })
        : h('audio', { src: url, controls: true, preload: 'metadata', class: 'note-audio' }));
    });
  }
  return box;
}

async function fileUrl(c) {
  try {
    const r = await fetch(withIn(`/api/captures/${c.id}/file`, here ?? chosenWorkspace()), { headers: { 'X-Delta-Web': '1' }, credentials: 'same-origin' });
    if (!r.ok) return null;
    const url = URL.createObjectURL(await r.blob());
    objectUrls.push(url);
    return url;
  } catch { return null; }
}

async function openFile(c) {
  const url = await fileUrl(c);
  if (!url) { toast("Couldn't open the file."); return; }
  const a = h('a', { href: url, target: '_blank', rel: 'noopener', download: c.mediaType?.startsWith('image/') || c.mediaType === 'application/pdf' ? undefined : c.fileName });
  document.body.append(a);
  a.click();
  a.remove();
}

function releaseUrls() { objectUrls.forEach(u => URL.revokeObjectURL(u)); objectUrls = []; }

/** The text: a transcript as turns (who said what), anything else as it is; with a filter for long ones. */
function textCard(c, text) {
  const transcript = c.speakers.length > 0 || /^\[\d+:\d{2}:\d{2}\]/.test(text);
  const body = h('div', { class: transcript ? 'transcript' : 'note-text' });
  const filter = h('input', { type: 'search', placeholder: 'Find in the text', attrs: { 'aria-label': 'Find in the text' } });
  const lines = transcript ? text.split('\n').map(line => {
    const m = /^(?:\[(\d+:\d{2}:\d{2})\]\s)?(?:([^:[\]]{2,50}):\s)?(.*)$/.exec(line);
    return { time: m?.[1], who: c.speakers.length ? m?.[2] : null, says: c.speakers.length ? m?.[3] : (m?.[2] ? `${m[2]}: ${m[3]}` : m?.[3]) };
  }) : null;
  const render = () => {
    const q = filter.value.trim().toLowerCase();
    if (!transcript) {
      body.textContent = text;
      return;
    }
    const shown = lines.filter(l => !q || `${l.who ?? ''} ${l.says}`.toLowerCase().includes(q));
    body.replaceChildren(...shown.slice(0, 2000).map(l => h('p', { class: `turn${l.who && l.who === c.me ? ' me' : ''}` },
      l.time ? h('span', { class: 'turn-time', text: l.time.replace(/^0:/, '') }) : null,
      l.who ? h('strong', { text: `${l.who} ` }) : null, l.says ?? '')));
    if (!shown.length) body.replaceChildren(h('p', { class: 'hint', text: 'Nothing matching.' }));
  };
  filter.addEventListener('input', render);
  render();
  const open = text.length < 4000;
  return h('details', { class: 'card note-text-card', open },
    h('summary', {}, h('h2', { text: transcript ? 'Transcript' : 'Text' }), h('span', { class: 'hint', text: `${Math.round(text.length / 1000) || 1}k characters` })),
    transcript && text.length > 2000 ? h('label', { class: 'search block' }, icon('search', 18), filter) : null,
    body);
}

// ---- small things --------------------------------------------------------------------------------------------------

const when = iso => iso ? new Date(iso).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : '';
const whenLong = iso => iso ? new Date(iso).toLocaleString(undefined, { weekday: 'short', month: 'short', day: 'numeric', year: 'numeric', hour: 'numeric', minute: '2-digit' }) : '';
const clock = s => { const t = Math.floor(s); return `${Math.floor(t / 3600) ? `${Math.floor(t / 3600)}:` : ''}${String(Math.floor(t / 60) % 60).padStart(Math.floor(t / 3600) ? 2 : 1, '0')}:${String(t % 60).padStart(2, '0')}`; };
const size = n => n > 1048576 ? `${(n / 1048576).toFixed(1)} MB` : `${Math.max(1, Math.round(n / 1024))} KB`;
const localInput = d => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);

function fileIcon(f) {
  const type = f.type ?? '', name = (f.name ?? '').toLowerCase();
  if (type.startsWith('image/')) return 'camera';
  if (type.startsWith('audio/') || type.startsWith('video/') || /\.(m4a|mp3|wav|ogg|opus|webm|aac|mp4)$/.test(name)) return 'mic';
  return 'notebook';
}
