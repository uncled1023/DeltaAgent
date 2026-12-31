// Settings → People (docs/architecture/household.md): who else has a Delta on this server, for whoever runs it. Adding
// someone, their limit, and removing them are requests to Delta Host that this browser signs. The invitation is made here,
// and only its hash leaves, so nobody on the server has the link. How much someone used shows; never what for.
import { api, workspaceTitle, h, icon, button, toast, attempt, confirmDialog, dialog, field, placeholder, SignedOut } from './ui.js';
import * as seal from './seal.js';

let root, approved = false, shown = 0;
/** The house's workspace, when it has one of its own: { name, title, settings, open, print }. */
let house = null;

// What of the house may be shared (MemberAccess.Areas), and what a new person starts with: what a household shares anyway.
const AREAS = [
  ['home', 'Home control', 'Lights, plugs, TVs, the thermostat, who’s home', 'change'],
  ['locks', 'Locks and doors', 'Locks, garage and covers, and whatever else a guest may not touch. Needs home control too', 'off'],
  ['shopping', 'Shopping', 'The shopping list, and packages', 'change'],
  ['lists', 'Lists', 'Lists, to-dos, notes and facts about the house', 'change'],
  ['calendars', 'Calendars', 'Calendars, bookings and trips, and the birthdays others share', 'off'],
  ['money', 'Money', 'Spending, budgets and cards', 'off'],
];
const LEVELS = [['off', 'Off'], ['see', 'See'], ['change', 'See and change']];
const RANK = { see: 1, change: 2 };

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
    const found2 = await findHouse(found.house, st).catch(() => null);
    if (mine !== shown) return;
    house = found2;
    draw(found, st);
  } catch (e) {
    if (mine === shown && !(e instanceof SignedOut)) placeholder(root, `Couldn't load it: ${e.message}`, 'bad');
  }
}

async function findHouse(name, st) {
  if (!name) return null;
  const w = (await api('GET', '/workspaces')).find(x => x.name === name);
  if (!w) return null;
  const settings = JSON.parse(w.settings || '{}');
  return { name, title: workspaceTitle(name), settings, open: settings.out === 'full', print: st?.approved ? await seal.trustedFingerprint(name) : null };
}

/** What somebody may do at home now: { area: level }, without the ones that are off. */
const levelsOf = id => Object.fromEntries(Object.entries(house?.settings.members?.[id] ?? {}).filter(([, l]) => l !== 'off'));

/** Signs what somebody may do in the house's settings; null: nothing, and they aren't in them. The rest stays as it is now. */
async function saveLevels(id, levels) {
  const now = await findHouse(house.name, null);
  if (!now) throw new Error(`${house.title} isn’t here any more.`);
  const { [id]: _, ...others } = now.settings.members ?? {};
  await seal.saveWorkspaceSettings(now.name, { ...now.settings, members: levels ? { ...others, [id]: levels } : others });
}

function areaPicker(levels) {
  const rows = AREAS.map(([area, title, hint]) => {
    const select = h('select', {}, LEVELS.map(([v, text]) => h('option', { value: v, text })));
    select.value = levels[area] in RANK ? levels[area] : 'off';
    return { area, select, field: field(title, select, { hint }) };
  });
  const pick = area => rows.find(r => r.area === area).select;
  // The locks go only as far as home control does (the workspace holds them to that whatever is saved): shown as it is.
  const together = changed => {
    const [home, locks] = [pick('home'), pick('locks')];
    if ((RANK[locks.value] ?? 0) <= (RANK[home.value] ?? 0)) return;
    if (changed === 'locks') home.value = locks.value; else locks.value = home.value;
  };
  together('home');
  for (const area of ['home', 'locks']) pick(area).addEventListener('change', () => together(area));
  return {
    nodes: rows.map(r => r.field),
    value: () => Object.fromEntries(rows.filter(r => r.select.value !== 'off').map(r => [r.area, r.select.value])),
  };
}

/** Why the house can't be shared now; null when it can. */
const cantShare = () => !house ? 'To share the house, give it a workspace of its own first (Settings → Delta → Where things go).'
  : !house.open ? `To share ${house.title}, set it to Open first (its Privacy tab): each person’s Delta reads it.`
    : !house.print ? `To share ${house.title}, approve it on this browser first (its page).` : null;

function draw({ hostRunning, people }, st) {
  approved = !!st?.approved && hostRunning;
  const why = !hostRunning ? 'Delta Host isn’t running on this server, and it’s what adds and removes people. install-service.ps1 installs it.'
    : !approved ? 'Read only: approve this browser (Devices → Encryption) to add people or change these.' : null;
  root.replaceChildren(card('On this server',
    h('p', { class: 'hint', text: 'Each person gets a Delta of their own: their chats, what it learns and their settings are theirs, and you can’t see them. They use this server’s address, the same apps, and your Claude key.' }),
    why ? h('p', { class: 'hint tone-warn', text: why }) : null,
    people.length && cantShare() ? h('p', { class: 'hint', text: cantShare() }) : null,
    h('div', { class: 'rows' }, people.length ? people.map(p => personRow(p, people.length === 1)) : h('p', { class: 'secondary', text: 'Only you, so far.' })),
    h('div', {}, button('Add someone', { icon: 'add', kind: 'primary', disabled: !approved, onclick: () => { add(people); } }))));
}

function state(p) {
  if (p.state && p.state !== 'running') return [p.state === 'missing' ? 'Not installed' : p.state[0].toUpperCase() + p.state.slice(1), 'warn'];
  if (!p.answers) return ['Not answering', 'warn'];
  return p.joined ? ['Running', 'ok'] : ['Hasn’t joined yet', 'off'];
}

/** What of the house they have, in words. */
function atHome(p) {
  if (!house) return null;
  const levels = levelsOf(p.id);
  const parts = AREAS.filter(([a]) => levels[a]).map(([a, title]) => `${title.toLowerCase()}${levels[a] === 'see' ? ' (see only)' : ''}`);
  if (!parts.length) return `${house.title}: nothing shared`;
  return `${house.title}: ${parts.join(', ')}${p.household?.connected ? '' : p.household?.problem ? ` · couldn’t connect: ${p.household.problem}` : ' · not connected yet'}`;
}

function personRow(p, last) {
  const limit = p.dailyTokens;
  const used = limit === 0 ? 'Claude is off for them (a limit of 0)' : p.answers ? `${tokens(p.usedToday)}${limit != null ? ` of ${tokens(limit)}` : ''} tokens today${limit == null ? ', no limit' : ''}`
    : limit != null ? `limit ${tokens(limit)} tokens a day` : 'no limit';
  const over = p.answers && limit > 0 && p.usedToday >= limit;
  return h('div', { class: 'row' },
    h('span', { class: 'row-icon' }, icon('person', 20)),
    h('div', { class: 'text' }, h('div', { class: 'title', text: p.name }),
      h('div', { class: 'sub', text: `${p.id} · ${used}${over ? ' · paused until midnight' : ''}` }),
      house ? h('div', { class: 'sub', text: atHome(p) }) : null),
    h('div', { class: 'row-actions' }, pill(...state(p)),
      ...(approved ? [
        p.answers && !p.joined ? button('New invitation', { kind: 'soft small', onclick: () => invite(p) }) : null,
        cantShare() ? null : button(house.title, { kind: 'soft small', onclick: () => { changeLevels(p); } }),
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
  const home = cantShare() ? null : areaPicker(Object.fromEntries(AREAS.map(([a, , , first]) => [a, first])));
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
      ...(home ? [h('h3', { class: 'label', text: `What they may do in ${house.title}` }), ...home.nodes] : [h('p', { class: 'hint', text: cantShare() })]),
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
          // After they're added, so nobody who isn't is in the settings; and always, over what someone before had under that id.
          let unsaved = null;
          const levels = home?.value() ?? {};
          if (house && (home || house.settings.members?.[who])) {
            await saveLevels(who, Object.keys(levels).length ? levels : null).catch(e => { unsaved = e.message; });
          }
          return { name: title, invitation, unsaved, shared: !unsaved && Object.keys(levels).length > 0 };
        } catch (e) {
          if (!(e instanceof SignedOut)) status.textContent = e.message;
          return false;
        }
      } },
    ],
  });
  show();
  if (made?.unsaved) toast(`${made.name} is added, but what they may do in ${house.title} couldn't be saved: ${made.unsaved}`);
  if (made) await showLink(made.name, made.invitation, made.shared);
}

async function invite(p) {
  let made;
  if (!await attempt("Couldn't make an invitation", async () => {
    made = await newInvitation(p.id);
    await seal.askHost('invite-person', p.id, { invitation: made.hash });
  })) return;
  showLink(p.name, made.invitation, Object.keys(levelsOf(p.id)).length > 0);
}

/** shared: the link also says which workspace is the house's, by its fingerprint, so their browser connects only that one. */
function showLink(name, invitation, shared) {
  const link = `${location.origin}/#join/${invitation}${shared && house?.print ? `/${house.name}/${house.print.replaceAll(/[^0-9a-z]/gi, '')}` : ''}`;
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

async function changeLevels(p) {
  const home = areaPicker(levelsOf(p.id));
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const saved = await dialog({
    title: `${p.name} in ${house.title}`,
    body: [
      h('p', { class: 'hint', text: `${house.title} itself holds ${p.name}’s Delta to this. Something turned off is taken back from it, but not what ${p.name} already saw.` }),
      ...home.nodes,
      p.household?.connected ? null : h('p', { class: 'hint', text: `${p.name} may be asked to compare ${house.title}’s fingerprint: ${house.print}` }),
      status,
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => null },
      { label: 'Save', kind: 'primary', onclick: async () => {
        const levels = home.value();
        status.textContent = 'Saving…';
        try { await saveLevels(p.id, Object.keys(levels).length ? levels : null); return true; }
        catch (e) { if (!(e instanceof SignedOut)) status.textContent = e.message; return false; }
      } },
    ],
  });
  if (saved) { toast('Saved.'); show(); }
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
  // What they may do goes with them: someone added later under the same id starts with nothing of theirs.
  if (house?.settings.members?.[p.id] && !await attempt(`Couldn't take back what ${p.name} may do in ${house.title}`, () => saveLevels(p.id, null))) return;
  if (await attempt(`Couldn't remove ${p.name}`, () => seal.askHost('remove-person', p.id))) toast(`${p.name} is removed.`);
  show();
}
