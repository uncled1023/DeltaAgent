// Chat: the orb, the conversation, and the box to ask in. Built to stay put while you type on a phone: the
// frame is the space above the keyboard (app.js), the conversation scrolls inside it and only follows new text
// while you're at the bottom, and a streaming reply is drawn at most once a frame.
import { api, h, icon, button, SignedOut, signedOutNow, toast, when, day } from './ui.js';
import { createOrb } from './orb.js';
import { summary as packageSummary } from './packages.js';
import { readAttachment, ACCEPT, MAX_ATTACHMENTS, MAX_TOTAL_DATA } from './attach.js';
import * as seal from './seal.js';
import { follow as followAnswer, Unanswered } from './answer.js';

const FRESH_AFTER_MS = 30 * 60 * 1000;
const STATUS = { idle: 'Here for you', thinking: 'Thinking…', speaking: 'Answering…', happy: 'Done', asking: 'Your turn', offline: "Can't reach Delta", error: 'Something went wrong' };
const SUGGESTIONS = ["What's on today?", 'What do I owe people?', 'Anything I should know about my next trip?'];
// Phones: Enter is a new line (the send button sends); with a keyboard, Enter sends and Shift+Enter is a new line.
const touch = matchMedia('(pointer: coarse)').matches;

let els, orb, name = '', context = {};
let loaded = false, busy = false, stick = true, newTopicOnSend = false, lastActivity = 0;
let older = [], oldestId = null, noMore = false;
const topics = new Map();
// Pictures and files going with the next message: { attachment, chip }. reading: ones still being read.
const attached = [];
let reading = 0;
// What Delta is answering here (turn ids): Stop ends them.
const answering = new Set();

/**
 * ctx.orb: draw Delta's state there instead of on this page (the desktop app, where Delta is already on the screen). ctx.source:
 * what asked ("web" if left out).
 */
export function mount(section, ctx) {
  context = ctx;
  const canvas = h('canvas', { width: 320, height: 320, attrs: { 'aria-hidden': 'true' } });
  const input = h('textarea', { rows: 1, placeholder: 'Ask Delta', attrs: { 'aria-label': 'Message', enterkeyhint: touch ? 'enter' : 'send', autocomplete: 'off' } });
  const send = h('button', { class: 'send', type: 'submit', attrs: { 'aria-label': 'Send', title: 'Send' } }, icon('send', 22));
  // Show Delta something: a photo (phones offer the camera here too), pictures, a PDF or a text file.
  const files = h('input', { type: 'file', attrs: { accept: ACCEPT, multiple: '', hidden: '' } });
  const attach = h('button', { class: 'attach', type: 'button', attrs: { 'aria-label': 'Attach photos or files', title: 'Attach photos or files' } }, icon('attach', 22));
  const composer = h('form', { class: 'composer', attrs: { autocomplete: 'off' } }, attach, input, send, files);
  els = {
    canvas, input, send, composer, files, attach,
    chips: h('div', { class: 'attachments', hidden: true }),
    status: h('div', { class: 'chat-status', attrs: { 'aria-live': 'polite' }, text: STATUS.idle }),
    greeting: h('h1', { class: 'greeting', text: 'Hi' }),
    messages: h('div', { class: 'messages', attrs: { 'aria-live': 'polite' } }),
    earlier: button('Earlier conversations', { icon: 'history', kind: 'ghost small', onclick: showEarlier }),
    fresh: button('New conversation', { icon: 'newchat', iconOnly: true, kind: 'ghost', onclick: newConversation }),
  };
  els.thread = h('div', { class: 'thread' }, h('div', { class: 'thread-inner' }, els.earlier, els.messages));
  els.chat = h('div', { class: 'chat empty' },
    h('header', { class: 'chat-head' },
      ctx.orb ? null : h('div', { class: 'orb-box' }, canvas),
      h('div', { class: 'chat-heading' }, els.greeting, els.status),
      h('div', { class: 'suggestions' }, SUGGESTIONS.map(s => h('button', { class: 'chip-button', type: 'button', text: s, onclick: () => submit(s) }))),
      els.fresh),
    els.thread,
    h('div', { class: 'composer-box' }, els.chips, composer));
  section.append(els.chat);

  orb = ctx.orb ?? createOrb(canvas);
  // Drawn at the size it's shown: big while there's no conversation, small beside the heading once there is.
  if (!ctx.orb) new ResizeObserver(entries => orb.fit(entries.at(-1).contentRect.width)).observe(canvas);

  // Follow the conversation only while you're at its end; scrolling up to read stops that.
  els.thread.addEventListener('scroll', () => { stick = els.thread.scrollHeight - els.thread.scrollTop - els.thread.clientHeight < 60; }, { passive: true });
  new ResizeObserver(follow).observe(els.thread);  // the keyboard opening shrinks it: keep the end in view

  input.addEventListener('input', grow);
  input.addEventListener('keydown', e => {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && !touch) { e.preventDefault(); composer.requestSubmit(); }
  });
  // Tapping send mustn't take the focus from the box: on a phone that would drop the keyboard and jump the page.
  send.addEventListener('pointerdown', e => e.preventDefault());
  composer.addEventListener('submit', e => {
    e.preventDefault();
    if (!busy) submit(input.value);
    else if (e.submitter === send) stop();  // the button; Enter while Delta answers does nothing
  });

  attach.addEventListener('click', () => files.click());
  files.addEventListener('change', () => { const picked = [...files.files]; files.value = ''; addFiles(picked); });
  // A screenshot or copied picture pasted into the box comes along too.
  input.addEventListener('paste', e => {
    const pasted = [...(e.clipboardData?.files ?? [])];
    if (pasted.length) { e.preventDefault(); addFiles(pasted, 'pasted picture'); }
  });
  // Files dropped anywhere on the chat.
  els.chat.addEventListener('dragover', e => {
    if (!e.dataTransfer?.types?.includes('Files')) return;
    e.preventDefault();
    els.chat.classList.add('dropping');
  });
  els.chat.addEventListener('dragleave', e => { if (!els.chat.contains(e.relatedTarget)) els.chat.classList.remove('dropping'); });
  els.chat.addEventListener('drop', e => {
    els.chat.classList.remove('dropping');
    const dropped = [...(e.dataTransfer?.files ?? [])];
    if (dropped.length) { e.preventDefault(); addFiles(dropped); }
  });
}

// ---- attachments -------------------------------------------------------------------------------------

async function addFiles(list, unnamed) {
  for (const file of list) {
    if (attached.length + reading >= MAX_ATTACHMENTS) { toast(`${MAX_ATTACHMENTS} things at most in one message.`); return; }
    reading++;
    updateSend();
    try {
      // A pasted screenshot is called "image.png" by the browser: name it for what it is.
      const attachment = await readAttachment(file, unnamed && /^image\.\w+$/.test(file.name) ? unnamed : undefined);
      const size = attached.reduce((n, a) => n + (a.attachment.data?.length ?? 0), 0) + (attachment.data?.length ?? 0);
      if (size > MAX_TOTAL_DATA) { toast(`${attachment.name} won't fit in this message: send it on its own.`); continue; }
      const entry = { attachment };
      entry.chip = chipNode(entry, file);
      attached.push(entry);
      els.chips.append(entry.chip);
    } catch (e) {
      toast(e.message);
    } finally {
      reading--;
      els.chips.hidden = attached.length === 0;
      updateSend();
      follow();
    }
  }
}

/** What's going with the message: a thumbnail for pictures, the name, and a button to take it off. */
function chipNode(entry, file) {
  const a = entry.attachment;
  const preview = a.kind === 'image'
    ? h('img', { src: `data:image/jpeg;base64,${a.data}`, alt: '', attrs: { width: 36, height: 36 } })
    : h('span', { class: 'attachment-icon' }, icon(a.kind === 'pdf' ? 'notebook' : 'note', 20));
  const remove = h('button', { class: 'attachment-remove', type: 'button', attrs: { 'aria-label': `Remove ${a.name}`, title: 'Remove' },
    onclick: () => { attached.splice(attached.indexOf(entry), 1); entry.chip.remove(); els.chips.hidden = attached.length === 0; updateSend(); } },
    icon('close', 16));
  remove.addEventListener('pointerdown', e => e.preventDefault());
  return h('div', { class: 'attachment', attrs: { title: file.name || a.name } }, preview, h('span', { class: 'attachment-name', text: a.name }), remove);
}

function clearAttachments() {
  attached.length = 0;
  els.chips.replaceChildren();
  els.chips.hidden = true;
}

/** Send waits for files still being read. While Delta is answering it's Stop. */
function updateSend() {
  const label = busy ? 'Stop' : 'Send';
  if (els.send.title !== label) {
    els.send.replaceChildren(icon(busy ? 'stop' : 'send', 22));
    els.send.classList.toggle('stop', busy);
    els.send.title = label;
    els.send.setAttribute('aria-label', label);
  }
  els.send.disabled = busy ? answering.size === 0 : reading > 0;
  els.attach.disabled = busy;
}

/** Stop: Delta ends the answer (leaving the page doesn't: it's written either way). */
async function stop() {
  els.send.disabled = true;
  try {
    await Promise.all([...answering].map(id => api('POST', `/turns/${id}/stop`)));
  } catch (e) {
    if (!(e instanceof SignedOut)) toast(`Couldn't stop it: ${e.message}`);
    updateSend();
  }
}

export function show() {
  orb.start();
  if (new URLSearchParams(location.search).has('diag')) {
    import('./diag.js').then(d => d.startDiagnostics(orb, report => api('POST', '/diag', report).catch(() => {})));
  }
  if (!touch) els.input.focus({ preventScroll: true });
  // Coming back after a quiet half hour starts a fresh conversation, as the phone does.
  if (busy || (loaded && Date.now() - lastActivity < FRESH_AFTER_MS)) { follow(); return; }
  load();
}

export function hide() { orb.stop(); }

/** Asks this as if it were typed (what was said to the desktop app). False while Delta is still answering. */
export function ask(text) {
  if (busy) return false;
  submit(text);
  return true;
}

export const isBusy = () => busy;
export { stop };
export const focus = () => els?.input.focus({ preventScroll: true });

export function signedOut() { loaded = false; els?.messages.replaceChildren(); older = []; }

function setOrb(state, text) {
  orb.setState(state);
  els.status.textContent = text ?? (state === 'idle' && context.orb ? '' : state === 'idle' && name ? `Here for you, ${name}` : STATUS[state] ?? '');
}

function greeting() {
  const hour = new Date().getHours();
  const part = hour < 5 ? 'Hello' : hour < 12 ? 'Good morning' : hour < 18 ? 'Good afternoon' : 'Good evening';
  return name ? `${part}, ${name}` : part;
}

function setEmpty() {
  const empty = els.messages.childElementCount === 0;
  els.chat.classList.toggle('empty', empty);
  els.fresh.hidden = empty;
  els.earlier.hidden = noMore && older.length === 0;
}

// ---- loading the conversation -----------------------------------------------------------------------

async function load() {
  loaded = false;
  try {
    const page = await api('GET', '/thread?limit=100');
    name = page.name ?? '';
    els.greeting.textContent = greeting();
    for (const t of page.topics) topics.set(t.id, t);
    // As in the phone app: only the current conversation, the open topic, if its last message is under 30
    // minutes old. Otherwise the page starts fresh, and the first message files the old one away.
    const last = page.messages.at(-1);
    const open = last && !topics.get(last.topicId)?.ended;
    const recent = last && Date.now() - new Date(last.time) < FRESH_AFTER_MS;
    // Questions still being answered (asked here before a reload, or on another device), or cut off just now.
    const turns = page.turns ?? [];
    const current = open && (recent || turns.length) ? last.topicId : null;
    newTopicOnSend = !!open && current === null;
    const shown = page.messages.filter(m => m.topicId === current);
    older = page.messages.filter(m => m.topicId !== current);
    oldestId = page.messages[0]?.id ?? null;
    noMore = page.messages.length < 100;
    els.messages.replaceChildren(...shown.map(messageNode).filter(Boolean));
    loaded = true;
    lastActivity = last ? new Date(last.time).getTime() : 0;
    setOrb('idle');
    stick = true;
    for (const t of turns) showTurn(t);
    setEmpty();
    follow();
  } catch (e) {
    if (e instanceof SignedOut) return;
    setOrb('offline', e.message);
  }
}

/** A question without an answer yet: followed while Delta writes it, or with a way to ask again when it was cut off. */
function showTurn(t) {
  els.messages.append(userNode(t.text, t.created));
  const reply = deltaNode('');
  els.messages.append(reply.box);
  if (t.status === 'running') answerInto(reply, { turn: t.id }, t.text);
  else unanswered(reply, t.error ?? 'Delta was restarted before it finished this.', t.text);
}

function messageNode(m) {
  if (m.role === 'user') return userNode(m.text, m.time);
  if (m.role === 'assistant') return deltaNode(m.text, m.tools ?? [], m.time, m.cards).box;
  return null;
}

// ---- cards under a reply (packages, drafts, travel times) --------------------------------------------------------

export function cardsNode(cards) {
  const nodes = (cards ?? []).map(c => c.kind === 'package' ? packageSummary(c.data) : c.kind === 'draft' ? draftNode(c.data)
    : c.kind === 'route' ? routeNode(c.data)
    : c.kind === 'sealed' && c.data?.ref ? sealedNode(c.data.ref) : null).filter(Boolean);
  return nodes.length ? h('div', { class: 'reply-cards' }, nodes) : null;
}

/**
 * Workspace content (docs/sealing.md): Delta passed on only its ref; this browser fetches the ciphertext and decrypts it.
 * Delta's model never read it, and this page never sends it anywhere.
 */
function sealedNode(ref) {
  const workspace = ref.split(':')[0];
  const title = h('span', { class: 'item-title', text: 'Opening…' });
  const body = h('div', { class: 'sealed-body' });
  const box = h('div', { class: 'draft-card sealed-card' },
    h('div', { class: 'draft-head' }, icon('lock', 18), h('span', { class: 'item-sub', text: workspace }), title), body);
  seal.openRef(ref).then(item => {
    if (item.error) {
      // Why, what to do about it (or that there's nothing to do), and where.
      title.textContent = item.error;
      body.replaceChildren(...[item.help ? h('p', { class: 'hint', text: item.help }) : null,
        item.go ? h('a', { class: 'btn soft small', href: item.go.href, text: item.go.label }) : null].filter(Boolean));
      return;
    }
    title.textContent = item.title ?? seal.show(`[[${ref}]]`);
    if (item.body) renderText(body, item.body);
    for (const f of item.fields ?? []) body.append(h('div', { class: 'item-sub', text: `${f.label}: ${f.value}` }));
  });
  return box;
}

/** A reply Delta drafted: the text, Copy, and Open (Messages or the mail app, filled in). Delta never sends it. */
function draftNode(d) {
  const email = d.channel === 'email';
  const copy = button('Copy', { kind: 'soft small', onclick: async () => {
    try { await navigator.clipboard.writeText(d.text); toast('Copied.'); } catch { toast("Couldn't copy. Select the text instead."); }
  } });
  return h('div', { class: 'draft-card' },
    h('div', { class: 'draft-head' }, icon(email ? 'mail' : 'chat', 18),
      h('span', { class: 'item-title', text: `${email ? 'Email' : 'Text'} to ${d.person}` }),
      d.to ? h('span', { class: 'item-sub', text: d.to }) : null),
    d.subject ? h('div', { class: 'item-sub', text: `Subject: ${d.subject}` }) : null,
    h('div', { class: 'draft-text', text: d.text }),
    d.note ? h('p', { class: 'hint', text: d.note }) : null,
    h('div', { class: 'draft-actions' }, copy,
      d.openUrl ? h('a', { class: 'btn primary small', href: d.openUrl, text: email ? 'Open in mail' : 'Open in Messages' }) : null,
      d.threadUrl ? h('a', { class: 'btn ghost small', href: d.threadUrl, text: 'Their email', attrs: { target: '_blank', rel: 'noopener' } }) : null));
}

const ways = { drive: 'car', walk: 'walk', transit: 'train' };

/**
 * The map of the way there, asked for once the card is on screen: Google's pictures may not be kept, so each showing asks for
 * its own. Shown whole, with Google's name on it. Without one the card is as it was; a key that needs something says what.
 */
function routeMap(r) {
  const img = h('img', { alt: `Map of the way from ${r.from} to ${r.title}`, attrs: { width: 640, height: 280 } });
  const box = h('a', { class: 'route-map', href: r.url, attrs: { target: '_blank', rel: 'noopener' } }, img);
  const seen = new IntersectionObserver(async entries => {
    if (!entries.some(e => e.isIntersecting)) return;
    seen.disconnect();
    try {
      const { image, note } = await api('POST', '/route-map', r.map);
      if (image) { img.src = `data:image/png;base64,${image}`; box.classList.add('ready'); }
      else if (note) box.replaceWith(h('p', { class: 'hint', text: note }));
      else box.remove();
    } catch { box.remove(); }
  }, { rootMargin: '200px' });
  seen.observe(box);
  return box;
}

/** How long it takes to get somewhere: the map, the time, the traffic, when to leave, the other ways, and the way there in Google Maps. */
function routeNode(r) {
  return h('div', { class: 'draft-card route-card' },
    r.map ? routeMap(r) : null,
    h('div', { class: 'route-head' },
      h('span', { class: `package-icon tone-${r.tone}` }, icon(ways[r.mode] ?? 'car', 20)),
      h('div', { class: 'route-place' },
        h('span', { class: 'item-title', text: r.title }),
        r.address ? h('span', { class: 'item-sub clamp', text: r.address }) : null,
        h('span', { class: 'item-sub', text: `From ${r.from}` }))),
    h('div', { class: 'route-time' },
      h('span', { class: 'route-duration', text: r.duration }),
      r.chip ? h('span', { class: `chip tone-${r.tone}`, text: r.chip }) : null),
    h('div', { class: `route-timing${r.late ? ' late' : ''}`, text: r.timing }),
    r.detail ? h('div', { class: 'item-sub wrap', text: r.detail }) : null,
    r.others?.length ? h('div', { class: 'route-others' }, r.others.map(o => h('div', { class: 'route-other' },
      icon(ways[o.mode] ?? 'car', 16), h('span', { class: 'route-way', text: o.text }),
      h('span', { class: 'item-sub', text: o.detail }), h('span', { class: 'route-other-time', text: o.duration })))) : null,
    h('div', { class: 'draft-actions route-foot' },
      h('a', { class: 'btn primary small', href: r.url, text: 'Open in Google Maps', attrs: { target: '_blank', rel: 'noopener' } }),
      h('span', { class: 'hint', text: r.asOf })));
}

/** One earlier conversation at a time, above what's shown, keeping your place. */
async function showEarlier() {
  if (older.length === 0 && !noMore && oldestId !== null) {
    els.earlier.disabled = true;
    try {
      const page = await api('GET', `/thread?limit=100&before=${oldestId}`);
      for (const t of page.topics) topics.set(t.id, t);
      older = page.messages;
      oldestId = page.messages[0]?.id ?? oldestId;
      noMore = page.messages.length < 100;
    } catch (e) {
      if (!(e instanceof SignedOut)) toast(`Couldn't load earlier messages: ${e.message}`);
      return;
    } finally {
      els.earlier.disabled = false;
    }
  }
  if (older.length === 0) { noMore = true; setEmpty(); return; }
  const topicId = older.at(-1).topicId;
  let start = older.length - 1;
  while (start > 0 && older[start - 1].topicId === topicId) start--;
  const group = older.splice(start);
  const topic = topics.get(topicId);
  const before = els.thread.scrollHeight;
  els.messages.prepend(
    h('div', { class: 'topic-mark' }, h('span', { text: topic?.title || 'Earlier' }), h('span', { class: 'hint', text: day(group[0].time) })),
    ...group.map(messageNode).filter(Boolean));
  els.thread.scrollTop += els.thread.scrollHeight - before;
  setEmpty();
  els.chat.classList.remove('empty');
}

async function newConversation() {
  if (busy) return;
  try {
    await api('POST', '/topic/new');
    els.messages.replaceChildren();
    newTopicOnSend = false;
    older = []; noMore = false;
    oldestId = null;
    setEmpty();
    setOrb('idle');
    toast('Filed the last conversation away in the Notebook.');
    load();
  } catch (e) {
    if (!(e instanceof SignedOut)) toast(`Couldn't start a new conversation: ${e.message}`);
  }
}

// ---- drawing messages ---------------------------------------------------------------------------------

function follow() {
  if (stick && els) els.thread.scrollTop = els.thread.scrollHeight;
}

export function userNode(text, time) {
  return h('div', { class: 'msg user', attrs: { title: time ? when(time) : null } }, text);
}

export function deltaNode(text, tools = [], time, cards = []) {
  const body = h('div', { class: 'body' });
  const box = h('div', { class: 'msg delta' }, body);
  renderText(body, text);
  const shown = cardsNode(cards);
  if (shown) box.append(shown);
  if (tools.length || time) box.append(meta(tools, time));
  return { box, body };
}

export function meta(tools, time) {
  return h('div', { class: 'meta' },
    tools.map(t => h('span', { class: 'chip', text: t.replaceAll('_', ' ') })),
    time ? h('span', { text: when(time) }) : null);
}

/** Delta's replies: paragraphs, lists, **bold** and links, built as DOM nodes (never HTML from the reply). */
export function renderText(target, text) {
  // Refs to workspace content ([[work:T12]]) show their decrypted title once opened, a placeholder until then.
  if (seal.unopened(text).length) seal.openAll(text, () => renderText(target, text));
  text = seal.show(text);
  target.replaceChildren();
  let list = null, para = null;
  for (const line of (text ?? '').split('\n')) {
    const item = line.match(/^\s*(?:[-•*]|\d+\.)\s+(.*)$/);
    if (item) {
      para = null;
      list ??= target.appendChild(h('ul'));
      list.append(inline(h('li'), item[1]));
    } else if (line.trim() === '') {
      list = null; para = null;
    } else {
      list = null;
      const heading = line.match(/^#{1,4}\s+(.*)$/);
      if (heading) { para = null; target.append(inline(h('p', { class: 'heading' }), heading[1])); continue; }
      if (para) para.append(h('br'));
      else para = target.appendChild(h('p'));
      inline(para, line);
    }
  }
  return target;
}

function inline(node, text) {
  for (const part of text.split(/(\*\*[^*]+\*\*|https?:\/\/[^\s<>()]+[^\s<>().,;:!?'"])/)) {
    if (/^\*\*[^*]+\*\*$/.test(part)) node.append(h('strong', { text: part.slice(2, -2) }));
    else if (/^https?:\/\//.test(part)) node.append(h('a', { href: part, target: '_blank', rel: 'noopener noreferrer', text: part.replace(/^https?:\/\/(www\.)?/, '') }));
    else if (part) node.append(part);
  }
  return node;
}

function grow() {
  const input = els.input;
  input.style.height = 'auto';
  input.style.height = `${Math.min(input.scrollHeight, 168)}px`;
}

// ---- asking ---------------------------------------------------------------------------------------------

async function submit(raw) {
  const text = raw.trim();
  if ((!text && attached.length === 0) || busy || reading > 0) return;
  const attachments = attached.map(a => a.attachment);
  els.input.value = '';
  grow();
  clearAttachments();
  // As Delta keeps it in the conversation (DeltaAgent.UserContent), so it reads the same after a reload.
  els.messages.append(userNode((text || "What's this?") + (attachments.length ? `\n📎 ${attachments.map(a => a.name).join(', ')}` : '')));
  const reply = deltaNode('');
  els.messages.append(reply.box);
  setEmpty();
  stick = true;
  await answerInto(reply, { ask: { text, source: context.source ?? 'web', attachments: attachments.length ? attachments : null } }, attachments.length ? null : text);
}

/**
 * Asks (what.ask) or follows (what.turn) in the main conversation, drawing the reply as it's written, and settles the page
 * around it. again: the question's words, for "Ask again" (null when they aren't all of it: files went along).
 */
async function answerInto(reply, what, again) {
  busy = true;
  updateSend();
  reply.body.classList.add('typing');
  follow();
  setOrb('thinking');
  let turn = null;
  try {
    if (what.ask && newTopicOnSend) {
      newTopicOnSend = false;
      await api('POST', '/topic/new');  // Delta files the old conversation away first
    }
    const done = await streamAnswer(what, reply, follow, {
      turn: id => { turn = id; answering.add(id); updateSend(); },
      text: () => { if (orb.state !== 'speaking') setOrb('speaking'); orb.piece?.(); },
      tool: name => setOrb('thinking', `Checking ${String(name).replaceAll('_', ' ')}…`),
      lost: () => setOrb('offline', 'Reconnecting…'),
      back: () => setOrb('thinking'),
    });
    lastActivity = Date.now();
    reply.body.classList.remove('typing');
    renderText(reply.body, done.reply);
    const tools = done.tools ?? [];
    const cards = cardsNode(done.cards);
    if (cards) reply.box.append(cards);
    reply.box.append(meta(tools, new Date().toISOString()));
    // It asked you something back: only the desktop app's Delta has a shape for that.
    setOrb(orb.asks && /\?[\s*_)"”]*$/.test(done.reply) ? 'asking' : tools.length ? 'happy' : 'idle');
    if (tools.length) context.refreshBadge?.();  // it may have added or closed a loop
  } catch (err) {
    reply.body.classList.remove('typing');
    if (err instanceof SignedOut) return;
    if (err instanceof Unanswered && err.status === 'stopped') {
      lastActivity = Date.now();
      renderText(reply.body, 'Stopped.');
      setOrb('idle');
    } else {
      unanswered(reply, err.message, err instanceof Unanswered ? again : null);
      setOrb('error');
    }
  } finally {
    if (turn !== null) answering.delete(turn);
    busy = answering.size > 0;  // another one asked meanwhile may still be going
    updateSend();
    follow();
  }
}

/** Why there's no answer, and "Ask again" when Delta ended it (the same words, as a new question). */
function unanswered(reply, why, again) {
  renderText(reply.body, why);
  reply.box.classList.add('failed');
  if (again) reply.box.append(h('div', {}, button('Ask again', { kind: 'soft small', onclick: () => submit(again) })));
}

/** Asks in a notice's own chat (notice-chat.js), as streamAnswer. */
export const streamAsk = (ask, reply, scrolled, on) => streamAnswer({ ask }, reply, scrolled, on);

/**
 * An answer as Delta writes it (answer.js: it survives a lost connection), drawn into reply.body at most once a frame, then
 * scrolled() keeps it in view. Resolves with the finished answer. on: turn, text, tool, lost and back, for what's around it.
 */
async function streamAnswer(what, reply, scrolled = () => {}, on = {}) {
  let written = '', frame = 0;
  // Text arrives a few words at a time: draw what's there once per frame, not once per piece.
  const draw = () => {
    frame = 0;
    reply.body.classList.remove('typing');
    renderText(reply.body, written);
    scrolled();
  };
  try {
    return await followAnswer({
      ...what,
      refused: signedOutNow,
      on: {
        ...on,
        text: piece => { written += piece; on.text?.(); frame ||= requestAnimationFrame(draw); },
        reset: () => {
          written = '';
          cancelAnimationFrame(frame); frame = 0;
          reply.body.replaceChildren();
          reply.body.classList.add('typing');
        },
      },
    });
  } finally {
    cancelAnimationFrame(frame);
  }
}
