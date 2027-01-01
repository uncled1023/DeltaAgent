// Settings → Your household (docs/architecture/household.md): whether Delta is for one person or a household, and who else has a
// Delta on this server, for whoever runs it. Adding
// someone, their limit, and removing them are requests to Delta Host that this browser signs. The invitation is made here,
// and only its hash leaves, so nobody on the server has the link. How much someone used shows; never what for.
import { api, and, workspaceTitle, h, icon, button, toast, attempt, confirmDialog, dialog, field, placeholder, SignedOut } from './ui.js';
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
const USUAL = Object.fromEntries(AREAS.map(([a, , , first]) => [a, first]));

export function mount(section) { root = section; }

export async function show() {
  const mine = ++shown;
  if (!root.childElementCount) placeholder(root, 'Loading…');
  try {
    const [[found, st], progress] = await Promise.all([load(), api('GET', '/setup/progress')]);
    if (mine !== shown) return;
    draw(found, st, progress);
  } catch (e) {
    if (mine === shown && !(e instanceof SignedOut)) placeholder(root, `Couldn't load it: ${e.message}`, 'bad');
  }
}

async function load() {
  const [found, st] = await Promise.all([api('GET', '/install/people'), seal.status().catch(() => null)]);
  house = await findHouse(found.house, st).catch(() => null);
  approved = !!st?.approved && found.hostRunning;
  return [found, st];
}

/** After something changed here: whoever shows the list draws it again (the guide, while it does). */
let again = null;
const changed = () => again ? again() : show();

/** In the set up guide: who's in the household, and adding someone. How many there are. */
export async function family(box, redraw) {
  const [{ hostRunning, people }] = await load();
  again = () => { if (box.isConnected) return redraw(); again = null; };
  const why = !hostRunning ? NO_HOST : !approved ? 'Do the recovery key step first.' : cantShare();
  box.replaceChildren(...[h('div', { class: 'rows' }, you(), people.map(p => personRow(p, people.length === 1))),
    why ? h('p', { class: 'hint tone-warn', text: why }) : null,
    h('div', {}, button('Add someone', { icon: 'add', kind: 'primary', disabled: !!why, onclick: () => { add(people); } }))].filter(Boolean));
  return people.length;
}

/** On Settings' first page: which of the two this Delta is, at a glance. */
export async function glance(box) {
  const [{ people }, { usedBy }] = await Promise.all([api('GET', '/install/people'), api('GET', '/setup/progress')]);
  const home = usedBy === 'household' || people.length > 0;
  box.replaceChildren(h('a', { class: 'card guide-more', href: '#settings/people' }, h('div', { class: 'row' },
    h('span', { class: 'row-icon' }, icon(home ? 'home' : 'person', 20)),
    h('div', { class: 'text' }, h('div', { class: 'title', text: home ? 'Your household' : 'Just you' }),
      h('div', { class: 'sub', text: !home ? 'Live with someone? Share the home, and give them a Delta of their own.'
        : people.length ? `You and ${and(people.map(p => p.name))}` : 'Only you, so far.' })),
    icon('chevron', 20))));
}

const NO_HOST = 'Delta’s helper (Delta Host) isn’t running on the computer Delta is installed on. Restart that computer, or run Delta Setup there again.';
const you = () => h('div', { class: 'row' }, h('span', { class: 'row-icon' }, icon('person', 20)),
  h('div', { class: 'text' }, h('div', { class: 'title', text: 'You' }), h('div', { class: 'sub', text: 'You look after this Delta: you invite people and choose what they can use.' })));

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
const cantShare = () => !house ? 'The home’s shared space isn’t set up yet: the set up guide does it.'
  : !house.open ? `${house.title} is set to keep things from Delta. Choose Open on its Privacy page to share it.`
    : !house.print ? `${house.title} isn’t approved yet: approve it on its page to share it.` : null;

/** To the guide, as a household's from now on. */
const setUpHousehold = async () => {
  if (await attempt("Couldn't save it", () => api('PUT', '/delta/settings', { usedBy: 'household' }))) location.hash = '#settings/setup';
};

function draw({ hostRunning, people }, st, progress) {
  again = null;
  const household = progress.usedBy === 'household' || people.length > 0;
  const why = !hostRunning ? NO_HOST : !approved ? 'This browser can only look. To change things here, let it in first (Settings → Set up guide).' : null;
  if (!household) {
    root.replaceChildren(card('Delta is just for you',
      h('p', { class: 'secondary', text: 'Live with someone? Turn this into a household:' }),
      h('ul', { class: 'guide-list' },
        h('li', { text: 'You share the home: the shopping list, to-dos, the lights, and whatever else you choose.' }),
        h('li', { text: 'Everyone has their own Delta. Their chats and what it learns about them are private, and so are yours.' }),
        h('li', { text: 'You decide what each person can use.' })),
      h('div', {}, button('Set up a household', { icon: 'home', kind: 'primary', onclick: setUpHousehold }))));
    return;
  }
  root.replaceChildren(...[
    !house || cantShare() ? card('Finish setting up your household', h('p', { class: 'secondary', text: cantShare() }),
      house ? h('div', {}, h('a', { class: 'btn primary', href: `#settings/workspace/${encodeURIComponent(house.name)}${house.open ? '' : '/privacy'}`, text: `Open ${house.title}` }))
        : h('div', { class: 'row-actions' }, h('a', { class: 'btn primary', href: '#settings/setup', text: 'Carry on' }),
          people.length ? null : button('It’s just me after all', { kind: 'ghost', onclick: async () => { if (await attempt("Couldn't save it", () => api('PUT', '/delta/settings', { usedBy: 'solo' }))) show(); } }))) : null,
    card('Your household',
      h('p', { class: 'hint', text: 'Each person has a Delta of their own. You can’t see their chats or what it learns about them, and they can’t see yours. Everyone uses your Claude key.' }),
      why ? h('p', { class: 'hint tone-warn', text: why }) : null,
      h('div', { class: 'rows' }, you(), people.map(p => personRow(p, people.length === 1))),
      h('div', {}, button('Add someone', { icon: 'add', kind: 'primary', disabled: !approved || !house, onclick: () => { add(people); } }))),
    house && !cantShare() && approved && progress.personal.exists ? card('What you share',
      h('p', { class: 'hint', text: 'Move the shopping list, the lights, lists and calendars from your own space to the home. You see the list first, and moving something back isn’t possible yet.' }),
      h('div', { class: 'row-actions' }, button('Choose what to share…', { kind: 'soft', onclick: () => attempt("Couldn't get the list", async () => { await (await import('./home-move.js')).moveHome(progress.personal.name, house.name); }) }),
        h('a', { class: 'btn ghost', href: `#settings/workspace/${encodeURIComponent(house.name)}/connectors`, text: 'What it’s connected to' }))) : null,
  ].filter(Boolean));
}

function state(p) {
  if (p.state && p.state !== 'running') return [p.state === 'missing' ? 'Not installed' : p.state[0].toUpperCase() + p.state.slice(1), 'warn'];
  if (!p.answers) return ['Not answering', 'warn'];
  return p.joined ? ['Running', 'ok'] : ['Hasn’t joined yet', 'off'];
}

const partsOf = levels => AREAS.filter(([a]) => levels[a]).map(([a, title]) => `${title.toLowerCase()}${levels[a] === 'see' ? ' (see only)' : ''}`).join(', ');

/** What of the house they have, in words. */
function atHome(p) {
  if (!house) return null;
  const levels = levelsOf(p.id);
  if (p.household?.connected) return `Can use: ${partsOf(levels) || 'nothing at home yet'}`;
  const parts = AREAS.filter(([a]) => levels[a]).map(([a, title]) => `${title.toLowerCase()}${levels[a] === 'see' ? ' (see only)' : ''}`);
  if (!parts.length) return `${house.title}: nothing shared`;
  return `${house.title}: ${parts.join(', ')}${p.household?.connected ? '' : p.household?.problem ? ` · couldn’t connect: ${p.household.problem}` : ' · not connected yet'}`;
}

function personRow(p, last) {
  const limit = p.dailyTokens;
  const used = limit === 0 ? 'Claude is off for them (a limit of 0)' : p.answers && limit ? `Used ${Math.min(100, Math.round(p.usedToday / limit * 100))}% of today’s limit`
    : p.answers ? `${tokens(p.usedToday)} tokens today, no limit` : limit != null ? 'Has a daily limit' : 'No daily limit';
  const over = p.answers && limit > 0 && p.usedToday >= limit;
  return h('div', { class: 'row' },
    h('span', { class: 'row-icon' }, icon('person', 20)),
    h('div', { class: 'text' }, h('div', { class: 'title', text: p.name }),
      h('div', { class: 'sub', text: `${used}${over ? ' · paused until midnight' : ''}` }),
      house ? h('div', { class: 'sub', text: atHome(p) }) : null),
    h('div', { class: 'row-actions' }, pill(...state(p)),
      ...(approved ? [
        p.answers && !p.joined ? button('New invitation', { kind: 'soft small', onclick: () => invite(p) }) : null,
        cantShare() ? null : button('What they can use', { kind: 'soft small', onclick: () => { changeLevels(p); } }),
        button('Daily limit', { kind: 'soft small', onclick: () => { changeLimit(p); } }),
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
  // What a household shares anyway, unless they'd rather choose: the picker then starts from the same.
  const home = cantShare() ? null : areaPicker(USUAL);
  const pickers = h('div', { class: 'stack', hidden: true }, home?.nodes ?? []);
  const which = (text, hint, own, on) => {
    const box = h('input', { type: 'radio', name: 'what', checked: on, onchange: () => { pickers.hidden = !own; } });
    return { box, node: h('div', {}, h('label', { class: 'written-down' }, box, ` ${text}`), h('p', { class: 'hint', text: hint })) };
  };
  const usual = which('The usual', 'Lights and the thermostat, the shopping list, and shared lists. Not locks, calendars or money.', false, true);
  const choose = which('Let me choose', 'Decide for each part of the home.', true, false);
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const more = h('details', { class: 'disclosure' }, h('summary', { text: 'More options' }), h('div', { class: 'stack' },
    field('Daily limit (tokens)', limit, { hint: LIMIT_HINT }),
    field('Short id', id, { hint: 'Lowercase letters and digits. It names their files on this computer, and can’t be changed later.' })));
  let typed = false;
  id.addEventListener('input', () => { typed = true; });
  name.addEventListener('input', () => {
    if (!typed) id.value = name.value.normalize('NFD').toLowerCase().replace(/[^a-z0-9]/g, '').replace(/^[0-9]+/, '').slice(0, 20);
  });
  const made = await dialog({
    title: 'Add someone',
    body: [
      field('Their first name', name),
      ...(home ? [h('h3', { class: 'label', text: 'What can they use at home?' }), usual.node, choose.node, pickers, h('p', { class: 'hint', text: 'You can change this at any time.' })] : [h('p', { class: 'hint', text: cantShare() })]),
      more,
      people.length ? null : h('p', { class: 'hint', text: 'For the first person, Delta restarts once and is away for about a minute. You stay signed in.' }),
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
        if (status.textContent) { more.open ||= !!title; return false; }  // what's wrong past the name is in there
        status.textContent = `Making ${title}’s Delta. This can take a minute…`;
        try {
          const { invitation, hash } = await newInvitation(who);
          await seal.askHost('add-person', who, { title, invitation: hash, ...(dailyTokens === null ? {} : { dailyTokens }) });
          // After they're added, so nobody who isn't is in the settings; and always, over what someone before had under that id.
          let unsaved = null;
          const levels = !home ? {} : choose.box.checked ? home.value() : Object.fromEntries(Object.entries(USUAL).filter(([, l]) => l !== 'off'));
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
  changed();
  if (made?.unsaved) toast(`${made.name} is added, but what they can use couldn't be saved: ${made.unsaved} Set it with What they can use.`);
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
  const link = at => `${at}/#join/${invitation}${shared && house?.print ? `/${house.name}/${house.print.replaceAll(/[^0-9a-z]/gi, '')}` : ''}`;
  const here = ['localhost', '127.0.0.1', '[::1]'].includes(location.hostname);
  const shownLink = h('code', { class: 'command', text: link(location.origin) });
  // On the server's own browser Delta is at an address only that computer has: the link is for the one their device uses.
  const address = h('input', { type: 'url', autocomplete: 'off', spellcheck: false, placeholder: 'https://' });
  const note = h('p', { class: 'hint' });
  const use = () => {
    let at = null;
    try { const u = new URL(address.value.trim()); if (/^https?:$/.test(u.protocol)) at = u.origin; } catch { /* not finished */ }
    shownLink.textContent = at ? link(at) : 'Type the address first.';
    const safe = !at || at.startsWith('https:');
    note.className = `hint${safe ? '' : ' tone-warn'}`;
    note.textContent = safe ? 'The address they’ll open Delta at, on their own phone or computer.'
      : 'This works while they’re at home. Their browser can’t finish setting up without https, so they’ll do that part in the Delta app on their phone. If Delta has an https address, type that instead.';
  };
  address.addEventListener('input', use);
  if (here) {
    use();
    api('GET', '/setup/progress').then(p => { if (!address.value && p.address) { address.value = p.address; use(); } }).catch(() => {});
  }
  return dialog({
    title: `${name}’s invitation`,
    body: [
      h('p', { class: 'secondary', text: `Send ${name} this link. They open it, choose a password, and Delta walks them through the rest. It works once, for 3 days, and shows only now. Send it privately: whoever opens it first gets ${name}’s place.` }),
      here ? field('Delta’s address for them', address) : null, here ? note : null,
      h('div', { class: 'code' }, shownLink),
      !here && !globalThis.isSecureContext ? h('p', { class: 'hint tone-warn', text: 'This address doesn’t start with https, so their browser can’t finish setting up: they’ll do that part in the Delta app on their phone.' }) : null,
    ].filter(Boolean),
    actions: [
      { label: 'Copy the link', kind: 'soft', onclick: async () => {
        if (!shownLink.textContent.includes('#join')) { address.focus(); return false; }
        try { await navigator.clipboard.writeText(shownLink.textContent); toast('Copied.'); } catch { toast("Couldn't copy. Select the link instead."); }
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
    title: `What ${p.name} can use at home`,
    body: [
      h('p', { class: 'hint', text: `Something you turn off goes away for ${p.name}, but what they’ve already seen can’t be unseen.` }),
      ...home.nodes,
      p.household?.connected ? null : h('p', { class: 'hint', text: `If ${p.name} is asked to compare a code, it’s ${house.print}` }),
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
  if (saved) { toast('Saved.'); changed(); }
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
  if (saved) { toast('Saved.'); changed(); }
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
  changed();
}
