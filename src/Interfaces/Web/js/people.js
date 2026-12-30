// Settings → People (docs/architecture/household.md): who else has a Delta on this server, for whoever runs it. Adding
// someone, their limit, and removing them are requests to Delta Host that this browser signs. The invitation is made here,
// and only its hash leaves, so nobody on the server has the link. How much someone used shows; never what for.
import { api, h, icon, button, toast, attempt, confirmDialog, dialog, field, placeholder, SignedOut } from './ui.js';
import * as seal from './seal.js';

let root, approved = false, shown = 0;

const card = (title, ...children) => h('section', { class: 'card' }, h('h2', { text: title }), ...children);
const pill = (text, tone) => h('span', { class: `pill ${tone}`, text });
const tokens = n => n.toLocaleString();
const LIMIT = 1000000;  // what a new person's limit starts at

export function mount(section) { root = section; }

export async function show() {
  const mine = ++shown;
  if (!root.childElementCount) placeholder(root, 'Loading…');
  try {
    const [found, st] = await Promise.all([api('GET', '/install/people'), seal.status().catch(() => null)]);
    if (mine === shown) draw(found, st);
  } catch (e) {
    if (mine === shown && !(e instanceof SignedOut)) placeholder(root, `Couldn't load it: ${e.message}`, 'bad');
  }
}

function draw({ hostRunning, people }, st) {
  approved = !!st?.approved && hostRunning;
  const why = !hostRunning ? 'Delta Host isn’t running on this server, and it’s what adds and removes people. install-service.ps1 installs it.'
    : !approved ? 'Read only: approve this browser (Devices → Encryption) to add people or change these.' : null;
  root.replaceChildren(card('On this server',
    h('p', { class: 'hint', text: 'Each person gets a Delta of their own: their chats, what it learns and their settings are theirs, and you can’t see them. They use this server’s address, the same apps, and your Claude key.' }),
    why ? h('p', { class: 'hint tone-warn', text: why }) : null,
    h('div', { class: 'rows' }, people.length ? people.map(p => personRow(p, people.length === 1)) : h('p', { class: 'secondary', text: 'Only you, so far.' })),
    h('div', {}, button('Add someone', { icon: 'add', kind: 'primary', disabled: !approved, onclick: () => { add(people); } }))));
}

function state(p) {
  if (p.state && p.state !== 'running') return [p.state === 'missing' ? 'Not installed' : p.state[0].toUpperCase() + p.state.slice(1), 'warn'];
  if (!p.answers) return ['Not answering', 'warn'];
  return p.joined ? ['Running', 'ok'] : ['Hasn’t joined yet', 'off'];
}

function personRow(p, last) {
  const limit = p.dailyTokens;
  const used = limit === 0 ? 'Claude is off for them (a limit of 0)' : p.answers ? `${tokens(p.usedToday)}${limit != null ? ` of ${tokens(limit)}` : ''} tokens today${limit == null ? ', no limit' : ''}`
    : limit != null ? `limit ${tokens(limit)} tokens a day` : 'no limit';
  const over = p.answers && limit > 0 && p.usedToday >= limit;
  return h('div', { class: 'row' },
    h('span', { class: 'row-icon' }, icon('person', 20)),
    h('div', { class: 'text' }, h('div', { class: 'title', text: p.name }),
      h('div', { class: 'sub', text: `${p.id} · ${used}${over ? ' · paused until midnight' : ''}` })),
    h('div', { class: 'row-actions' }, pill(...state(p)),
      ...(approved ? [
        p.answers && !p.joined ? button('New invitation', { kind: 'soft small', onclick: () => invite(p) }) : null,
        button('Limit', { kind: 'soft small', onclick: () => { changeLimit(p); } }),
        button('Remove', { kind: 'soft small', onclick: () => remove(p, last) }),
      ].filter(Boolean) : [])));
}

/** A new invitation's text, and what Delta Host is told of it. */
async function newInvitation(id) {
  const hex = bytes => Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
  const invitation = `${id}.${hex(crypto.getRandomValues(new Uint8Array(24)))}`;
  return { invitation, hash: hex(new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(invitation)))) };
}

const limitInput = value => h('input', { type: 'number', min: 0, step: 100000, value: value ?? '', placeholder: 'No limit' });

/** What was typed: a whole number, null for no limit; undefined when it's neither. */
function limitOf(input) {
  if (input.validity.badInput) return undefined;
  const text = input.value.trim();
  const n = Number(text);
  return text === '' ? null : Number.isSafeInteger(n) && n >= 0 ? n : undefined;
}
const BAD_LIMIT = 'The limit is a whole number of tokens, or empty for none.';
const LIMIT_HINT = 'Chat and what their Delta does by itself, together, on your Claude key. Past it, Claude pauses for them until midnight. Empty for no limit.';

async function add(people) {
  const name = h('input', { maxLength: 40, autocomplete: 'off', placeholder: 'Robin' });
  const id = h('input', { maxLength: 20, autocomplete: 'off', attrs: { autocapitalize: 'off', spellcheck: 'false' } });
  const limit = limitInput(LIMIT);
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  let typed = false;
  id.addEventListener('input', () => { typed = true; });
  name.addEventListener('input', () => {
    if (!typed) id.value = name.value.normalize('NFD').toLowerCase().replace(/[^a-z0-9]/g, '').replace(/^[0-9]+/, '').slice(0, 20);
  });
  const made = await dialog({
    title: 'Add someone',
    body: [
      field('Their name', name),
      field('A short id for them', id, { hint: 'Lowercase letters and digits. It names their folder and service on this server, and can’t be changed later.' }),
      field('Daily limit (tokens)', limit, { hint: LIMIT_HINT }),
      people.length ? null : h('p', { class: 'hint', text: 'Adding the first person restarts Delta once: it’s away for about a minute, and everyone stays signed in.' }),
      status,
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => null },
      { label: 'Add', kind: 'primary', onclick: async () => {
        const title = name.value.trim(), who = id.value.trim(), dailyTokens = limitOf(limit);
        status.textContent = !title ? 'What are they called?'
          : !/^[a-z][a-z0-9]{0,19}$/.test(who) ? 'The id starts with a letter, and has only lowercase letters and digits.'
            : people.some(p => p.id === who) ? `${who} is here already: choose another id.`
              : dailyTokens === undefined ? BAD_LIMIT : '';
        if (status.textContent) return false;
        status.textContent = `Setting up ${title}’s Delta…`;
        try {
          const { invitation, hash } = await newInvitation(who);
          await seal.askHost('add-person', who, { title, invitation: hash, ...(dailyTokens === null ? {} : { dailyTokens }) });
          return { name: title, invitation };
        } catch (e) {
          if (!(e instanceof SignedOut)) status.textContent = e.message;
          return false;
        }
      } },
    ],
  });
  show();
  if (made) await showLink(made.name, made.invitation);
}

async function invite(p) {
  let made;
  if (!await attempt("Couldn't make an invitation", async () => {
    made = await newInvitation(p.id);
    await seal.askHost('invite-person', p.id, { invitation: made.hash });
  })) return;
  showLink(p.name, made.invitation);
}

function showLink(name, invitation) {
  const link = `${location.origin}/#join/${invitation}`;
  const here = ['localhost', '127.0.0.1', '[::1]'].includes(location.hostname);
  return dialog({
    title: `${name}’s invitation`,
    body: [
      h('p', { class: 'secondary', text: `Give ${name} this link. Opened in their browser, it lets them choose a username and password. It works once, for 3 days, and shows only now: whoever has it can take their place, so send it privately.` }),
      h('div', { class: 'code' }, h('code', { class: 'command', text: link })),
      here ? h('p', { class: 'hint tone-warn', text: 'This link only works on this computer: you’re at Delta by its local address. For another device, put the address that device uses for Delta in place of the part before “/#join”.' }) : null,
    ].filter(Boolean),
    actions: [
      { label: 'Copy the link', kind: 'soft', onclick: async () => {
        try { await navigator.clipboard.writeText(link); toast('Copied.'); } catch { toast("Couldn't copy. Select the link instead."); }
        return false;
      } },
      { label: 'Done', kind: 'primary', onclick: () => true },
    ],
  });
}

async function changeLimit(p) {
  const limit = limitInput(p.dailyTokens);
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const saved = await dialog({
    title: `${p.name}’s daily limit`,
    body: [field('Tokens a day', limit, { hint: LIMIT_HINT }), status],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => null },
      { label: 'Save', kind: 'primary', onclick: async () => {
        const dailyTokens = limitOf(limit);
        if (dailyTokens === undefined) { status.textContent = BAD_LIMIT; return false; }
        status.textContent = 'Saving…';
        try { await seal.askHost('limit-person', p.id, dailyTokens === null ? {} : { dailyTokens }); return true; }
        catch (e) { if (!(e instanceof SignedOut)) status.textContent = e.message; return false; }
      } },
    ],
  });
  if (saved) { toast('Saved.'); show(); }
}

async function remove(p, last) {
  const ok = await confirmDialog(`Remove ${p.name}?`,
    `Their Delta stops, and all their devices and browsers are signed out. What it had is kept on the server, where only an administrator can open it. Adding ${p.name} again starts them fresh.${last ? ' Delta restarts once, and is away for about a minute.' : ''}`,
    { ok: 'Remove', danger: true });
  if (!ok) return;
  toast(`Removing ${p.name}…`);
  if (await attempt(`Couldn't remove ${p.name}`, () => seal.askHost('remove-person', p.id))) toast(`${p.name} is removed.`);
  show();
}
