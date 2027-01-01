// What every page shares: the API, building DOM (never HTML from data), icons, dialogs, toasts and dates.

export class SignedOut extends Error {}

let signedOut = () => {};
/** Called when Delta says this browser isn't signed in any more (the app shows the sign-in page). */
export function onSignedOut(handler) { signedOut = handler; }

/** For requests made without api() (the chat's stream): Delta said 401. */
export function signedOutNow() { signedOut(); return new SignedOut('Signed out. Sign in again.'); }

/** Delta's API. The sign-in is an HttpOnly cookie, sent only with X-Delta-Web (DeviceAuth.cs). */
export async function api(method, path, body, extra = {}) {
  const headers = { 'X-Delta-Web': '1', ...extra };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  let response;
  try {
    response = await fetch('/api' + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), credentials: 'same-origin' });
  } catch {
    throw new Error("Can't reach Delta. Check the connection and try again.");
  }
  if (response.status === 401) { signedOut(); throw new SignedOut('Signed out. Sign in again.'); }
  if (response.status === 429) throw new Error('Too many tries from here. Wait 15 minutes, then try again.');
  let data = null;
  try { data = await response.json(); } catch { /* no body */ }
  if (!response.ok) {
    throw Object.assign(new Error(data?.error ?? data?.detail ?? (response.status === 404 ? "That's gone (deleted or changed elsewhere)." : `Delta: HTTP ${response.status}`)),
      { status: response.status, data });
  }
  return data;
}

// ---- which workspace a page is for -----------------------------------------------------------------------

/**
 * The engine's pages (notes, shopping, money, habits, routines, connectors) are a workspace's: Delta passes them to the one
 * named by ?in= (EngineForward), else its default. The choice is this browser's, the same on every such page. Shopping is the
 * house's: with a workspace of its own for the house, that's its default, and it has a choice of its own.
 */
const CHOSEN = 'delta-workspace';
const isHouse = path => /^\/(shopping|house-facts)(\/|\?|$)/.test(path);
const choiceFor = house => house && places?.house && places.house !== places.default
  ? { key: 'delta-workspace-house', usual: places.house } : { key: CHOSEN, usual: places?.default ?? null };
let places = null;

/** Where pages can be read: { default, house, list: [{ name, online }] }. Asked once a load. */
export async function pageWorkspaces(fresh = false) {
  if (!places || fresh) places = await api('GET', '/pages/workspaces');
  return places;
}

/** The workspace this browser's pages are for (its choice, if it's still there; else Delta's default). house: for shopping. */
export function chosenWorkspace(house = false) {
  const { key, usual } = choiceFor(house);
  const chosen = localStorage.getItem(key);
  return places && chosen && places.list.some(p => p.name === chosen) ? chosen : usual;
}

/** The user's own workspace, where what only they see is. */
export const ownPlace = () => places?.default ?? null;

/** A path with the workspace it's for (?in=); none leaves it to Delta's default. */
export function withIn(path, workspace) {
  if (!workspace) return path;
  return `${path}${path.includes('?') ? '&' : '?'}in=${encodeURIComponent(workspace)}`;
}

/** The workspace a global id ("hgc:loop:12") belongs to. */
export const ownerOf = gid => typeof gid === 'string' && gid.includes(':') ? gid.slice(0, gid.indexOf(':')) : null;

/** Its id in that workspace ("12" of "hgc:loop:12"): what the workspace's own pages take. */
export const localOf = gid => typeof gid === 'string' ? gid.slice(gid.lastIndexOf(':') + 1) : null;

/** A link to a note as this website's page: delta://notes/<id>, or another workspace's delta://notes/<id>/<workspace>. */
export const noteHref = link => `#notes/${link.slice('delta://notes/'.length)}`;

/** The engine's pages: for the chosen workspace, or the one given (an item's owner). */
export async function engineApi(method, path, body, workspace) {
  if (!workspace) await pageWorkspaces().catch(e => { if (e instanceof SignedOut) throw e; });  // the choice, once Delta says where
  return api(method, withIn(path, workspace ?? chosenWorkspace(isHouse(path))), body);
}

export const workspaceTitle = w => !w ? '' : w.length <= 4 ? w.toUpperCase() : w[0].toUpperCase() + w.slice(1);

/** Who else sees what's in one part (area) of a workspace: names, as Delta last said. None when it isn't shared. */
export const sharedWith = (workspace, area) => places?.shared?.[workspace]?.[area] ?? [];

/** The same as { id, name }: an item hidden from some of them names those by id. None from an older Delta. */
export const peopleOf = (workspace, area) => places?.people?.[workspace]?.[area] ?? [];

/** "Robin", "Robin and Sam", "Robin, Sam and Pat". */
export const and = names => names.length < 2 ? names.join('') : `${names.slice(0, -1).join(', ')} and ${names.at(-1)}`;

/**
 * Where an item is, as it's said on the item: who it's shared with ("Shared with Robin"), else its workspace's name. hidden:
 * from whom of them it's hidden ({ by, from }; no from is everyone else), so it names only those who see it.
 */
export function whereIs(workspace, area, hidden = null) {
  const out = hidden ? peopleOf(workspace, area).filter(p => hidden.from ? hidden.from.includes(p.id) : p.id !== hidden.by).map(p => p.name) : [];
  const names = sharedWith(workspace, area).filter(n => !out.includes(n));
  if (!names.length) return out.length ? `Hidden from ${and(out)}` : workspaceTitle(workspace);
  return `Shared with ${and(names)}${out.length ? `, not ${and(out)}` : ''}`;
}

/**
 * Whether a space is Open (Delta reads it) or Sealed (only the user's devices do), told apart at a glance and the same way
 * wherever spaces are listed: an eye or a lock, with the word. Only a Sealed one ever has a lock.
 */
export function openOrSealed(settings) {
  const open = (typeof settings === 'string' ? JSON.parse(settings || '{}') : settings ?? {}).out === 'full';
  return { open, icon: open ? 'eye' : 'lock', word: open ? 'Open' : 'Sealed', says: open ? 'Open: Delta can read what’s in it' : 'Sealed: Delta sees only an outline. Your own devices read the rest' };
}

/** That, as a small label. */
export function sealLabel(settings) {
  const s = openOrSealed(settings);
  return h('span', { class: `seal-label ${s.open ? 'open' : 'sealed'}`, attrs: { title: s.says } }, icon(s.icon, 14), s.word);
}

/** A box for each person, to pick some of them: { node, ids() }. picked: the ids already on. */
export function peoplePicker(people, picked, onchange = null) {
  const boxes = people.map(p => ({ id: p.id, box: h('input', { type: 'checkbox', checked: picked.includes(p.id), onchange }), name: p.name }));
  return { node: h('div', { class: 'people-picker', attrs: { role: 'group' } }, ...boxes.map(b => h('label', { class: 'check-line' }, b.box, h('span', { text: b.name })))),
    ids: () => boxes.filter(b => b.box.checked).map(b => b.id) };
}

/** Who may do a shared workspace's to-dos ({ id, name, me }), the user among them; none when it isn't shared, or only to look at. */
export const doersOf = workspace => places?.doers?.[workspace] ?? [];

/** The shared workspace the user can give to-dos in, if there is one. */
export const doersPlace = () => Object.keys(places?.doers ?? {}).find(w => doersOf(w).length > 1) ?? null;

/** The house's workspace, while the user can share something of theirs with someone there (Shares.cs). */
export const sharePlace = () => places?.house && doersOf(places.house).length > 1 ? places.house : null;

/** Who may do one, as choices: either (or anyone), each person, both (or everyone). A value is "either", "both" or "one:<id>". */
export function doingChoices(doers) {
  const two = doers.length === 2;
  return [{ value: 'either', text: two ? 'Either of you' : 'Anyone' },
    ...[...doers].sort((a, b) => b.me - a.me).map(d => ({ value: `one:${d.id}`, text: d.me ? 'You' : d.name })),
    { value: 'both', text: two ? 'Both of you' : 'Everyone' }];
}

/** A choice (doingChoices) as Delta takes it: { doing, person }. */
export const doingOf = value => value.startsWith('one:') ? { doing: 'one', person: value.slice(4) } : { doing: value, person: null };

/** Asked beside a page's own data, so its items can say who they're shared with now. The page does without when it can't be had. */
export const askSharing = () => pageWorkspaces(true).catch(e => { if (e instanceof SignedOut) throw e; });

/**
 * Says which workspace the page is for, and with more than one, lets it change (for every such page). onchange reloads the
 * page. The element fills in once Delta says where pages can be read. house: the page is shopping's. area: the part of a
 * shared workspace the page shows, to say who else sees it.
 */
export function workspacePicker(onchange, house = false, area = null) {
  const box = h('div', { class: 'workspace-picker', attrs: { 'aria-live': 'polite' } });
  const render = () => {
    const current = chosenWorkspace(house);
    const shared = sharedWith(current, area).length ? h('span', { class: 'hint', text: ` · ${whereIs(current, area)}` }) : '';
    if (!places || places.list.length <= 1) {
      box.replaceChildren(current ? h('span', { class: 'hint', text: `In ${workspaceTitle(current)}` }) : '', shared);
      return;
    }
    const select = h('select', { attrs: { 'aria-label': 'Space' } },
      ...places.list.map(p => h('option', { value: p.name, text: `${workspaceTitle(p.name)}${p.online ? '' : ' (out of touch)'}` })));
    select.value = current;
    select.addEventListener('change', () => {
      localStorage.setItem(choiceFor(house).key, select.value);
      document.dispatchEvent(new CustomEvent('delta-workspace', { detail: select.value }));
    });
    box.replaceChildren(h('label', { class: 'hint', text: 'In ' }), select, shared);
  };
  // Every picker shows the same choice; the page it's on reloads.
  document.addEventListener('delta-workspace', () => { render(); onchange?.(); });
  pageWorkspaces().then(render).catch(() => render());
  render();
  return box;
}

/**
 * h('div', { class: 'row', onclick: f, attrs: { 'aria-label': 'x' } }, 'text', child, [more])
 * Strings become text nodes; null/false children are skipped.
 */
export function h(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props ?? {})) {
    if (value === undefined || value === null || value === false) continue;
    if (key === 'class') node.className = value;
    else if (key === 'text') node.textContent = value;
    else if (key === 'attrs') for (const [a, v] of Object.entries(value)) { if (v !== undefined && v !== null && v !== false) node.setAttribute(a, v === true ? '' : v); }
    else if (key === 'dataset') Object.assign(node.dataset, value);
    else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else node[key] = value;
  }
  append(node, children);
  return node;
}

function append(node, children) {
  for (const child of children) {
    if (child === null || child === undefined || child === false) continue;
    if (Array.isArray(child)) append(node, child);
    else node.append(child instanceof Node ? child : String(child));
  }
}

// Material icons (24×24 paths).
const PATHS = {
  chart: 'M5 9.2h3V19H5zM10.6 5h2.8v14h-2.8zm5.6 8H19v6h-2.8z',
  flag: 'M14.4 6 14 4H5v17h2v-7h5.6l.4 2h7V6z',
  heart: 'm12 21.35-1.45-1.32C5.4 15.36 2 12.28 2 8.5 2 5.42 4.42 3 7.5 3c1.74 0 3.41.81 4.5 2.09C13.09 3.81 14.76 3 16.5 3 19.58 3 22 5.42 22 8.5c0 3.78-3.4 6.86-8.55 11.54L12 21.35z',
  money: 'M19 14V6c0-1.1-.9-2-2-2H3c-1.1 0-2 .9-2 2v8c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2zm-9-1c-1.66 0-3-1.34-3-3s1.34-3 3-3 3 1.34 3 3-1.34 3-3 3zm13-6v11c0 1.1-.9 2-2 2H4v-2h17V7h2z',
  package: 'M20 8h-3V4H3c-1.1 0-2 .9-2 2v11h2c0 1.66 1.34 3 3 3s3-1.34 3-3h6c0 1.66 1.34 3 3 3s3-1.34 3-3h2v-5l-3-4zM6 18.5c-.83 0-1.5-.67-1.5-1.5s.67-1.5 1.5-1.5 1.5.67 1.5 1.5-.67 1.5-1.5 1.5zm13.5-9 1.96 2.5H17V9.5h2.5zm-1.5 9c-.83 0-1.5-.67-1.5-1.5s.67-1.5 1.5-1.5 1.5.67 1.5 1.5-.67 1.5-1.5 1.5z',
  mailbox: 'M20 6H10v6H8V4h6V0H6v6H4c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2z',
  camera: 'M12 15.2a3.2 3.2 0 1 0 0-6.4 3.2 3.2 0 0 0 0 6.4zM9 2 7.17 4H4c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V6c0-1.1-.9-2-2-2h-3.17L15 2H9zm3 15c-2.76 0-5-2.24-5-5s2.24-5 5-5 5 2.24 5 5-2.24 5-5 5z',
  attach: 'M16.5 6v11.5c0 2.21-1.79 4-4 4s-4-1.79-4-4V5a2.5 2.5 0 0 1 5 0v10.5c0 .55-.45 1-1 1s-1-.45-1-1V6H10v9.5a2.5 2.5 0 0 0 5 0V5c0-2.21-1.79-4-4-4S7 2.79 7 5v12.5c0 3.04 2.46 5.5 5.5 5.5s5.5-2.46 5.5-5.5V6h-1.5z',
  chat: 'M20 2H4c-1.1 0-2 .9-2 2v18l4-4h14c1.1 0 2-.9 2-2V4c0-1.1-.9-2-2-2z',
  loops: 'M22 5.18 10.59 16.6l-4.24-4.24 1.41-1.41 2.83 2.83 10-10L22 5.18zm-2.21 5.04c.13.57.21 1.17.21 1.78 0 4.42-3.58 8-8 8s-8-3.58-8-8 3.58-8 8-8c1.58 0 3.04.46 4.28 1.25l1.44-1.44C16.1 2.67 14.13 2 12 2 6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10c0-1.19-.22-2.33-.6-3.39l-1.61 1.61z',
  flight: 'M21 16v-2l-8-5V3.5c0-.83-.67-1.5-1.5-1.5S10 2.67 10 3.5V9l-8 5v2l8-2.5V19l-2 1.5V22l3.5-1 3.5 1v-1.5L13 19v-5.5l8 2.5z',
  notebook: 'M18 2H6c-1.1 0-2 .9-2 2v16c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2V4c0-1.1-.9-2-2-2zM6 4h5v8l-2.5-1.5L6 12V4z',
  settings: 'M19.14 12.94c.04-.3.06-.61.06-.94 0-.32-.02-.64-.07-.94l2.03-1.58a.49.49 0 0 0 .12-.61l-1.92-3.32a.488.488 0 0 0-.59-.22l-2.39.96c-.5-.38-1.03-.7-1.62-.94l-.36-2.54a.484.484 0 0 0-.48-.41h-3.84c-.24 0-.43.17-.47.41l-.36 2.54c-.59.24-1.13.57-1.62.94l-2.39-.96c-.22-.08-.47 0-.59.22L2.74 8.87c-.12.21-.08.47.12.61l2.03 1.58c-.05.3-.09.63-.09.94s.02.64.07.94l-2.03 1.58a.49.49 0 0 0-.12.61l1.92 3.32c.12.22.37.29.59.22l2.39-.96c.5.38 1.03.7 1.62.94l.36 2.54c.05.24.24.41.48.41h3.84c.24 0 .44-.17.47-.41l.36-2.54c.59-.24 1.13-.56 1.62-.94l2.39.96c.22.08.47 0 .59-.22l1.92-3.32c.12-.22.07-.47-.12-.61l-2.01-1.58zM12 15.6c-1.98 0-3.6-1.62-3.6-3.6s1.62-3.6 3.6-3.6 3.6 1.62 3.6 3.6-1.62 3.6-3.6 3.6z',
  add: 'M19 13h-6v6h-2v-6H5v-2h6V5h2v6h6v2z',
  edit: 'M3 17.25V21h3.75L17.81 9.94l-3.75-3.75L3 17.25zM20.71 7.04a1 1 0 0 0 0-1.41l-2.34-2.34a1 1 0 0 0-1.41 0l-1.83 1.83 3.75 3.75 1.83-1.83z',
  delete: 'M6 19c0 1.1.9 2 2 2h8c1.1 0 2-.9 2-2V7H6v12zM19 4h-3.5l-1-1h-5l-1 1H5v2h14V4z',
  check: 'M9 16.17 4.83 12l-1.42 1.41L9 19 21 7l-1.41-1.41z',
  close: 'M19 6.41 17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12z',
  back: 'M20 11H7.83l5.59-5.59L12 4l-8 8 8 8 1.41-1.41L7.83 13H20v-2z',
  search: 'M15.5 14h-.79l-.28-.27A6.47 6.47 0 0 0 16 9.5 6.5 6.5 0 1 0 9.5 16c1.61 0 3.09-.59 4.23-1.57l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0C7.01 14 5 11.99 5 9.5S7.01 5 9.5 5 14 7.01 14 9.5 11.99 14 9.5 14z',
  pin: 'M16 9V4h1c.55 0 1-.45 1-1s-.45-1-1-1H7c-.55 0-1 .45-1 1s.45 1 1 1h1v5c0 1.66-1.34 3-3 3v2h5.97v7l1 1 1-1v-7H19v-2c-1.66 0-3-1.34-3-3z',
  open: 'M19 19H5V5h7V3H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14c1.1 0 2-.9 2-2v-7h-2v7zM14 3v2h3.59l-9.83 9.83 1.41 1.41L19 6.41V10h2V3h-7z',
  snooze: 'M11.99 2C6.47 2 2 6.48 2 12s4.47 10 9.99 10C17.52 22 22 17.52 22 12S17.52 2 11.99 2zM12 20c-4.42 0-8-3.58-8-8s3.58-8 8-8 8 3.58 8 8-3.58 8-8 8zm.5-13H11v6l5.25 3.15.75-1.23-4.5-2.67z',
  stop: 'M8 6h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2z',
  send: 'M3.4 20.4 21.85 12 3.4 3.6 3.4 10.2 16 12 3.4 13.8z',
  newchat: 'M22 4c0-1.1-.9-2-2-2H4c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h14l4 4V4zm-5 7h-4v4h-2v-4H7V9h4V5h2v4h4v2z',
  hotel: 'M7 13c1.66 0 3-1.34 3-3S8.66 7 7 7s-3 1.34-3 3 1.34 3 3 3zm12-6h-8v7H3V5H1v15h2v-3h18v3h2v-9c0-2.21-1.79-4-4-4z',
  restaurant: 'M11 9H9V2H7v7H5V2H3v7c0 2.12 1.66 3.84 3.75 3.97V22h2.5v-9.03C11.34 12.84 13 11.12 13 9V2h-2v7zm5-3v8h2.5v8H21V2c-2.76 0-5 2.24-5 4z',
  event: 'M17 12h-5v5h5v-5zM16 1v2H8V1H6v2H5c-1.11 0-1.99.9-1.99 2L3 19a2 2 0 0 0 2 2h14c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2h-1V1h-2zm3 18H5V8h14v11z',
  car: 'M18.92 6.01C18.72 5.42 18.16 5 17.5 5h-11c-.66 0-1.21.42-1.42 1.01L3 12v8c0 .55.45 1 1 1h1c.55 0 1-.45 1-1v-1h12v1c0 .55.45 1 1 1h1c.55 0 1-.45 1-1v-8l-2.08-5.99zM6.5 16c-.83 0-1.5-.67-1.5-1.5S5.67 13 6.5 13s1.5.67 1.5 1.5S7.33 16 6.5 16zm11 0c-.83 0-1.5-.67-1.5-1.5s.67-1.5 1.5-1.5 1.5.67 1.5 1.5-.67 1.5-1.5 1.5zM5 11l1.5-4.5h11L19 11H5z',
  train: 'M12 2c-4 0-8 .5-8 4v9.5C4 17.43 5.57 19 7.5 19L6 20.5v.5h2.23l2-2H14l2 2h2v-.5L16.5 19c1.93 0 3.5-1.57 3.5-3.5V6c0-3.5-3.58-4-8-4zM7.5 17c-.83 0-1.5-.67-1.5-1.5S6.67 14 7.5 14s1.5.67 1.5 1.5S8.33 17 7.5 17zm3.5-7H6V6h5v4zm2 0V6h5v4h-5zm3.5 7c-.83 0-1.5-.67-1.5-1.5s.67-1.5 1.5-1.5 1.5.67 1.5 1.5-.67 1.5-1.5 1.5z',
  warning: 'M1 21h22L12 2 1 21zm12-3h-2v-2h2v2zm0-4h-2v-4h2v4z',
  info: 'M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm1 15h-2v-6h2v6zm0-8h-2V7h2v2z',
  good: 'M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm-2 15-5-5 1.41-1.41L10 14.17l7.59-7.59L19 8l-9 9z',
  person: 'M12 12c2.21 0 4-1.79 4-4s-1.79-4-4-4-4 1.79-4 4 1.79 4 4 4zm0 2c-2.67 0-8 1.34-8 4v2h16v-2c0-2.66-5.33-4-8-4z',
  logout: 'M17 7l-1.41 1.41L18.17 11H8v2h10.17l-2.58 2.58L17 17l5-5zM4 5h8V3H4c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h8v-2H4V5z',
  undo: 'M12.5 8c-2.65 0-5.05.99-6.9 2.6L2 7v9h9l-3.62-3.62c1.39-1.16 3.16-1.88 5.12-1.88 3.54 0 6.55 2.31 7.6 5.5l2.37-.78C21.08 11.03 17.15 8 12.5 8z',
  lock: 'M18 8h-1V6c0-2.76-2.24-5-5-5S7 3.24 7 6v2H6c-1.1 0-2 .9-2 2v10c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2V10c0-1.1-.9-2-2-2zm-6 9c-1.1 0-2-.9-2-2s.9-2 2-2 2 .9 2 2-.9 2-2 2zm3.1-9H8.9V6c0-1.71 1.39-3.1 3.1-3.1 1.71 0 3.1 1.39 3.1 3.1v2z',
  eye: 'M12 4.5C7 4.5 2.73 7.61 1 12c1.73 4.39 6 7.5 11 7.5s9.27-3.11 11-7.5c-1.73-4.39-6-7.5-11-7.5zM12 17c-2.76 0-5-2.24-5-5s2.24-5 5-5 5 2.24 5 5-2.24 5-5 5zm0-8c-1.66 0-3 1.34-3 3s1.34 3 3 3 3-1.34 3-3-1.34-3-3-3z',
  block: 'M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zM4 12c0-4.42 3.58-8 8-8 1.85 0 3.55.63 4.9 1.69L5.69 16.9A7.902 7.902 0 0 1 4 12zm8 8c-1.85 0-3.55-.63-4.9-1.69L18.31 7.1A7.902 7.902 0 0 1 20 12c0 4.42-3.58 8-8 8z',
  phone: 'M17 1H7a2 2 0 0 0-2 2v18a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V3a2 2 0 0 0-2-2zm0 18H7V5h10v14z',
  browser: 'M20 4H4a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V6a2 2 0 0 0-2-2zm0 14H4V8h16v10z',
  computer: 'M21 2H3c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h7v2H8v2h8v-2h-2v-2h7c1.1 0 2-.9 2-2V4c0-1.1-.9-2-2-2zm0 14H3V4h18v12z',
  mail: 'M20 4H4a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V6a2 2 0 0 0-2-2zm0 4-8 5-8-5V6l8 5 8-5v2z',
  bolt: 'M7 2v11h3v9l7-12h-4l4-8z',
  walk: 'M13.5 5.5c1.1 0 2-.9 2-2s-.9-2-2-2-2 .9-2 2 .9 2 2 2zM9.8 8.9 7 23h2.1l1.8-8 2.1 2v6h2v-7.5l-2.1-2 .6-3C14.8 12 16.8 13 19 13v-2c-1.9 0-3.5-1-4.3-2.4l-1-1.6c-.4-.6-1-1-1.7-1-.3 0-.5.1-.8.1L6 8.3V13h2V9.6l1.8-.7',
  weather: 'M6.76 4.84l-1.8-1.79-1.41 1.41 1.79 1.79 1.42-1.41zM4 10.5H1v2h3v-2zm9-9.95h-2V3.5h2V.55zm7.45 3.91-1.41-1.41-1.79 1.79 1.41 1.41 1.79-1.79zm-3.21 13.7 1.79 1.8 1.41-1.41-1.8-1.79-1.4 1.4zM20 10.5v2h3v-2h-3zm-8-5c-3.31 0-6 2.69-6 6s2.69 6 6 6 6-2.69 6-6-2.69-6-6-6zm-1 16.95h2V19.5h-2v2.95zm-7.45-3.91 1.41 1.41 1.79-1.8-1.41-1.41-1.79 1.8z',
  more: 'M12 8c1.1 0 2-.9 2-2s-.9-2-2-2-2 .9-2 2 .9 2 2 2zm0 2c-1.1 0-2 .9-2 2s.9 2 2 2 2-.9 2-2-.9-2-2-2zm0 6c-1.1 0-2 .9-2 2s.9 2 2 2 2-.9 2-2-.9-2-2-2z',
  chevron: 'M10 6 8.59 7.41 13.17 12l-4.58 4.59L10 18l6-6z',
  history: 'M13 3a9 9 0 0 0-9 9H1l3.89 3.89.07.14L9 12H6c0-3.87 3.13-7 7-7s7 3.13 7 7-3.13 7-7 7c-1.93 0-3.68-.79-4.94-2.06l-1.42 1.42A8.954 8.954 0 0 0 13 21a9 9 0 0 0 0-18zm-1 5v5l4.28 2.54.72-1.21-3.5-2.08V8H12z',
  today: 'M19 3h-1V1h-2v2H8V1H6v2H5c-1.11 0-1.99.9-1.99 2L3 19a2 2 0 0 0 2 2h14c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2zm0 16H5V9h14v10zM7 11h5v5H7z',
  refresh: 'M17.65 6.35A7.958 7.958 0 0 0 12 4c-4.42 0-7.99 3.58-7.99 8s3.57 8 7.99 8c3.73 0 6.84-2.55 7.73-6h-2.08A5.99 5.99 0 0 1 12 18c-3.31 0-6-2.69-6-6s2.69-6 6-6c1.66 0 3.14.69 4.22 1.78L13 11h7V4l-2.35 2.35z',
  place: 'M12 2C8.13 2 5 5.13 5 9c0 5.25 7 13 7 13s7-7.75 7-13c0-3.87-3.13-7-7-7zm0 9.5a2.5 2.5 0 0 1 0-5 2.5 2.5 0 0 1 0 5z',
  cake: 'M12 6c1.11 0 2-.9 2-2 0-.38-.1-.73-.29-1.03L12 0l-1.71 2.97c-.19.3-.29.65-.29 1.03 0 1.1.9 2 2 2zm4.6 9.99-1.07-1.07-1.08 1.07c-1.3 1.3-3.58 1.31-4.89 0l-1.07-1.07-1.09 1.07C6.75 16.64 5.88 17 4.96 17c-.73 0-1.4-.23-1.96-.61V21c0 .55.45 1 1 1h16c.55 0 1-.45 1-1v-4.61c-.56.38-1.23.61-1.96.61-.92 0-1.79-.36-2.44-1.01zM18 9h-5V7h-2v2H6c-1.66 0-3 1.34-3 3v1.54c0 1.08.88 1.96 1.96 1.96.52 0 1.02-.2 1.38-.57l2.14-2.13 2.13 2.13c.74.74 2.03.74 2.77 0l2.14-2.13 2.13 2.13c.37.37.86.57 1.38.57 1.08 0 1.96-.88 1.96-1.96V12C21 10.34 19.66 9 18 9z',
  luggage: 'M20 6h-4V4c0-1.11-.89-2-2-2h-4c-1.11 0-2 .89-2 2v2H4c-1.11 0-1.99.89-1.99 2L2 19c0 1.11.89 2 2 2h16c1.11 0 2-.89 2-2V8c0-1.11-.89-2-2-2zm-6 0h-4V4h4v2z',
  people: 'M16 11c1.66 0 2.99-1.34 2.99-3S17.66 5 16 5c-1.66 0-3 1.34-3 3s1.34 3 3 3zm-8 0c1.66 0 2.99-1.34 2.99-3S9.66 5 8 5C6.34 5 5 6.34 5 8s1.34 3 3 3zm0 2c-2.33 0-7 1.17-7 3.5V19h14v-2.5c0-2.33-4.67-3.5-7-3.5zm8 0c-.29 0-.62.02-.97.05 1.16.84 1.97 1.97 1.97 3.45V19h6v-2.5c0-2.33-4.67-3.5-7-3.5z',
  sms: 'M20 2H4c-1.1 0-1.99.9-1.99 2L2 22l4-4h14c1.1 0 2-.9 2-2V4c0-1.1-.9-2-2-2zM9 11H7V9h2v2zm4 0h-2V9h2v2zm4 0h-2V9h2v2z',
  home: 'M10 20v-6h4v6h5v-8h3L12 3 2 12h3v8z',
  lightbulb: 'M9 21c0 .55.45 1 1 1h4c.55 0 1-.45 1-1v-1H9v1zm3-19C8.14 2 5 5.14 5 9c0 2.38 1.19 4.47 3 5.74V17c0 .55.45 1 1 1h6c.55 0 1-.45 1-1v-2.26c1.81-1.27 3-3.36 3-5.74 0-3.86-3.14-7-7-7z',
  eventbusy: 'M9.31 17l2.44-2.44L14.19 17l1.06-1.06-2.44-2.44 2.44-2.44L14.19 10l-2.44 2.44L9.31 10l-1.06 1.06 2.44 2.44-2.44 2.44L9.31 17zM19 3h-1V1h-2v2H8V1H6v2H5c-1.11 0-1.99.9-1.99 2L3 19a2 2 0 0 0 2 2h14c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2zm0 16H5V8h14v11z',
  hourglass: 'M6 2v6h.01L6 8.01 10 12l-4 4 .01.01H6V22h12v-5.99h-.01L18 16l-4-4 4-3.99-.01-.01H18V2H6z',
  shopping: 'M7 18c-1.1 0-1.99.9-1.99 2S5.9 22 7 22s2-.9 2-2-.9-2-2-2zM1 2v2h2l3.6 7.59-1.35 2.45c-.16.28-.25.61-.25.96 0 1.1.9 2 2 2h12v-2H7.42c-.14 0-.25-.11-.25-.25l.03-.12.9-1.63h7.45c.75 0 1.41-.41 1.75-1.03l3.58-6.49A1.003 1.003 0 0 0 20 4H5.21l-.94-2H1zm16 16c-1.1 0-1.99.9-1.99 2s.89 2 1.99 2 2-.9 2-2-.9-2-2-2z',
  ticket: 'M22 10V6a2 2 0 0 0-2-2H4c-1.1 0-1.99.89-1.99 2v4c1.1 0 1.99.9 1.99 2s-.89 2-2 2v4c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2v-4c-1.1 0-2-.9-2-2s.9-2 2-2zm-9 7.5h-2v-2h2v2zm0-4.5h-2v-2h2v2zm0-4.5h-2v-2h2v2z',
  note: 'M19 3H4.99C3.89 3 3 3.9 3 5l.01 14c0 1.1.89 2 1.99 2h10l6-6V5c0-1.1-.9-2-2-2zM7 8h10v2H7V8zm5 6H7v-2h5v2zm2 5.5V14h5.5L14 19.5z',
  mic: 'M12 14c1.66 0 2.99-1.34 2.99-3L15 5c0-1.66-1.34-3-3-3S9 3.34 9 5v6c0 1.66 1.34 3 3 3zm5.3-3c0 3-2.54 5.1-5.3 5.1S6.7 14 6.7 11H5c0 3.41 2.72 6.23 6 6.72V21h2v-3.28c3.28-.48 6-3.3 6-6.72h-1.7z',
  star: 'M12 17.27 18.18 21l-1.64-7.03L22 9.24l-7.19-.61L12 2 9.19 8.63 2 9.24l5.46 4.73L5.82 21z',
};
// Weather: the cloud and the moon, and conditions drawn from them ([path, transform] layers).
const CLOUD = 'M19.35 10.04A7.49 7.49 0 0 0 12 4C9.11 4 6.6 5.64 5.35 8.04A5.994 5.994 0 0 0 0 14c0 3.31 2.69 6 6 6h13c2.76 0 5-2.24 5-5 0-2.64-2.05-4.78-4.65-4.96z';
const MOON = 'M12 3a9 9 0 1 0 9 9c0-.46-.04-.92-.1-1.36a5.389 5.389 0 0 1-4.4 2.26 5.403 5.403 0 0 1-3.14-9.8c-.44-.06-.9-.1-1.36-.1z';
const HIGH_CLOUD = [CLOUD, 'translate(2 -1) scale(.83)'];
Object.assign(PATHS, {
  sunny: PATHS.weather,
  night: MOON,
  cloud: CLOUD,
  partly: [[PATHS.weather, 'translate(-1 -2) scale(.7)'], [CLOUD, 'translate(6 8) scale(.75)']],
  partlynight: [[MOON, 'translate(0 -1) scale(.6)'], [CLOUD, 'translate(6 8) scale(.75)']],
  rain: [HIGH_CLOUD, ['M8 17.5 6.5 21h1.6l1.5-3.5zm4 0L10.5 21h1.6l1.5-3.5zm4 0L14.5 21h1.6l1.5-3.5z']],
  snow: [HIGH_CLOUD, ['M7 17.5h2v2H7zm4 1.5h2v2h-2zm4-1.5h2v2h-2z']],
  storm: [HIGH_CLOUD, ['M12.5 15.5 10 19.5h2l-1 3.5 3.5-5h-2l1.5-2.5z']],
  fog: 'M4 6h16v2H4zm-2 5h20v2H2zm2 5h16v2H4z',
  wind: 'M3 8h12v2H3zm0 4h17v2H3zm0 4h9v2H3z',
});

export function icon(name, size = 20) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('width', size);
  svg.setAttribute('height', size);
  svg.setAttribute('aria-hidden', 'true');
  svg.classList.add('i');
  const drawing = PATHS[name] ?? PATHS.info;
  for (const [d, transform] of Array.isArray(drawing) ? drawing : [[drawing]]) {
    const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    path.setAttribute('d', d);
    if (transform) path.setAttribute('transform', transform);
    svg.append(path);
  }
  return svg;
}

/**
 * A button with an icon; label is shown unless iconOnly (then it's the accessible name and tooltip). When onclick returns a
 * promise (work under way: saving, asking a workspace, Delta Host), the button is busy until it settles: disabled, with a
 * spinner, so it can't be pressed twice and it's plain something is happening.
 */
export function button(label, { icon: name, kind = '', onclick, iconOnly = false, type = 'button', disabled = false } = {}) {
  const b = h('button', { class: `btn ${kind}${iconOnly ? ' icon-only' : ''}`, type, disabled, attrs: iconOnly ? { 'aria-label': label, title: label } : {} },
    name ? icon(name, 18) : null, iconOnly ? null : h('span', { text: label }));
  if (onclick) b.addEventListener('click', e => {
    if (b.classList.contains('busy')) { e.preventDefault(); return; }
    const was = b.disabled;  // before the work: it may disable the button itself (a dialog does, for all of its own)
    const result = onclick(e);
    if (result && typeof result.then === 'function') busy(b, result, was);
  });
  return b;
}

/** Marks a button busy until the work settles (and enables it again if it's still on the page). */
export function busy(b, work, was = b.disabled) {
  b.classList.add('busy');
  b.disabled = true;
  b.setAttribute('aria-busy', 'true');
  const done = () => { b.classList.remove('busy'); b.disabled = was; b.removeAttribute('aria-busy'); };
  Promise.resolve(work).then(done, done);
  return work;
}

// ---- toasts --------------------------------------------------------------------------------

let toastTimer = 0;
/** A short message at the bottom; with an action ("Undo") it stays a little longer. */
export function toast(text, { action, onAction, ms } = {}) {
  const box = document.getElementById('toast') ?? h('div', { id: 'toast', class: 'toast', attrs: { role: 'status', 'aria-live': 'polite' } });
  // Over an open dialog it has to be inside it: a modal dialog covers everything else on the page.
  const host = [...document.querySelectorAll('dialog[open]')].at(-1) ?? document.body;
  if (box.parentNode !== host) host.append(box);
  clearTimeout(toastTimer);
  box.replaceChildren(h('span', { text }));
  if (action) box.append(h('button', { class: 'toast-action', type: 'button', text: action, onclick: () => { box.hidden = true; onAction?.(); } }));
  box.hidden = false;
  toastTimer = setTimeout(() => { box.hidden = true; }, ms ?? (action ? 7000 : 3500));
}

/** Runs a change and reports a failure as a toast; returns whether it worked. */
export async function attempt(what, task) {
  try { await task(); return true; } catch (e) { if (!(e instanceof SignedOut)) toast(`${what}: ${e.message}`); return false; }
}

// ---- saving… ----------------------------------------------------------------------------------

const saving = new Map();  // a part of a page → its next look

/**
 * A change on its way to another workspace shows as "saving…" (the row's pending) until that workspace has it, a second or
 * so later, or once it's back online: while any row shown is pending, the part (key) loads again, soon and then less often
 * (1, 2, 4, 8 s, then every 30 s). It stops once nothing is pending or the part isn't on screen (its page shows it afresh).
 * A newer load of the same part takes over from the last; one the user caused (another click) starts again from 1 s.
 */
export function whileSaving(key, rows, reload, el) {
  const last = saving.get(key);
  clearTimeout(last?.timer);
  if (!rows.some(r => r?.pending)) { saving.delete(key); return; }
  const next = { tries: last?.looked ? last.tries + 1 : 1, looked: false };
  const look = () => {
    if (!el?.isConnected || el.closest('[hidden]')) { saving.delete(key); return; }
    if (document.hidden) { next.timer = setTimeout(look, 5000); return; }  // the tab's in the background: when it's back
    next.looked = true;
    reload();
  };
  next.timer = setTimeout(look, Math.min(1000 * 2 ** (next.tries - 1), 30000));
  saving.set(key, next);
}

// ---- dialogs --------------------------------------------------------------------------------

/**
 * A modal dialog (native <dialog>: focus stays inside, Escape closes). body: nodes; actions: buttons built here,
 * each { label, kind, onclick(close) } — onclick returning false keeps it open. Resolves when closed. closer(close): for
 * content in the body that closes it (a list of choices).
 */
export function dialog({ title, body = [], actions = [], wide = false, left = [], closer, className = '' }) {
  return new Promise(resolve => {
    const box = h('dialog', { class: `dialog${wide ? ' wide' : ''}${className ? ` ${className}` : ''}`, attrs: { 'aria-label': title } });
    const close = value => { box.close(); box.remove(); resolve(value); };
    closer?.(close);
    // While an action works (Delta Host creating a workspace can take a minute), every button waits and the dialog stays.
    let working = false;
    const make = a => button(a.label, { kind: a.kind, icon: a.icon, onclick: async () => {
      if (working) return;
      working = true;
      const others = [...box.querySelectorAll('button')].filter(x => !x.disabled);
      others.forEach(x => { x.disabled = true; });
      try {
        const result = await a.onclick?.(close);
        if (result !== false && box.open) close(result);
      } finally {
        working = false;
        others.forEach(x => { x.disabled = false; });
      }
    } });
    box.append(...[  // a dialog without buttons has no footer (append would write "null")
      h('header', { class: 'dialog-head' }, h('h2', { text: title }), button('Close', { icon: 'close', iconOnly: true, kind: 'ghost', onclick: () => close(undefined) })),
      h('div', { class: 'dialog-body' }, body),
      actions.length || left.length ? h('footer', { class: 'dialog-foot' }, h('div', { class: 'left' }, left.map(make)), h('div', { class: 'right' }, actions.map(make))) : null,
    ].filter(Boolean));
    box.addEventListener('cancel', e => { e.preventDefault(); if (!working) close(undefined); });
    box.addEventListener('click', e => { if (e.target === box && !working) close(undefined); });  // the backdrop
    document.body.append(box);
    box.showModal();
    box.querySelector('input, textarea, select')?.focus();
  });
}

/** Yes/no; danger makes the yes button red. */
export function confirmDialog(title, message, { ok = 'OK', danger = false } = {}) {
  return dialog({
    title,
    body: [h('p', { class: 'secondary', text: message })],
    actions: [{ label: 'Cancel', kind: 'ghost', onclick: close => close(false) }, { label: ok, kind: danger ? 'danger' : 'primary', onclick: () => true }],
  }).then(v => v === true);
}

// ---- items in any workspace ----------------------------------------------------------------------------

/** The icon for a kind of item (a global id's middle part). */
export const ITEM_ICON = { loop: 'loops', note: 'note', booking: 'flight', person: 'person', package: 'package' };

/** Where an item opens on this website, by its global id ("hgc:loop:450"); null when no page shows it. */
export function itemHref(gid) {
  const [owner, kind, ...rest] = String(gid ?? '').split(':');
  const local = rest.join(':');
  if (!local) return null;
  if (kind === 'loop') return '#todos';
  if (kind === 'note') return `#notes/${encodeURIComponent(local)}/${encodeURIComponent(owner)}`;
  if (kind === 'booking') return '#trips';
  if (kind === 'person') return '#memory/people';
  if (kind === 'package') return `#packages/${encodeURIComponent(gid)}`;
  return null;
}

/**
 * Choose an item from any workspace (GET /items/search, over the picture): a dialog that searches as you type. kinds limits
 * what's offered ("loop", "note", "booking", "person", "package"); exclude leaves out global ids already chosen. Resolves to
 * { gid, kind, owner, title, sub } or undefined.
 */
export function pickItem({ title, kinds = [], exclude = [], placeholder: hint = 'Search to-dos, notes, bookings, people, packages' }) {
  const taken = new Set(exclude);
  const search = h('input', { type: 'search', attrs: { placeholder: hint, 'aria-label': 'Search', autocomplete: 'off' } });
  const list = h('div', { class: 'list pick-list', attrs: { 'aria-live': 'polite' } });
  let close, latest = 0, typing = 0;
  const look = async () => {
    const mine = ++latest;
    const params = new URLSearchParams({ q: search.value.trim() });
    if (kinds.length) params.set('kinds', kinds.join(','));
    let items;
    try {
      items = (await api('GET', `/items/search?${params}`)).items;
    } catch (e) {
      if (mine === latest && !(e instanceof SignedOut)) placeholder(list, `Couldn't search: ${e.message}`, 'bad');
      return;
    }
    if (mine !== latest) return;  // a newer search is on its way
    const shown = items.filter(i => !taken.has(i.gid));
    if (!shown.length) { placeholder(list, search.value.trim() ? 'Nothing matches.' : 'Nothing to choose yet.'); return; }
    list.replaceChildren(...shown.map(i => h('button', { class: 'item item-row pick-item', type: 'button', onclick: () => close(i) },
      icon(ITEM_ICON[i.kind] ?? 'info', 18),
      h('span', { class: 'item-main static' }, h('span', { class: 'item-title normal', text: i.title }), i.sub ? h('span', { class: 'item-sub', text: i.sub }) : null),
      h('span', { class: 'hint', text: workspaceTitle(i.owner) }))));
  };
  search.addEventListener('input', () => { clearTimeout(typing); typing = setTimeout(look, 200); });
  look();
  return dialog({ title, wide: true, closer: c => { close = c; }, body: [search, list] });
}

/** A labelled field: label, control, optional hint; "yours" marks a field you changed by hand. */
/** Where a page sits, each step but the last a link back to it: Settings › Workspaces › Personal. */
export function breadcrumb(steps) {
  return h('nav', { class: 'breadcrumb', attrs: { 'aria-label': 'Where you are' } }, h('ol', {},
    steps.map(([label, href], i) => h('li', {}, i < steps.length - 1 && href
      ? h('a', { href, text: label })
      : h('span', { text: label, attrs: { 'aria-current': 'page' } })))));
}

export function field(label, control, { hint, yours, wide } = {}) {
  const id = control.id || (control.id = `f${Math.random().toString(36).slice(2, 9)}`);
  return h('div', { class: `field${wide ? ' wide' : ''}` },
    h('label', { attrs: { for: id } }, label, yours ? h('span', { class: 'yours', text: 'changed by you' }) : null),
    control,
    hint ? h('p', { class: 'hint', text: hint }) : null);
}

/**
 * The user's reaction to something Delta noticed (useful, notUseful, dismiss, done, mute), by its global id: whoever has it
 * (Delta's own, or a workspace's) applies it. Never by its number alone: /insights/{id} is an engine page, which goes to the
 * default workspace once Delta runs no engine, where that number isn't Delta's finding ("That's gone").
 */
export const reactToInsight = (i, action) => i.gid
  ? api('POST', `/items/${encodeURIComponent(i.gid)}/react`, { action, via: 'web' })
  : api('POST', `/insights/${i.id}`, { action });

/**
 * A note on one of its findings for the specialist ("the other four have passes"), by its global id as a reaction is: kept for
 * that specialist, which looks again now.
 */
export const noteOnInsight = (i, text) => i.gid
  ? api('POST', `/items/${encodeURIComponent(i.gid)}/note`, { text })
  : api('POST', `/insights/${i.id}/correct`, { text });

/**
 * Tell a specialist it got something wrong, or what to take into account, about one of its findings (noteOnInsight). Resolves
 * true when saved.
 */
export function correctInsight(i) {
  const text = h('textarea', { rows: 3, maxLength: 1000, placeholder: 'What should it know? (e.g. “the other four have annual passes”)' });
  return dialog({
    title: 'Correct this',
    body: [h('p', { class: 'hint', text: i.title }), field('Your correction or adjustment', text, { hint: 'Kept from now on; the finding updates in a minute.', wide: true })],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Save', kind: 'primary', onclick: async () => {
        if (!text.value.trim()) { toast('What should it know?'); return false; }
        try {
          const r = await noteOnInsight(i, text.value.trim());
          toast(r.specialist ? `Told the ${r.specialist}. It's looking again.`
            : r.queued ? 'Saved. Its space gets it in a moment and looks again.' : "Told it. It's looking again.");
          return 'saved';
        }
        catch (e) { if (!(e instanceof SignedOut)) toast(`Couldn't save it: ${e.message}`); return false; }
      } },
    ],
  }).then(v => v === 'saved');
}

// ---- talking to Delta about something it noticed --------------------------------------------------------

/**
 * "Talk to Delta about it": the notice's own chat, in a window over the page (notice-chat.js), never the main conversation.
 * Resolves true when something was said in it (the notice may have changed or gone).
 */
export function talkAbout(i) {
  return import('./notice-chat.js').then(m => m.openNoticeChat(i));
}

/** Textareas that grow with what's typed (up to their CSS max-height). */
export function autogrow(area) {
  const fit = () => { area.style.height = 'auto'; area.style.height = `${area.scrollHeight + 2}px`; };
  area.addEventListener('input', fit);
  requestAnimationFrame(fit);
  return area;
}

// ---- dates ----------------------------------------------------------------------------------

/** A name Delta sends (camel case) as words in a sentence: needsPairing is "needs pairing". */
export const words = name => String(name ?? '').replace(/([a-z0-9])([A-Z])/g, '$1 $2').toLowerCase();

export const when = iso => iso ? new Date(iso).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : '';
export const day = iso => iso ? new Date(iso).toLocaleDateString(undefined, { month: 'short', day: 'numeric' }) : '';

/** A YYYY-MM-DD as "Mon, Nov 24" (no time-zone shift: it's a calendar day). */
export function calendarDay(ymd, withWeekday = true) {
  if (!ymd) return '';
  const [y, m, d] = ymd.split('-').map(Number);
  return new Date(y, m - 1, d).toLocaleDateString(undefined, withWeekday ? { weekday: 'short', month: 'short', day: 'numeric' } : { month: 'short', day: 'numeric' });
}

/** Today's date as YYYY-MM-DD, here. */
export function today(offsetDays = 0) {
  const d = new Date();
  d.setDate(d.getDate() + offsetDays);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

/** How long ago: "today", "3d", "2w", "4mo". */
export function age(iso) {
  const days = Math.floor((Date.now() - new Date(iso)) / 86400000);
  if (days < 1) return 'today';
  if (days < 14) return `${days}d`;
  if (days < 60) return `${Math.floor(days / 7)}w`;
  return `${Math.floor(days / 30)}mo`;
}

/** Shows "Loading…" or an error in a container while a page fetches. */
export function placeholder(container, text, tone = '') {
  container.replaceChildren(h('p', { class: `empty ${tone}`, text }));
}
