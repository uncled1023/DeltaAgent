// Delta's website: the frame (sidebar on wide screens, tabs along the bottom on phones), signing in, and the
// pages, each its own module loaded the first time it's opened: Today (the home page, as in the app), Chat, To-dos,
// Approvals, Trips, Shopping, Packages, Money, Goals, Health, Notes, Memory, Settings, and the evening review.
import { api, h, icon, dialog, onSignedOut, pageWorkspaces, withIn, SignedOut } from './ui.js';
import { createOrb } from './orb.js';
import * as passkeys from './passkeys.js';
import { presenceChip, startPresence, stopPresence } from './presence.js';

const $ = id => document.getElementById(id);
const root = document.documentElement;

// ---- the screen and the on-screen keyboard -------------------------------------------------------
// The frame is exactly the visible part of the page (the visual viewport) and never scrolls itself: each page
// scrolls inside it. With the keyboard up that's the space above the keyboard (Chrome shrinks the page for it;
// Safari doesn't, so the frame follows the visual viewport there), and the bottom tabs step aside.

const vv = window.visualViewport;
let tallest = 0, width = innerWidth;

function typing() {
  const a = document.activeElement;
  return !!a && (a.tagName === 'TEXTAREA' || a.isContentEditable || (a.tagName === 'INPUT' && !/^(button|checkbox|radio|submit|range|color|file)$/.test(a.type)));
}

function fit() {
  const zoomed = vv && vv.scale > 1.05;  // pinch zoom shrinks the visual viewport too: that's not a keyboard
  const height = vv && !zoomed ? vv.height : innerHeight;
  if (innerWidth !== width) { width = innerWidth; tallest = 0; }  // turned: measure again
  if (!typing()) tallest = Math.max(tallest, height);
  root.style.setProperty('--vh', `${Math.round(height)}px`);
  root.style.setProperty('--vtop', `${Math.round(vv && !zoomed ? vv.offsetTop : 0)}px`);
  root.classList.toggle('keyboard', typing() && tallest - height > 120);
}

vv?.addEventListener('resize', fit);
vv?.addEventListener('scroll', fit);
addEventListener('resize', fit);
addEventListener('focusin', () => setTimeout(fit, 50));
addEventListener('focusout', () => setTimeout(fit, 50));
// A window resized while the tab was in the background doesn't always say so: measure again whenever the page's
// box changes and when the tab comes back.
new ResizeObserver(fit).observe(root);
document.addEventListener('visibilitychange', () => { if (!document.hidden) fit(); });
// Safari scrolls the page to show a focused field even when nothing needs to move; the frame is fixed, so put it back.
addEventListener('scroll', () => { if (scrollY) scrollTo(0, 0); });
fit();

for (const slot of document.querySelectorAll('[data-icon]')) slot.replaceWith(icon(slot.dataset.icon, 22));

// ---- starting up ---------------------------------------------------------------------------------

/**
 * Who's signed in. app: this is Delta's window in the desktop app, signed in as that computer (the app adds its token to
 * every call): there's no signing in or out here, and the few things only a password sign-in may do are on the website.
 */
export const session = { me: null, app: false };

/** The desktop app around this page (Delta's window), or null in a browser. */
export const host = globalThis.chrome?.webview ?? null;

async function start() {
  onSignedOut(() => {
    if (session.app) host.postMessage({ type: 'unpaired' });  // the app says so, and offers to pair again
    else showAuth('login', 'You were signed out. Sign in again.');
  });
  try {
    if (location.hash.startsWith('#join/')) {
      // An invitation to a Delta of one's own (docs/architecture/household.md). It's only in the link: out of the address bar now.
      // Behind it, the house's workspace and its fingerprint, when that's shared with them (household.js).
      const [token, house, print] = location.hash.slice('#join/'.length).split('/');
      invitation = { 'X-Delta-Invitation': token };
      invitedTo = house && print ? { house, print } : null;
      history.replaceState(null, '', location.pathname);
      if ((await api('GET', '/setup', undefined, invitation)).needsSetup) { showAuth('setup'); return; }
      invitation = {};
      showAuth('login', 'That invitation was used or has expired. Sign in, or ask for a new one.');
      return;
    }
    const setup = await api('GET', '/setup');
    if (setup.needsSetup) { showAuth('setup'); return; }
    session.me = await api('GET', '/me');
    session.app = !!host && session.me.device?.kind === 'pc' && !!session.me.device.owner;
    if (!session.me.username && !session.app) { showAuth('login'); return; }
    showApp();
    if (session.app) host.postMessage({ type: 'loaded' });
  } catch (e) {
    showAuth('login', e instanceof SignedOut ? '' : e.message);
  }
}

let shown = false;  // this page has shown somebody's Delta

async function showApp() {
  shown = true;
  $('view-auth').hidden = true;
  authOrb?.stop();
  $('app').hidden = false;
  $('who').textContent = session.me?.username ?? (session.app ? session.me.device.name : '');
  $('sidebar-sign-out').hidden = session.app;
  // Not set up yet (no model key, or no Personal, which only whoever runs the server needs): the guide, rather than an empty Today.
  if (!location.hash || location.hash === '#today') {
    const p = await api('GET', '/setup/progress').catch(() => null);
    if (p && (!p.deltaKey || p.runsInstall && !p.personal.exists)) history.replaceState(null, '', '#settings/setup');
  }
  if (!document.querySelector('.sidebar-foot .presence-chip')) document.querySelector('.sidebar-foot').prepend(h('div', { class: 'presence-line' }, presenceChip('in-foot')));
  startPresence();
  route();
  // The other pages load while nothing else is happening, so opening one later is instant.
  (window.requestIdleCallback ?? (f => setTimeout(f, 1500)))(() => Object.values(PAGES).forEach(p => p.load().catch(() => {})));
  refreshBadge();
  // The match key reaches every workspace (quietly, on an approved browser).
  // This browser's key, so it's on the list to approve as soon as it's signed in; and the match key reaches every workspace
  // (quietly, on an approved browser).
  (window.requestIdleCallback ?? (f => setTimeout(f, 3000)))(() => import('./seal.js')
    .then(async seal => {
      await seal.registerNow();
      // Before the match key: the house's workspace gets it too.
      if (!session.app && !session.me.runsInstall) await import('./household.js').then(m => m.connectQuietly()).catch(e => console.warn('Household:', e.message));
      await seal.shareMatchKey();
    }).catch(() => {}));
}

// ---- pages ----------------------------------------------------------------------------------------

const page = (title, load) => ({ title, load: () => (page.cache[title] ??= load()) });
page.cache = {};
const PAGES = {
  today: page('Today', () => import('./today.js')),
  chat: page('Chat', () => import('./chat.js')),
  todos: page('To-dos', () => import('./loops.js')),
  approvals: page('Approvals', () => import('./actions.js')),
  trips: page('Trips', () => import('./trips.js')),
  notes: page('Notes', () => import('./notes.js')),
  shopping: page('Shopping', () => import('./shopping.js')),
  packages: page('Packages', () => import('./packages.js')),
  money: page('Money', () => import('./money.js')),
  goals: page('Goals', () => import('./goals.js')),
  health: page('Health', () => import('./wellness.js')),
  memory: page('Memory', () => import('./notebook.js')),
  settings: page('Settings', () => import('./settings.js')),
  review: page('Evening review', () => import('./review.js')),  // from Today's evening wrap-up
};

// What a page was called before, and what has moved into Settings: bookmarks and links from before open what they opened.
// The longest match counts.
const WAS = {
  setup: 'settings/setup', loops: 'todos', wellness: 'health', usage: 'settings/delta', history: 'settings/history',
  actions: 'approvals', 'actions/queue': 'approvals', 'actions/autonomy': 'settings/permissions', 'actions/playbooks': 'settings/permissions/routines',
  'actions/sending': 'settings/permissions/messages', 'actions/calendar': 'approvals/calendar',
  notebook: 'memory', 'notebook/memories': 'memory/chats', 'notebook/about': 'memory/facts', 'notebook/patterns': 'memory/habits', 'notebook/people': 'memory/people',
  'notebook/how': 'settings/permissions/rules', 'notebook/desks': 'settings/desks',
};

const mounted = {};  // name → { module, section }
let current = null;

// An invitation opened in a tab that has Delta open already: from the start, as in a new one.
addEventListener('hashchange', () => { if (location.hash.startsWith('#join/')) location.reload(); else route(); });

async function route() {
  if ($('app').hidden) return;
  const asked = location.hash.replace(/^#/, '');
  const moved = WAS[asked] ?? WAS[asked.split('/')[0]];
  if (moved) history.replaceState(null, '', `#${moved}`);
  const [name, ...rest] = (moved ?? asked).split('/');
  const view = PAGES[name] ? name : 'today';
  for (const a of document.querySelectorAll('#nav a')) {
    if (a.dataset.view === view) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  }
  $('nav-more').classList.toggle('current', MORE.some(m => m.view === view));
  document.title = view === 'today' ? 'Delta' : `${PAGES[view].title} · Delta`;
  let entry = mounted[view];
  if (!entry) {
    const section = h('section', { class: `view view-${view}`, attrs: { 'aria-label': PAGES[view].title } });
    $('main').append(section);
    let module;
    try {
      module = await PAGES[view].load();
    } catch (e) {
      section.replaceChildren(h('p', { class: 'empty bad', text: `Couldn't load this page: ${e.message}` }));
      module = { show() {} };
    }
    module.mount?.(section, { refreshBadge, signOut, session });
    entry = mounted[view] = { module, section };
  }
  if (current && current !== view) {
    mounted[current].section.hidden = true;
    mounted[current].module.hide?.();
  }
  $('main').classList.toggle('fill', view === 'chat');
  entry.section.hidden = false;
  current = view;
  entry.module.show?.(rest.map(decodeURIComponent));
}

// ---- More (phones): the pages that don't fit along the bottom, as in the app's More menu --------------------

const MORE = [
  { view: 'approvals', icon: 'bolt', title: 'Approvals', sub: 'What Delta is ready to do, once you say yes' },
  { view: 'shopping', icon: 'shopping', title: 'Shopping', sub: 'The list by store, what you usually buy by now' },
  { view: 'packages', icon: 'package', title: 'Packages', sub: "On the way, at the post office, today's mail" },
  { view: 'money', icon: 'money', title: 'Money', sub: 'Cash plan, cards, promotions, what recurs' },
  { view: 'goals', icon: 'flag', title: 'Goals', sub: "What you're working toward, and Delta's picture of your life right now" },
  { view: 'health', icon: 'heart', title: 'Health', sub: 'How you slept and recovered, trends, workouts' },
  { view: 'notes', icon: 'note', title: 'Notes', sub: 'Meetings, conversations, notes, documents and photos you saved' },
  { view: 'memory', icon: 'notebook', title: 'Memory', sub: 'What Delta knows: past chats, facts, people, habits' },
  { view: 'settings', icon: 'settings', title: 'Settings', sub: 'You, your spaces, what Delta may do, usage, history and more' },
];
let waitingPackages = 0, waitingActions = 0;

$('nav-more').addEventListener('click', () => {
  let close;
  dialog({
    title: 'More',
    closer: c => { close = c; },
    body: [h('div', { class: 'reasons' }, ...MORE.map(m => h('a', { class: 'reason', href: `#${m.view}`, onclick: () => close() },
      icon(m.icon, 22),
      h('span', { class: 'reason-text' }, h('span', { class: 'item-title', text: m.title }),
        h('span', { class: 'hint', text: m.view === 'packages' && waitingPackages ? `${waitingPackages} waiting at the post office`
          : m.view === 'approvals' && waitingActions ? `${waitingActions} waiting for you` : m.sub })))))],
  });
});

/** The number of things you owe, on the To-dos tab. */
function badge(id, n) {
  $(id).hidden = n === 0;
  $(id).textContent = n > 99 ? '99+' : String(n);
}

async function refreshBadge() {
  try {
    const loops = await api('GET', '/loops?direction=mine');
    badge('todos-badge', loops.length);
    // Packages: how many are waiting at the post office (they go back if nobody picks them up).
    const packages = await api('GET', '/packages?days=0');
    const waiting = packages.packages.filter(p => p.waiting).length;
    waitingPackages = waiting;
    badge('packages-badge', waiting);
    // Actions waiting for a tap: Delta's own, and each workspace's (one out of touch isn't counted).
    const places = (await pageWorkspaces()).list.map(p => p.name);
    const counts = await Promise.all([api('GET', '/delta/actions/waiting'), ...places.map(p => api('GET', withIn('/actions/waiting', p)))]
      .map(asked => asked.then(r => r.waiting, () => 0)));
    waitingActions = counts.reduce((sum, n) => sum + n, 0);
    badge('approvals-badge', waitingActions);
    badge('more-badge', waitingPackages + waitingActions);
  } catch { /* a badge is a nicety */ }
}

// ---- the account: first-run setup and sign-in -------------------------------------------------------

let authOrb = null;
/** The invitation this page was opened with, as the header it goes in. */
let invitation = {};
let invitedTo = null;

function browserName() {
  const ua = navigator.userAgent;
  const browser = /Edg\//.test(ua) ? 'Edge' : /OPR\//.test(ua) ? 'Opera' : /Firefox\//.test(ua) ? 'Firefox'
    : /Chrome\//.test(ua) ? 'Chrome' : /Safari\//.test(ua) ? 'Safari' : 'Browser';
  const os = /Windows/.test(ua) ? 'Windows' : /Android/.test(ua) ? 'Android' : /iPhone|iPad/.test(ua) ? 'iOS'
    : /Mac OS X/.test(ua) ? 'Mac' : /Linux/.test(ua) ? 'Linux' : '';
  return os ? `${browser} on ${os}` : browser;
}

/** mode: 'setup' (no account yet: create it) or 'login'. */
function showAuth(mode, message = '') {
  $('app').hidden = true;
  stopPresence();
  $('view-auth').hidden = false;
  for (const { module } of Object.values(mounted)) module.signedOut?.();
  authOrb ??= createOrb($('auth-orb'));
  authOrb.start();
  authOrb.setState('idle');
  $('setup-form').hidden = mode !== 'setup';
  $('login-form').hidden = mode !== 'login';
  $(mode === 'setup' ? 'setup-status' : 'login-status').textContent = message;
  if (mode === 'setup' && invitation['X-Delta-Invitation']) {
    $('setup-title').textContent = 'You’re invited to Delta';
    $('setup-about').textContent = 'This Delta is yours: your chats are private, and you share the home. Choose a username and password to sign in with.';
  }
  $(mode === 'setup' ? 'setup-user' : 'login-user').focus();
  $('login-passkey').hidden = !passkeys.supported();
  if (mode === 'login') passkeys.offer(signInWithPasskey);
}

/** The challenge signed with a passkey: from the button, or picked in the username box. */
async function signInWithPasskey(answer) {
  if (!await signIn('/login/passkey', answer, $('login-passkey'), $('login-status'))) passkeys.offer(signInWithPasskey);
}

$('login-passkey').addEventListener('click', async () => {
  $('login-status').textContent = '';
  let answer;
  try {
    answer = await passkeys.use();
  } catch (err) {
    $('login-status').textContent = passkeys.why(err, 'No passkey was used. Try again, or use your password.');
    passkeys.offer(signInWithPasskey);
    return;
  }
  await signInWithPasskey(answer);
});

/** Sends the form; on success the session cookie is set and the app opens. Whether it did. */
async function signIn(path, body, button, status) {
  button.disabled = true;
  status.textContent = path === '/setup' ? 'Creating the account…' : 'Signing in…';
  authOrb.setState('thinking');
  try {
    const before = session.me?.username;
    session.me = await api('POST', path, { ...body, browser: browserName() }, path === '/setup' ? invitation : {});
    invitation = {};
    if (path === '/setup' && invitedTo) {
      const { house, print } = invitedTo;
      invitedTo = null;
      (await import('./household.js')).expect(session.me.username, house, print);
    }
    passkeys.stop();
    // Someone else now, and what was loaded is who was here before's: start afresh. The same person keeps what they were doing.
    if (shown && session.me.username !== before) { location.hash = ''; location.reload(); return true; }
    if (path === '/setup') history.replaceState(null, '', '#settings/setup');  // new here: the guide first
    authOrb.setState('happy');
    for (const input of document.querySelectorAll('#view-auth input')) input.value = '';
    status.textContent = '';
    setTimeout(showApp, 600);
    return true;
  } catch (err) {
    authOrb.setState('error');
    status.textContent = err.message;
    return false;
  } finally {
    button.disabled = false;
  }
}

$('setup-form').addEventListener('submit', e => {
  e.preventDefault();
  if ($('setup-pass').value !== $('setup-pass2').value) { $('setup-status').textContent = "The passwords don't match."; return; }
  signIn('/setup', { username: $('setup-user').value.trim(), password: $('setup-pass').value }, $('setup-button'), $('setup-status'));
});

$('login-form').addEventListener('submit', e => {
  e.preventDefault();
  signIn('/login', { username: $('login-user').value.trim(), password: $('login-pass').value }, $('login-button'), $('login-status'));
});

async function signOut() {
  if (session.app) return;  // the computer stays paired: unpairing is in its own settings
  try { await api('POST', '/logout'); } catch { /* signed out either way */ }
  session.me = null;
  // Nothing of theirs stays on the page for whoever uses this browser next.
  history.replaceState(null, '', location.pathname);
  location.reload();
}

$('sidebar-sign-out').addEventListener('click', signOut);

start();
