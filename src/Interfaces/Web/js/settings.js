// Settings, as pages (docs/orchestrator.md, "Settings, as pages"): Devices (the account, paired devices and browsers,
// encryption, what crossed), Workspaces (each one's state, connectors, model, what flows, attention, desks), and Delta (its
// model, embeddings and budgets, briefs, attention and the caps, the checks across workspaces, usage across every workspace).
import { api, pageWorkspaces, workspaceTitle, h, icon, button, toast, attempt, confirmDialog, dialog, field, when, words, day, placeholder, breadcrumb, openOrSealed, sealLabel, SignedOut } from './ui.js';
import * as seal from './seal.js';
import * as passkeys from './passkeys.js';
import { cardsNode } from './chat.js';
import { jobName } from './usage-numbers.js';

let els, context, models = [], codeTimer = 0, gmPoll = 0, shownWorkspace = null;
// Where the page is (for the settings sidebar), the tab a workspace shows, and the sidebar's workspaces and check count.
let here = { where: 'index', name: null }, wsTab = 'overview', navList = [], navFixes = null;

const card = (title, ...children) => h('section', { class: 'card' }, h('h2', { text: title }), ...children);
/** A page in two columns that fill the width (one on a narrow screen, left then right): the main settings left, the rest right. */
// Cards side by side, as many as fit, each row as tall as its tallest card.
const grid = (...cards) => h('div', { class: 'card-grid' }, cards.filter(Boolean));

function row(kind, title, sub, trailing) {
  return h('div', { class: 'row' },
    h('span', { class: 'row-icon' }, icon(kind, 20)),
    h('div', { class: 'text' }, h('div', { class: 'title', text: title }), sub ? h('div', { class: 'sub', text: sub }) : null),
    trailing ?? null);
}
const pill = (text, tone) => h('span', { class: `pill ${tone}`, text });

// In Delta's window in the desktop app (signed in as the computer): its own settings are the app's, and what only a password
// sign-in may do (your password, pairing codes, removing a workspace) is on the website, opened in your browser.
const inApp = () => !!context?.session?.app;
const tellApp = message => globalThis.chrome?.webview?.postMessage(message);
const onWebsite = (what, page) => [
  h('p', { class: 'hint', text: `${what} is on Delta's website, where you sign in with your password.` }),
  h('div', {}, button("Open Delta's website", { icon: 'open', kind: 'soft small', onclick: () => tellApp({ type: 'browser', page }) }))];
const guard = (task, target) => task().catch(e => { if (!(e instanceof SignedOut)) placeholder(target, e.message, 'bad'); });

const PAGES = {
  you: { title: 'About you' },
  people: { title: 'Your household' },
  permissions: { title: 'What Delta may do' },
  notifications: { title: 'Notifications' },
  delta: { title: 'Claude and usage' },
  devices: { title: 'Devices and security' },
  history: { title: 'History' },
  advanced: { title: 'Advanced' },
  desks: { title: 'Desks', under: 'advanced' },
  learning: { title: 'What it learned', under: 'advanced' },
  setup: { title: 'Set up Delta' },
};
// Pages that are modules of their own, loaded the first time they're opened: how each is put in its panel, and shown.
const OWN = {
  you: { load: () => import('./you.js') },
  people: { load: () => import('./people.js') },
  learning: { load: () => import('./learning.js') },
  history: { load: () => import('./history.js') },
  usage: { load: () => import('./usage.js') },
  permissions: { load: () => import('./actions.js').then(m => m.permissions) },
  desks: { load: () => import('./notebook.js').then(m => ({ mount: section => section.append(m.desks()), show: () => m.desks() })) },
};
let guide = null;  // the set-up guide (setup.js), loaded when first opened

/** Shows a page that's a module of its own, unless another was opened while it loaded. */
async function ownPage(key, panel, sub) {
  const page = OWN[key], on = here.where;
  try {
    const m = await (page.loading ??= page.load());
    if (!page.mounted) { page.mounted = m; m.mount(panel, context); }
    if (here.where === on) await m.show(sub);
  } catch (e) {
    if (e instanceof SignedOut) return;
    if (!page.mounted) page.loading = null;  // the next visit tries again
    placeholder(panel, `Couldn't load it: ${e.message}`, 'bad');
  }
}

const runsInstall = () => !!context?.session?.me?.runsInstall;

/** A workspace's page, in tabs: each a short view whose cards fill the width. */
const TABS = [['overview', 'Overview'], ['connectors', 'Connections'], ['privacy', 'Privacy'], ['model', 'Model and desks'], ['advanced', 'Advanced']];
const workspaceHref = (name, tab) => `#settings/workspace/${encodeURIComponent(name)}${tab && tab !== 'overview' ? `/${tab}` : ''}`;

export function mount(section, ctx) {
  context = ctx;
  els = {
    head: h('header', { class: 'page-head' }),
    check: h('div', { class: 'settings-check' }),
    indexCheck: h('div', { class: 'stack' }, h('p', { class: 'secondary', text: 'Checking your settings…' })),
    me: h('p', { class: 'secondary' }),
    devices: h('div', { class: 'rows' }),
    passkeys: h('div', { class: 'stack' }),
    downloads: h('div', { class: 'rows' }),
    bodies: h('div', { class: 'rows' }),
    bodyHouse: h('p', { class: 'hint', hidden: true, text: 'Everyone who shares the house has these devices. Each person’s phone is asked, and whoever says it’s them is answered by their own Delta: nobody else’s hears what they say.' }),
    bodyRules: h('div', { class: 'stack' }),
    seal: h('div', { class: 'stack' }),
    workspaces: h('div', { class: 'stack' }, h('p', { class: 'secondary', text: 'Loading…' })),
    wsCode: h('div', { class: 'code', hidden: true }),
    wsPage: h('div', {}),
    code: h('div', { class: 'code', hidden: true }),
    model: h('select', { attrs: { 'aria-label': "Delta's model" } }),
    modelStatus: h('p', { class: 'secondary' }),
    deltaKey: h('div', { class: 'stack' }),
    embedding: h('div', { class: 'stack' }),
    budgets: h('div', { class: 'stack' }),
    caps: h('div', { class: 'stack' }),
    checks: h('div', { class: 'stack' }),
    house: h('div', { class: 'stack' }),
    household: h('div', {}),
    morning: h('input', { type: 'time' }),
    evening: h('input', { type: 'time' }),
    briefStatus: h('p', { class: 'secondary' }),
    usage: h('div', { class: 'rows' }),
  };

  const current = h('input', { type: 'password', autocomplete: 'current-password', required: true });
  const next = h('input', { type: 'password', autocomplete: 'new-password', minLength: 8, required: true });
  const again = h('input', { type: 'password', autocomplete: 'new-password', minLength: 8, required: true });
  const pwStatus = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const pwForm = h('form', { class: 'stack' },
    field('Current password', current), field('New password (8 or more characters)', next), field('New password again', again),
    button('Change password', { kind: 'primary', type: 'submit' }), pwStatus);
  pwForm.addEventListener('submit', async e => {
    e.preventDefault();
    if (next.value !== again.value) { pwStatus.textContent = "The new passwords don't match."; return; }
    try {
      await api('POST', '/account/password', { current: current.value, new: next.value });
      current.value = next.value = again.value = '';
      pwStatus.textContent = 'Password changed.';
    } catch (err) { pwStatus.textContent = err.message; }
  });

  els.model.addEventListener('change', async e => {
    const m = models[Number(e.target.value)];
    try {
      const result = await api('POST', '/model', { provider: m.provider, model: m.model });
      els.modelStatus.textContent = `Delta now thinks with ${result.current.label || result.current.model}.`;
    } catch (err) {
      els.modelStatus.textContent = `Couldn't switch: ${err.message}`;
      loadModels();
    }
  });
  for (const kind of ['morning', 'evening']) {
    els[kind].addEventListener('change', async e => {
      try {
        const times = await api('POST', '/briefs/times', { [kind]: e.target.value });
        els.briefStatus.textContent = `Saved: morning brief at ${times.morning}, evening wrap-up at ${times.evening}.`;
      } catch (err) { els.briefStatus.textContent = `Couldn't save: ${err.message}`; }
    });
  }

  els.pages = {
    // The overview: is everything right, and each workspace at a glance.
    index: h('div', { class: 'stack' }, els.indexCheck, els.household, h('h2', { class: 'section-label', text: 'Your spaces' }), els.workspaces, els.wsCode),
    devices: grid(...[
      inApp()
        ? card('This computer', els.me,
          h('p', { class: 'hint', text: 'Delta here is signed in as this computer. Its own settings (where Delta sits, the shortcut, updates, its pairing) are the app’s.' }),
          h('div', {}, button('This computer’s settings', { icon: 'settings', kind: 'primary', onclick: () => tellApp({ type: 'settings' }) })),
          ...onWebsite('Changing your password', '#settings/devices'))
        : card('Account', els.me, button('Sign out', { icon: 'logout', kind: 'soft', onclick: () => context.signOut() }),
          h('details', { class: 'disclosure' }, h('summary', { text: 'Change password' }), pwForm)),
      inApp() ? null : card('Passkeys',
        h('p', { class: 'hint', text: 'Sign in to this website with your fingerprint, face or PIN instead of your password. Your password keeps working.' }), els.passkeys),
      card('Your devices',
        h('p', { class: 'hint', text: 'Everything that uses Delta: each pairs with it and gets its own key, and each website sign-in is one too. Remove one and it stops working with Delta at once. To open what your spaces send, a device also needs approving once, by one of your devices that already can (Delta can\'t approve anything).' }),
        els.devices, ...(inApp() ? onWebsite('Pairing a new device', '#settings/devices') : [button('Pair a new device', { icon: 'add', kind: 'primary', onclick: newCode }), els.code]),
        h('p', { class: 'hint', text: 'On the phone: Settings → Connection → enter the code and tap Pair with Delta. The watch pairs with the phone (Settings → Watch on the phone).' })),
      card('Install Delta on your devices',
        h('p', { class: 'hint', text: 'Download directly from your Delta server. On Windows, Delta Setup installs the desktop app or the space for another computer: you choose where, and they keep themselves up to date after that.' }),
        els.downloads),
      els.bodyCard = card('Shared devices',
        h('p', { class: 'hint', text: 'A voice device is used by whoever is in the room, so Delta answers as it would a guest: the house, the weather, general questions, and nothing of yours. Anyone there can add to the shopping list, but not hear what’s on it. Ask it for something of yours and your phone gets a quiet notification with “It’s me”. Tap that, or the button here, and it’s you there until it’s been quiet for 5 minutes.' }),
        els.bodyHouse, els.bodyRules, els.bodies),
      card('Encryption',
        h('p', { class: 'hint', text: "Spaces send what they find encrypted for your devices only. Delta passes it on without being able to read it, so Delta's model never sees it. Which devices can open it is in Your devices." }),
        els.seal)]),
    workspace: els.wsPage,
    setup: h('div', {}),
    you: h('div', {}),
    people: h('div', { class: 'stack' }),
    permissions: h('div', {}),
    history: h('div', {}),
    desks: h('div', {}),
    learning: h('div', {}),
    delta: h('div', { class: 'stack' }, grid(...[
      card("Delta's model", h('p', { class: 'hint', text: "What Delta thinks with in chat. Claude uses the plan's API credit; Local runs on the home server's GPU." }), els.model, els.modelStatus, els.deltaKey,
        h('h3', { class: 'label', text: 'Budgets' }), els.budgets),
      card('Usage today', els.usage)]), els.usagePage = h('div', { class: 'usage-page' })),
    notifications: grid(...[
      card('Briefs',
        h('div', { class: 'field-row' }, h('label', { text: 'Morning brief' }), els.morning),
        h('div', { class: 'field-row' }, h('label', { text: 'Evening wrap-up' }), els.evening), els.briefStatus),
      card('What may buzz you',
        h('p', { class: 'hint', text: 'From every space together. How much each one may interrupt is on its own page.' }), els.caps)]),
    advanced: grid(...[
      els.houseCard = card('Where the home is', els.house),
      card('Checks across spaces', h('p', { class: 'hint', text: 'What Delta checks where your spaces meet: one schedule, trips, the people in more than one.' }), els.checks),
      card('How it learns', h('div', { class: 'rows' },
        row('people', 'Desks', 'Each looks over one part of your life every day. Change what it goes by.', h('a', { class: 'btn soft small', href: '#settings/desks', text: 'Open' })),
        row('lightbulb', 'What it learned', 'The weekly tidying, how hard it thinks, and what it learns from.', h('a', { class: 'btn soft small', href: '#settings/learning', text: 'Open' })))),
      card('Search', els.embedding)]),
  };
  els.nav = h('nav', { class: 'settings-nav', attrs: { 'aria-label': 'Settings' } });
  section.append(h('div', { class: 'settings-shell' }, els.nav, h('div', { class: 'settings-main' }, els.head, els.check, ...Object.values(els.pages))));
}

export function show(rest = []) {
  let [where, name, tab] = rest;
  const sub = name;
  // Back from a workspace's Monarch sign-in (#settings/monarch-workspace, -declined or -failed): Delta's page, and how it went.
  const back = location.hash.match(/monarch-(\w+)/)?.[1];
  if (back) where = 'delta';
  if (where === 'delta' && name === 'learning') where = 'learning';  // where it was before
  if (where !== 'workspace' || !name) name = null;
  if (where === 'people' && !runsInstall()) where = 'index';
  if (!PAGES[where] && !name) where = 'index';  // the overview (also #settings/workspaces, from before)
  wsTab = TABS.some(t => t[0] === tab) ? tab : 'overview';
  for (const [key, node] of Object.entries(els.pages)) node.hidden = key !== where;
  here = { where, name };
  els.nav.parentElement.classList.toggle('guided', where === 'setup');  // the guide, and nothing else to wonder about
  drawNav();
  api('GET', '/workspaces').then(list => { navList = list; drawNav(); heading(here.where, here.name); }).catch(() => {});
  heading(where, name);
  loadCheck(where, name).catch(e => { if (!(e instanceof SignedOut)) els.check.replaceChildren(); });
  // Another tab of the workspace already shown: only the tab changes.
  if (where === 'workspace' && els.wsPanels?.name === name && shownWorkspace === name) {
    switchTab();
    return;
  }
  if (where !== 'workspace') shownWorkspace = null;
  if (where !== 'setup') guide?.hide();
  for (const [key, page] of Object.entries(OWN)) if (key !== where) page.mounted?.hide?.();
  if (where === 'setup') {
    import('./setup.js').then(m => {
      if (!guide) { guide = m; m.mount(els.pages.setup); }
      if (here.where === 'setup') m.show();
    }).catch(e => placeholder(els.pages.setup, `Couldn't load the guide: ${e.message}`, 'bad'));
  } else if (OWN[where]) {
    ownPage(where, els.pages[where], sub);
  } else if (where === 'devices') {
    devicesPage();
  } else if (where === 'index') {
    guard(loadWorkspaces, els.workspaces);
    // Just you or a household; for somebody invited, the house, when it's shared with them.
    if (runsInstall()) import('./people.js').then(m => m.glance(els.household)).catch(() => {});
    else if (!inApp()) import('./household.js').then(m => m.show(els.household, () => { if (here.where === 'index') loadWorkspaces(); })).catch(() => {});
  } else if (where === 'workspace') {
    guard(() => workspacePage(name), els.wsPage);
  } else if (where === 'delta') {
    loadModels().catch(e => { els.modelStatus.textContent = e.message; });
    guard(loadDeltaKey, els.deltaKey);
    guard(loadDeltaSettings, els.budgets);
    guard(loadUsage, els.usage);
    ownPage('usage', els.usagePage);
  } else if (where === 'notifications') {
    loadBriefs().catch(e => { els.briefStatus.textContent = e.message; });
    guard(loadDeltaSettings, els.caps);
  } else if (where === 'advanced') {
    guard(loadDeltaSettings, els.checks);
  }
  if (back) {
    toast({ declined: 'Monarch access was declined.',
      workspace: 'Back from Monarch: the space finishes connecting where you started (this tab can be closed).' }[back]
      ?? "Monarch didn't connect. Try again.");
    history.replaceState(null, '', '#settings/delta');
  }
}

export function hide() { clearInterval(codeTimer); guide?.hide(); for (const page of Object.values(OWN)) page.mounted?.hide?.(); }

function heading(where, name) {
  const steps = [['Settings', '#settings']];
  if (where === 'workspace') steps.push([workspaceTitle(name), workspaceHref(name)], ...(wsTab !== 'overview' ? [[TABS.find(t => t[0] === wsTab)[1]]] : []));
  else if (where !== 'index') {
    if (PAGES[where].under) steps.push([PAGES[PAGES[where].under].title, `#settings/${PAGES[where].under}`]);
    steps.push([PAGES[where].title]);
  }
  const title = where === 'workspace' ? workspaceTitle(name) : where === 'index' ? 'Settings' : PAGES[where].title;
  const space = where === 'workspace' ? navList.find(w => w.name === name) : null;
  els.head.replaceChildren(h('div', { class: 'title-block' }, steps.length > 1 ? breadcrumb(steps) : null,
    h('div', { class: 'title-seal' }, h('h1', { text: title }), space ? sealLabel(space.settings) : null)));
}

/** The settings sidebar: the overview (with how many things need fixing), you, each space, and Delta. */
function drawNav() {
  const { where, name } = here;
  const item = (href, label, current, extra) => h('a', { class: 'settings-nav-item', href, attrs: { 'aria-current': current ? 'page' : null } },
    h('span', { class: 'label', text: label }), ...[extra ?? null].flat());
  const page = (key, href = `#settings/${key}`) => item(href, PAGES[key].title, where === key || PAGES[where]?.under === key);
  const state = w => !w.approved ? ['warn', 'Waiting for approval'] : w.online ? ['ok', 'Connected'] : ['warn', 'Out of touch'];
  els.nav.replaceChildren(...[
    item('#settings', 'Overview', where === 'index', navFixes === null ? null
      : navFixes ? h('span', { class: 'settings-count', text: String(navFixes), attrs: { title: `${navFixes} to fix` } }) : icon('check', 16)),
    h('div', { class: 'settings-nav-label', text: 'You' }),
    page('you'),
    runsInstall() ? page('people') : null,
    inApp() ? h('button', { class: 'settings-nav-item', type: 'button', onclick: () => tellApp({ type: 'settings' }) },
      h('span', { class: 'label', text: 'This computer' })) : null,
    item('#settings/setup', 'Set up guide', where === 'setup'),
    h('div', { class: 'settings-nav-label', text: 'Spaces' }),
    ...navList.map(w => item(workspaceHref(w.name), workspaceTitle(w.name), where === 'workspace' && name === w.name,
      [sealLabel(w.settings), h('span', { class: `dot ${state(w)[0]}`, attrs: { title: state(w)[1] } })])),
    h('button', { class: 'settings-nav-item add', type: 'button', onclick: () => { location.hash = '#settings'; addWorkspace(); } },
      icon('add', 16), h('span', { class: 'label', text: 'Add a space' })),
    h('div', { class: 'settings-nav-label', text: 'Delta' }),
    page('permissions'),
    page('notifications'),
    page('delta'),
    page('devices'),
    page('history'),
    page('advanced')].filter(Boolean));  // replaceChildren writes a null as "null"
}

// ---- the check: is everything set up right? (SettingsCheck on Delta, and this browser's own approval) -------------

const SEVERITY = { fix: ['Needs fixing', 'bad', 'warning'], suggest: ['Suggested', 'warn', 'info'], note: ['FYI', 'off', 'info'] };
const findingHref = f => f.page === 'workspace' && f.workspace ? workspaceHref(f.workspace, f.section) : f.page === 'workspaces' ? '#settings' : `#settings/${f.page}`;
let checkShown = 0;

/** The index lists everything found; each page, what's changed on it. Nothing found: the index says so, a page says nothing. */
async function loadCheck(where, name) {
  const shown = ++checkShown;
  if (where === 'setup') { els.check.replaceChildren(); return; }  // the guide says what's left itself
  const [found, st] = await Promise.all([api('GET', '/settings/check'), seal.status().catch(() => null)]);
  if (shown !== checkShown) return;  // the page moved on
  navFixes = found.filter(f => f.severity === 'fix').length + (st?.setUp && !st.approved ? 1 : 0);
  drawNav();
  if (st?.setUp && !st.approved) {
    found.unshift({ page: 'devices', severity: 'fix', everywhere: true, title: 'This browser isn’t approved',
      detail: 'Approve it on the phone (Settings → Devices and security) to change your spaces here and see what they send. Until then they show read only.' });
  }
  const shownHere = where === 'index' ? found
    : found.filter(f => f.everywhere && where !== 'delta' || (where === 'workspace' ? f.page === 'workspace' && f.workspace === name : f.page === where));
  const current = location.hash || '#settings';
  const rows = shownHere.map(f => {
    const [label, tone, kind] = SEVERITY[f.severity] ?? SEVERITY.note;
    const href = findingHref(f);
    return row(kind, f.title, f.detail, h('div', { class: 'row-actions' }, pill(label, tone),
      href !== current ? h('a', { class: 'btn soft small', href, text: 'Go there' }) : null));
  });
  if (where === 'index') {
    els.check.replaceChildren();
    els.indexCheck.replaceChildren(card('Is everything set up right?', rows.length ? h('div', { class: 'rows' }, rows)
      : h('div', { class: 'rows' }, row('check', 'Everything looks right', 'Nothing needs fixing, and nothing is set in a way that would stop Delta doing what it should.'))));
  } else {
    els.check.replaceChildren(...(rows.length ? [card('Needs a look', h('div', { class: 'rows' }, rows))] : []));
  }
}

// ---- account, paired devices and signed-in browsers ---------------------------------------------------------

const devicesPage = () => { guard(loadDevices, els.devices); if (!inApp()) guard(loadPasskeys, els.passkeys); guard(loadDownloads, els.downloads); guard(loadSeal, els.seal); };

// What a new device downloads. On Windows that's Delta Setup, which installs the desktop app and the workspace (their own
// files are what Setup and their updates use, so they aren't listed); the phone app installs itself through Android.
const INSTALLER_LABELS = {
  setup: ['computer', 'Delta Setup (Windows)', 'Installs the desktop app, or the space for another computer (a work laptop, say). You choose where.'],
  phone: ['phone', 'Android phone app', 'Voice assistant, Health Connect sync, wake word, and Garmin watch companion.'],
};

async function loadDownloads() {
  const list = (await api('GET', '/updates/available').catch(() => [])).filter(item => item.component in INSTALLER_LABELS);
  if (!list.length) {
    els.downloads.replaceChildren(h('p', { class: 'secondary', text: runsInstall()
      ? 'No installers published on this server yet. Publish a GitHub release with scripts/release.ps1 and update Delta Host, or run scripts/publish-updates.ps1.'
      : 'Nothing to download on this server yet. Ask whoever runs it.' }));
    return;
  }
  const rows = list.map(item => {
    const [ic, title, desc] = INSTALLER_LABELS[item.component] ?? ['open', item.component, ''];
    const mb = item.size ? `${(item.size / 1024 / 1024).toFixed(1)} MB` : '';
    const sub = [`v${item.version}`, item.file, mb].filter(Boolean).join(' · ') + (desc ? ` — ${desc}` : '');
    const dl = h('a', { class: 'btn primary small', href: item.url, attrs: { download: item.file }, text: 'Download' });
    return row(ic, title, sub, dl);
  });
  els.downloads.replaceChildren(...rows);
}

/**
 * Every device and website sign-in, each with its encryption key beside it: paired when, last used, whether it can open what
 * the workspaces send (or its fingerprint, to approve it), and Approve or Revoke, Rename, Remove.
 */
async function loadDevices() {
  const [devices, st] = await Promise.all([api('GET', '/devices'), seal.status().catch(() => null)]);
  const current = devices.find(d => d.current);
  const me = context.session.me;
  els.me.textContent = me?.username ? `Signed in as ${me.username}${current ? ` on ${current.name}` : ''}.` : '';
  const keys = st?.keys ?? [];
  const keyOf = d => keys.filter(k => k.device?.id === d.id).at(-1);  // its newest
  els.devices.replaceChildren(...devices.map(d => deviceRow(d, keyOf(d), st)));
  if (!devices.length) els.devices.append(h('p', { class: 'secondary', text: 'No devices paired yet.' }));
  // Keys that can still open workspace content but aren't a device's own now (removed, or an older key of one): revoke them.
  const shown = new Set(devices.map(d => keyOf(d)?.keyId).filter(Boolean));
  const loose = keys.filter(k => k.valid && !shown.has(k.keyId));
  if (loose.length) {
    els.devices.append(h('h3', { class: 'label', text: 'Other keys that can still open space content' }),
      ...loose.map(k => row('lock', k.device?.name ?? k.name, `${k.device ? 'an older key of this device' : 'its device was removed'} · ${k.fingerprint}`,
        st.approved ? button('Revoke', { kind: 'soft small', onclick: () => revokeSeal(k, keys) }) : null)));
  }
  await loadBodies();
}

async function loadPasskeys() {
  const { passkeys: list } = await api('GET', '/account/passkeys');
  els.passkeys.replaceChildren(
    ...list.map(p => row('lock', p.name, [`for ${p.domain}`, `added ${day(p.created)}`, p.lastUsed ? `last used ${when(p.lastUsed)}` : 'not used yet',
      p.synced ? 'synced between your devices' : null].filter(Boolean).join(' · '),
    h('div', { class: 'row-actions' }, button('Rename', { kind: 'soft small', onclick: () => renamePasskey(p) }),
      button('Remove', { kind: 'soft small', onclick: () => removePasskey(p) })))),
    passkeys.supported() ? h('div', {}, button('Add a passkey', { icon: 'add', kind: list.length ? 'soft' : 'primary', onclick: addPasskey }))
      : h('p', { class: 'secondary', text: passkeys.whyNot() }));
}

async function addPasskey() {
  const current = h('input', { type: 'password', autocomplete: 'current-password' });
  const name = h('input', { value: seal.browserName(), maxlength: 60, autocomplete: 'off' });
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const added = await dialog({
    title: 'Add a passkey',
    body: [field('Current password', current), field('Name', name, { hint: 'So you know which it is later.' }),
      h('p', { class: 'hint', text: 'Your browser then asks for your fingerprint, face or PIN. If it saves the passkey to your Google or Apple account, someone who gets into that account might be able to use it.' }), status],
    actions: [{ label: 'Cancel', kind: 'ghost', onclick: close => close(false) }, { label: 'Continue', kind: 'primary', onclick: async () => {
      status.textContent = '';
      try { await passkeys.add(current.value, name.value); return true; } catch (e) {
        status.textContent = passkeys.why(e, 'No passkey was made. Try again.');
        return false;
      }
    } }],
  });
  if (added) { toast('Passkey added.'); guard(loadPasskeys, els.passkeys); }
}

async function renamePasskey(p) {
  const input = h('input', { value: p.name, maxlength: 60, autocomplete: 'off' });
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const ok = await dialog({
    title: `Rename ${p.name}`, body: [field('Name', input), status],
    actions: [{ label: 'Cancel', kind: 'ghost', onclick: close => close(false) }, { label: 'Rename', kind: 'primary', onclick: async () => {
      try { await api('POST', `/account/passkeys/${p.id}/name`, { name: input.value }); return true; } catch (e) { status.textContent = e.message; return false; }
    } }],
  });
  if (ok) guard(loadPasskeys, els.passkeys);
}

async function removePasskey(p) {
  if (!await confirmDialog(`Remove ${p.name}?`, "It can't sign in to Delta any more. Browsers already signed in stay signed in (they're under Your devices). Your browser or password manager may still list it: delete it there too.",
    { ok: 'Remove', danger: true })) return;
  if (await attempt("Couldn't remove it", () => api('DELETE', `/account/passkeys/${p.id}`))) guard(loadPasskeys, els.passkeys);
}

const KIND = { session: 'browser', pc: 'computer' };

function deviceRow(d, k, st) {
  const isSession = d.kind === 'session';
  const seen = d.current ? 'this browser' : d.lastSeen ? `last used ${when(d.lastSeen)}` : 'not used yet';
  const paired = isSession ? `signed in ${day(d.paired)} as ${d.pairedBy}` : `paired ${day(d.paired)}`;
  const sub = `${KIND[d.kind] ?? d.kind}${d.shared ? ' · shared: guests until you claim one' : ''} · ${paired} · ${seen}`;
  // Encryption: only for the user's own devices (a shared one never opens workspace content), once it's set up.
  const sealed = !st?.setUp || d.shared ? null
    : k?.valid ? ['Opens space content', 'ok']
      : k?.revocation ? ['Revoked', 'off']
        : k?.approval ? ['Approval doesn\'t check out', 'bad']
          : k ? ['Waiting for approval', 'warn'] : null;
  const note = !st?.setUp || d.shared ? null
    : k && !k.valid && !k.revocation ? `To open space content, approve it if it shows ${k.fingerprint}.`
      : k?.valid ? `Fingerprint ${k.fingerprint}.`
        : !k ? (d.kind === 'pc' ? 'No key from it yet, so there\'s nothing to approve: open Delta on that computer once and it shows up here to approve.'
          : d.kind === 'phone' ? 'No key from it yet, so there\'s nothing to approve: open Delta → Settings → Devices and security on that phone once.'
            : 'No key from it yet, so there\'s nothing to approve: open Delta\'s website in that browser once.') : null;
  const actions = [];
  if (sealed) actions.push(pill(...sealed));
  if (st?.approved && k && !k.valid && !k.revocation) actions.push(button('Approve', { kind: 'primary small', onclick: () => approveSeal(k) }));
  if (st?.approved && k?.valid) actions.push(button('Revoke', { kind: 'soft small', onclick: () => revokeSeal(k, st.keys) }));
  actions.push(button('Rename', { kind: 'soft small', onclick: () => renameDevice(d) }),
    button(isSession ? 'Sign out' : 'Remove', { kind: 'soft small', onclick: () => removeDevice(d) }));
  const line = row(deviceIcon(d.kind), d.name, sub, h('div', { class: 'row-actions' }, actions));
  if (note) line.querySelector('.text').append(h('div', { class: 'sub', text: note }));
  return line;
}

async function renameDevice(d) {
  const input = h('input', { value: d.name, maxlength: 60, autocomplete: 'off', attrs: { 'aria-label': 'Name' } });
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const ok = await dialog({
    title: `Rename ${d.name}`,
    body: [field('Name', input, { hint: 'How it shows here, on the phone and in Delta\'s messages about it.' }), status],
    actions: [{ label: 'Cancel', kind: 'ghost', onclick: close => close(false) }, { label: 'Rename', kind: 'primary', onclick: async () => {
      try { await api('POST', `/devices/${d.id}/name`, { name: input.value }); return true; } catch (e) { status.textContent = e.message; return false; }
    } }],
  });
  if (ok) devicesPage();
}

const deviceIcon = kind => kind === 'session' ? 'browser' : kind === 'pc' ? 'computer' : 'phone';

/** The shared devices heard from since Delta started (the voice devices behind Home Assistant), and whether one is yours just now. */
async function loadBodies() {
  const { bodies, onlyMeHome, guestsOver, home, together, shown } = await api('GET', '/bodies');
  els.bodyCard.hidden = !shown;
  els.bodyHouse.hidden = !together;
  const rule = (key, on, label, hint) => {
    const box = h('input', { type: 'checkbox', checked: on });
    box.addEventListener('change', async () => {
      if (!await attempt("Couldn't save it", () => api('PUT', '/delta/settings', { [key]: box.checked }))) box.checked = !box.checked;
      loadBodies();
    });
    return h('div', {}, h('label', { class: 'written-down' }, box, ` ${label}`), h('p', { class: 'hint', text: hint }));
  };
  const alone = onlyMeHome && !guestsOver && home.alone;
  els.bodyRules.replaceChildren(
    rule('onlyMeHome', onlyMeHome, 'When only I’m home, they’re mine',
      `Voice devices and phones left in a room, not Home Assistant’s app. Now: ${home.why}`),
    rule('guestsOver', guestsOver, 'Guests are over',
      'Home Assistant can’t see visitors. While this is on, being the only one home doesn’t count. You can also tell Delta “guests are over”.' + (together ? ' It’s the same switch for everyone who shares the house.' : '')));
  const act = (what, b) => async () => {
    if (await attempt("Couldn't change it", () => api('POST', `/bodies/${what}`, { key: b.key }))) loadBodies();
  };
  const mine = (b, on) => async () => {
    if (on && !await confirmDialog(`Always you at ${b.name}?`, 'Anyone who talks to it there will be you, with your mail, your messages and your locks. Only do this for a device in a room that’s yours.', { ok: 'Always mine' })) return;
    if (await attempt("Couldn't change it", () => api('POST', '/bodies/mine', { key: b.key, on }))) loadBodies();
  };
  const asked = b => b.lastAsked ? ` · last asked ${when(b.lastAsked)}` : '';
  els.bodies.replaceChildren(...bodies.map(b => row('mic', b.name,
    b.yours === 'mine' ? `Always yours${asked(b)}`
      : b.yours === 'claimed' ? 'It’s you there, until it’s quiet for 5 minutes'
        : b.alwaysOf ? `Always ${b.alwaysOf}’s${asked(b)}`
        : b.taken ? `Someone else at home is using it${asked(b)}`
        : alone && b.inRoom ? `Yours while only you’re home${asked(b)}` : `Guests${asked(b)}`,
    b.yours === 'mine' ? button('Not always mine', { kind: 'soft small', onclick: mine(b, false) })
      : b.claimable ? h('div', { class: 'row-actions' },
        b.yours === 'claimed' ? button('Stop', { kind: 'soft small', onclick: act('release', b) })
          : button('It’s me', { kind: 'soft small', onclick: act('claim', b) }),
        b.alwaysOf ? null : button('Always mine', { kind: 'soft small', onclick: mine(b, true) })) : null)));
  if (!bodies.length) els.bodies.append(h('p', { class: 'secondary', text: 'Nobody has asked at one since Delta started.' }));
}

async function removeDevice(device) {
  if (device.current) { await context.signOut(); return; }
  const isSession = device.kind === 'session';
  const ok = await confirmDialog(isSession ? `Sign out ${device.name}?` : `Remove ${device.name}?`,
    isSession ? 'It has to sign in again to use Delta.' : 'It stops working with Delta at once. It can be paired again with a new code.',
    { ok: isSession ? 'Sign out' : 'Remove', danger: true });
  if (ok && await attempt("Couldn't remove it", () => api('DELETE', `/devices/${device.id}`))) devicesPage();
}

async function newCode() {
  try {
    const { code, expires } = await api('POST', '/pairing/code');
    showCode(els.code, code, expires, 'one device');
  } catch (e) {
    if (!(e instanceof SignedOut)) { els.code.hidden = false; els.code.replaceChildren(h('p', { class: 'hint', text: `Couldn't make a code: ${e.message}` })); }
  }
}

/** A pairing code with its countdown (one shows at a time: a new one replaces the other). */
function showCode(box, code, expires, forWhat, ...more) {
  // A workspace's code carries the owner check after its numbers ("123456-ABCDE-FGHJK"): shown, and typed, in full.
  const [number, ...check] = code.split('-');
  const digits = h('div', { class: 'code-digits', text: `${number.slice(0, 3)} ${number.slice(3)}${check.length ? ` ${check.join('-')}` : ''}` });
  const note = h('p', { class: 'hint' });
  for (const other of [els.code, els.wsCode]) if (other !== box) other.hidden = true;
  box.replaceChildren(digits, note, ...more);
  box.hidden = false;
  const until = new Date(expires);
  const tick = () => {
    const left = Math.max(0, Math.round((until - Date.now()) / 1000));
    note.textContent = left > 0
      ? `For ${forWhat}, for ${Math.floor(left / 60)}:${String(left % 60).padStart(2, '0')} more (until ${until.toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' })}).`
      : 'This code has expired. Make a new one.';
    if (left === 0) { clearInterval(codeTimer); digits.textContent = '— — —'; }
  };
  clearInterval(codeTimer);
  tick();
  codeTimer = setInterval(tick, 1000);
}

// ---- end-to-end encryption (docs/sealing.md) --------------------------------------------------------------------

async function loadSeal() {
  const st = await seal.status();
  const parts = [];
  if (!st.setUp) {
    parts.push(h('p', { class: 'secondary', text: 'Not set up yet. Set it up on the device you trust most (the phone app is best): it makes your recovery key.' }),
      button('Set up encryption', { icon: 'lock', kind: 'primary', onclick: setUpSeal }));
    els.seal.replaceChildren(...parts);
    return;
  }
  parts.push(h('p', { class: 'secondary', text: `Your encryption ID: ${st.ownerFingerprint}. It's the same on every device; if one ever shows another, don't approve anything there.` }));
  if (st.ownerChanged) {
    parts.push(h('p', { class: 'hint seal-warning', text: 'Delta now shows a different encryption ID than this browser trusted before. Nothing is opened here until that is sorted out: if you reset encryption on the server, sign in again in a private window and approve it, or clear this site\'s data.' }));
  }
  if (st.approved) {
    parts.push(row('lock', 'This browser', `can see space content · ${st.me.fingerprint}`, pill('Approved', 'ok')));
  } else {
    parts.push(row('lock', 'This browser', `waiting for approval · ${st.me?.fingerprint ?? ''}`, pill('Not approved', 'warn')),
      h('p', { class: 'hint', text: `Approve it from the phone (Settings → Devices and security) or another approved browser, and check that it shows ${st.me?.fingerprint}. Or use your recovery key.` }),
      button('Use recovery key', { kind: 'soft', onclick: recoverSeal }));
  }
  els.seal.replaceChildren(...parts);
}

async function setUpSeal() {
  const ok = await confirmDialog('Set up encryption here?',
    'This browser becomes the first approved device, and you get a recovery key to write down. Setting it up on the phone is safer: a website could be changed on the server, an installed app can\'t.', { ok: 'Set up' });
  if (!ok) return;
  let recovery;
  try { recovery = await seal.setUp(); } catch (e) { toast(`Couldn't set it up: ${e.message}`); return; }
  await showRecovery(recovery);
  devicesPage();
  if (!runsInstall()) import('./household.js').then(m => m.connectQuietly()).catch(e => toast(`Couldn't connect the house: ${e.message}`));
}

function showRecovery(recovery) {
  const done = h('input', { type: 'checkbox' });
  const doneButton = { label: 'Done', kind: 'primary', onclick: () => (done.checked ? true : (toast('Tick the box once it\'s written down.'), false)) };
  return dialog({
    title: 'Your recovery key',
    body: [
      h('p', { class: 'secondary', text: 'Write this down and keep it somewhere safe, away from your devices. It\'s shown only now. With it you can approve a device when every other one is lost; without it, you would start over and lose what was sealed.' }),
      h('div', { class: 'code recovery-key' }, h('div', { class: 'code-digits', text: recovery })),
      h('label', { class: 'written-down' }, done, ' I\'ve written it down'),
    ],
    actions: [doneButton],
  });
}

async function approveSeal(k) {
  const ok = await confirmDialog(`Approve ${k.device?.name ?? k.name}?`,
    `Only if that device shows exactly ${k.fingerprint} (on the phone: Settings → Devices and security; in a browser: Settings → Devices and security; in the desktop app: on a work card it can't open yet). Approved, it can see everything your spaces send.`, { ok: 'It matches: approve' });
  if (ok && await attempt("Couldn't approve it", () => seal.approveKey(k))) devicesPage();
}

async function revokeSeal(k, all) {
  const approvedByIt = all.filter(o => o.valid && o.approval?.by === k.keyId);
  const extra = approvedByIt.length ? ` It approved ${approvedByIt.map(o => o.device?.name ?? o.name).join(', ')}: revoke those too if the device was lost or stolen.` : '';
  const ok = await confirmDialog(`Revoke ${k.device?.name ?? k.name}?`, `It gets no more space content.${extra}`, { ok: 'Revoke', danger: true });
  if (ok && await attempt("Couldn't revoke it", () => seal.revokeKey(k))) devicesPage();
}

async function recoverSeal() {
  const input = h('input', { type: 'text', autocomplete: 'off', spellcheck: false, attrs: { 'aria-label': 'Recovery key' } });
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const ok = await dialog({
    title: 'Use your recovery key',
    body: [h('p', { class: 'secondary', text: 'Type the recovery key you wrote down when encryption was set up. It approves this browser and is forgotten again.' }),
      field('Recovery key', input), status],
    actions: [{ label: 'Cancel', kind: 'ghost', onclick: close => close(false) }, { label: 'Approve this browser', kind: 'primary', onclick: async () => {
      try { await seal.useRecovery(input.value); return true; } catch (e) { status.textContent = e.message; return false; }
    } }],
  });
  if (ok) { toast('This browser is approved.'); devicesPage(); }
}

// ---- workspaces (docs/workspaces.md) --------------------------------------------------------------------------

const CROSSING = [['busy', 'Nothing: only that it answered'], ['labels', 'A short label'], ['answers', 'A short cleaned answer']];
const ACTIONS = [['read', 'Read only: answer questions'], ['draft', 'Draft things for you to send'], ['act', 'Act after asking you']];
const OUT = [['full', 'Open: Delta can read what’s in it'], ['cleaned', 'Sealed: Delta sees only an outline, and answers with the private parts taken out'], ['structure', 'Sealed: Delta sees only an outline (times, kinds, counts)']];
// What may come in from the other workspaces (WorkspaceSettings.InParts). Unset: everything into an Open one, else busy times and How I work.
const IN = [['busy', 'Your busy times'], ['howIWork', 'Your rules'], ['titles', 'Event titles'], ['aboutYou', 'About you'], ['directory', 'The directory (who’s who)'], ['loops', 'Your open to-dos (to link its own to)'], ['rules', 'How to spot your items (rules learned from the Open spaces)']];
const incoming = s => s.in ?? ((s.out ?? 'cleaned') === 'full' ? IN.map(i => i[0]) : ['busy', 'howIWork', 'rules']);

/** Delta Host on this server: whether it runs, and the workspaces it runs (none when it isn't installed). */
const hostStatus = () => api('GET', '/host').catch(() => ({ running: false, workspaces: [] }));
const HOSTED = { running: ['Running', 'ok'], starting: ['Starting', 'warn'], stopping: ['Stopping', 'warn'], stopped: ['Stopped', 'warn'], paused: ['Paused', 'warn'] };

async function loadWorkspaces() {
  const [list, st, host] = await Promise.all([api('GET', '/workspaces'), seal.status().catch(() => null), hostStatus()]);
  navList = list;
  drawNav();
  const tiles = list.map(w => {
    const settings = JSON.parse(w.settings || '{}');
    const hosted = host.workspaces.find(x => x.name === w.name);
    const state = hosted && hosted.state !== 'running' ? HOSTED[hosted.state] ?? [hosted.state, 'warn']
      : !w.approved ? ['Waiting for approval', 'warn'] : w.online ? ['Online', 'ok'] : ['Out of touch', 'warn'];
    return h('a', { class: 'card ws-tile', href: workspaceHref(w.name) },
      h('div', { class: 'ws-tile-head' }, h('span', { class: 'row-icon' }, icon(openOrSealed(settings).icon, 20)), h('h2', { text: workspaceTitle(w.name) }), sealLabel(settings), pill(...state)),
      h('p', { class: 'secondary', text: flowSummary(settings) }),
      h('p', { class: 'secondary', text: `${ACTIONS.find(a => a[0] === (settings.actions ?? 'read'))?.[1]} · keeps items ${settings.keepDays ? `${settings.keepDays} days` : 'with no limit'}` }),
      h('p', { class: 'hint', text: `${w.online ? 'Connected' : seen(w)}${w.settingsSigned ? '' : ' · on its default settings'}` }));
  });
  tiles.push(h('button', { class: 'card ws-tile add', type: 'button', onclick: addWorkspace },
    icon('add', 24), h('span', { class: 'title', text: 'Add a space' }),
    h('span', { class: 'hint', text: host.running ? 'On this server, or another machine (a work laptop)' : 'On a machine of yours (a work laptop)' })));
  els.workspaces.replaceChildren(...[
    h('div', { class: 'tile-grid' }, tiles),
    host.running && runsInstall() ? h('section', { class: 'card' }, h('div', { class: 'rows' }, hostSummary(host, !!st?.approved))) : null,
  ].filter(Boolean));
  return list;
}

/** Delta Host's row: what it runs here, GitHub release update check, and 1-click update of Delta + workspaces + client builds. */
function hostSummary(host, can) {
  const n = host.workspaces.length;
  const rel = host.release;
  const verText = host.version ? `v${host.version}` : '';
  const pieces = [
    `Runs ${n ? `${n} space${n === 1 ? '' : 's'}` : 'no spaces yet'} on this server${verText ? ` · ${verText}` : ''}`,
    rel?.repo ? `Releases: ${rel.repo}${rel.hasToken ? ' (private token set)' : ''}` : null,
    rel?.updateAvailable && rel.latestVersion ? `Update available: v${rel.latestVersion}` : (rel?.latestVersion ? `Up to date (latest v${rel.latestVersion})` : null),
    rel?.error ? `Last check: ${rel.error}` : null,
  ].filter(Boolean);

  const actions = [];
  if (rel?.updateAvailable && rel.latestVersion) {
    actions.push(pill(`v${rel.latestVersion} ready`, 'warn'));
  }
  if (can && rel?.updateAvailable && rel.hasServer) {
    actions.push(button(`Update Delta to v${rel.latestVersion}`, { kind: 'primary small', onclick: async () => {
      const extras = [rel.hasDesktop ? 'Desktop' : null, rel.hasWorkspace ? 'Laptop space' : null, rel.hasPhone ? 'Android' : null].filter(Boolean);
      const clientMsg = extras.length ? ` and publishes signed updates for ${extras.join(', ')}` : '';
      const ok = await confirmDialog(`Update Delta to v${rel.latestVersion}?`,
        `Delta Host downloads v${rel.latestVersion} from ${rel.repo}, verifies SHA-256 checksums, swaps Delta & Delta Host (rolling back automatically if health checks fail), updates hosted spaces${clientMsg}. Takes 1–2 minutes.`,
        { ok: `Update to v${rel.latestVersion}` });
      if (ok) {
        toast(`Updating Delta to v${rel.latestVersion}…`);
        if (await attempt("Couldn't update Delta", () => seal.askHost('update-server'))) {
          toast(`Delta updated to v${rel.latestVersion}.`);
          loadWorkspaces();
        }
      }
    } }));
  }
  if (can) {
    actions.push(button('Check for updates', { kind: 'soft small', onclick: async () => {
      toast('Checking GitHub Releases…');
      if (await attempt("Couldn't check for updates", () => seal.askHost('check-updates'))) {
        loadWorkspaces();
      }
    } }));
    actions.push(button('Release source', { kind: 'ghost small', onclick: () => configureReleases(rel) }));
  }
  if (can && n) {
    actions.push(button('Update spaces', { kind: 'ghost small', onclick: async () => {
      const ok = await confirmDialog('Update the spaces on this server?',
        `Each one stops, gets the app Delta runs now${verText ? ` (${verText})` : ''}, and starts again if it was running. A minute or so.`, { ok: 'Update' });
      if (ok && await attempt("Couldn't update them", () => seal.askHost('update'))) { toast('Updated.'); loadWorkspaces(); }
    } }));
  }
  const line = row('home', 'Delta Host', pieces.join(' · '), h('div', { class: 'row-actions' }, actions));
  if (rel?.updateAvailable && rel.notes) {
    line.querySelector('.text').append(h('div', { class: 'sub', text: rel.notes }));
  }
  return line;
}

async function configureReleases(rel) {
  const repo = h('input', { value: rel?.repo ?? 'uncled1023/DeltaAgent', autocomplete: 'off', spellcheck: false, placeholder: 'owner/repo' });
  const token = h('input', { type: 'password', autocomplete: 'off', spellcheck: false, placeholder: rel?.hasToken ? 'Leave empty to keep stored token' : 'Optional: GitHub PAT for private repos' });
  const clearToken = h('input', { type: 'checkbox' });
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const ok = await dialog({
    title: 'GitHub Release source',
    body: [
      h('p', { class: 'hint', text: 'Delta Host checks this GitHub repository for releases built with scripts/release.ps1. Signed by this approved browser and stored in host-private (unreadable by Delta).' }),
      field('Repository (owner/repo)', repo),
      field('GitHub token (optional)', token, { hint: 'Only needed if the repository is private (fine-grained token with Contents: Read).' }),
      rel?.hasToken ? h('label', { class: 'written-down' }, clearToken, ' Remove saved GitHub token') : null,
      status,
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: close => close(false) },
      { label: 'Save & check', kind: 'primary', onclick: async () => {
        status.textContent = 'Saving and checking GitHub…';
        try {
          await seal.askHost('configure-releases', null, {
            repo: repo.value.trim(),
            token: token.value.trim() || undefined,
            clearToken: clearToken.checked,
          });
          return true;
        } catch (e) { status.textContent = e.message; return false; }
      } },
    ],
  });
  if (ok) { toast('Release source saved.'); loadWorkspaces(); }
}

const seen = w => w.online ? 'connected' : w.lastSeen ? `last there ${when(w.lastSeen)}` : 'never connected';
const flowSummary = s => OUT.find(o => o[0] === (s.out ?? 'cleaned'))?.[1] ?? '';

// ---- one workspace's page: its state, connectors, model, what flows, attention, desks -------------------------------

const ATTENTION = [['interrupt', 'Interrupt when it can’t wait'], ['nudge', 'At most a nudge, within the caps'], ['quiet', 'Never buzz: only quietly, in the app']];

async function workspacePage(name) {
  shownWorkspace = name;
  els.wsPanels = null;
  placeholder(els.wsPage, 'Loading…');
  const [list, st, host] = await Promise.all([api('GET', '/workspaces'), seal.status().catch(() => null), hostStatus()]);
  if (shownWorkspace !== name) return;
  const w = list.find(x => x.name === name);
  if (!w) { placeholder(els.wsPage, `There's no ${name} space here. It may have been removed.`, 'bad'); return; }
  const fp = await seal.workspaceFingerprint(w.name, w.signPub);
  const settings = JSON.parse(w.settings || '{}');
  const can = !!st?.approved;
  // Its connectors, model and desks are asked for sealed, for it alone: only from an approved browser, once it's approved.
  const locked = !can || !w.approved;
  const title = workspaceTitle(name);
  const parts = {
    status: h('div', { class: 'rows' }),
    connectors: h('div', { class: 'stack' }), connected: h('div', { class: 'stack' }), model: h('div', { class: 'stack' }),
    flow: h('div', { class: 'stack' }), flowIn: h('div', { class: 'stack' }), attention: h('div', { class: 'stack' }), desks: h('div', { class: 'stack' }),
  };
  const approval = w.approved ? pill('Approved', 'ok')
    : can ? button('Approve', { kind: 'primary small', onclick: () => approveWorkspace(w, fp) }) : pill('Waiting for approval', 'warn');
  const hosted = host.workspaces.find(x => x.name === name);
  parts.status.append(row(w.online ? 'check' : 'warning', w.online ? 'Connected' : 'Out of touch', w.online ? flowSummary(settings) : `${seen(w)} · ${flowSummary(settings)}`,
    pill(w.online ? 'Online' : 'Offline', w.online ? 'ok' : 'warn')));
  if (!w.approved) parts.status.append(row('info', 'Its identity', `Approve it only if its machine shows ${fp}`, approval));
  if (!locked) {
    const engineRow = row('bolt', 'Reading', 'Asking…');
    parts.engine = engineRow.querySelector('.sub');
    parts.status.append(engineRow);
  }
  if (hosted) parts.status.append(hostedRow(w, hosted, can));
  const lockedNote = () => h('section', { class: 'card' }, h('p', { class: 'hint', text: !can
    ? 'Shown once this browser is approved (on the phone: Settings → Devices and security). They travel encrypted, for the space alone.'
    : `Shown once ${title} is approved (on its Overview).` }));
  const goTo = (tab, label) => h('a', { class: 'btn soft small', href: workspaceHref(name, tab), text: label });
  // What Delta sees and does, in a few words (changed on the Privacy tab).
  const sees = h('div', { class: 'rows' },
    row(openOrSealed(settings).icon, flowSummary(settings), (settings.out ?? 'cleaned') === 'full' ? 'Its items reach Delta whole' : 'The rest goes only to your devices, encrypted'),
    row('bolt', ACTIONS.find(a => a[0] === (settings.actions ?? 'read'))?.[1] ?? '', 'What Delta may do through it'),
    row('history', settings.keepDays ? `Keeps its items ${settings.keepDays} days` : 'Keeps its items with no limit', 'Its encrypted items on Delta'));
  if (locked) parts.connected.append(h('p', { class: 'hint', text: lockedNote().textContent }));
  els.wsPanels = {
    name,
    overview: h('div', { class: 'card-grid' },
      card('Status', parts.status),
      card('Connections', parts.connected, locked ? null : h('div', {}, goTo('connectors', 'Manage connections'))),
      card('What Delta sees and does', sees, h('div', {}, goTo('privacy', 'Change'))),
      card('Attention', parts.attention)),
    connectors: locked ? lockedNote() : h('div', { class: 'stack' }, parts.connectors),
    privacy: h('div', { class: 'card-grid two' },
      card('What Delta sees and does', parts.flow),
      card('What comes in from your other spaces', parts.flowIn)),
    model: locked ? lockedNote() : h('div', { class: 'card-grid two' }, card('Model', parts.model), card('Desks', parts.desks)),
    advanced: h('div', { class: 'card-grid' },
      card('Its identity', h('div', { class: 'rows' }, row('info', 'Fingerprint', fp, approval)),
        h('p', { class: 'hint', text: `On its machine, its window shows the same (open Delta Workspace from its Start menu; on a server, Delta.Agent.exe workspace --name ${name} status).` })),
      card('What crossed', h('p', { class: 'hint', text: 'Its log, a day at a time: what Delta asked it, and exactly what went back.' }),
        h('div', {}, button('Open its log', { kind: 'soft small', onclick: () => workspaceAudit(w) }))),
      card(`Remove ${title}`,
        h('p', { class: 'hint', text: `Its pairing ends, and Delta forgets its identity, settings and the ${w.sealedItems} item(s) it sent. Its own data stays on its machine.` }),
        hosted ? h('p', { class: 'hint', text: can ? 'Delta Host also removes its service on this server; its data folder stays.' : 'Its service on this server keeps running: approve this browser to have Delta Host remove it too.' }) : null,
        ...(inApp() ? onWebsite(`Removing ${title}`, workspaceHref(name, 'advanced'))
          : [h('div', {}, button(`Remove ${title}`, { kind: 'danger small', onclick: () => removeWorkspace(w, hosted && can) }))]))),
  };
  els.wsTabs = h('nav', { class: 'tabs', attrs: { 'aria-label': `${title}'s settings` } },
    TABS.map(([key, label]) => h('a', { class: 'tab', href: workspaceHref(name, key), dataset: { tab: key }, text: label })));
  const { name: _, ...panels } = els.wsPanels;
  els.wsPage.replaceChildren(els.wsTabs, ...Object.values(panels));
  switchTab();
  flowSettings(w, settings, parts.flow, parts.flowIn, can);
  guard(() => workspaceAttention(w, parts.attention), parts.attention);
  if (locked) return;
  await workspaceConnectors(w, parts);
}

/** Shows the workspace's tab the address names (its overview if none). */
function switchTab() {
  if (!els.wsPanels) return;
  for (const [key] of TABS) els.wsPanels[key].hidden = key !== wsTab;
  for (const a of els.wsTabs.children) {
    if (a.dataset.tab === wsTab) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  }
}

/** A workspace Delta Host runs on this server: its service's state, and starting or stopping it. */
function hostedRow(w, hosted, can) {
  const [label, tone] = HOSTED[hosted.state] ?? [hosted.state, 'warn'];
  const running = hosted.state === 'running';
  const act = can ? button(running ? 'Stop' : 'Start', { kind: 'soft small', onclick: async () => {
    if (running && !await confirmDialog(`Stop ${workspaceTitle(w.name)}?`, 'It stops reading and answering until you start it again. Its data stays.', { ok: 'Stop' })) return;
    if (await attempt(`Couldn't ${running ? 'stop' : 'start'} it`, () => seal.askHost(running ? 'stop' : 'start', w.name))) {
      toast(running ? 'Stopped.' : 'Started.');
      workspacePage(w.name);
    }
  } }) : null;
  return row('home', 'On this server', `Delta Host runs it here · ${label.toLowerCase()}`, h('div', { class: 'row-actions' }, [pill(label, tone), act].filter(Boolean)));
}

/** How much this workspace may interrupt; Delta applies it to what the workspace hands it. */
async function workspaceAttention(w, box) {
  const s = await api('GET', '/delta/settings');
  const level = h('select', {}, ATTENTION.map(([v, label]) => h('option', { value: v, text: label })));
  level.value = s.attention?.[w.name] ?? 'interrupt';
  level.addEventListener('change', async () => {
    if (await attempt("Couldn't save it", () => api('PUT', '/delta/settings', { attention: { [w.name]: level.value } }))) toast('Saved.');
  });
  box.replaceChildren(field(`What ${workspaceTitle(w.name)} may do to get your attention`, level,
    { hint: `An interrupt is for what can't wait (a flight within hours changed). Nudges go through the caps: ${s.dailyNudgeBudget} a day from every space together, none from ${s.quietStart} to ${s.quietEnd}.` }));
}

// ---- a workspace's connectors (docs/orchestrator.md, "Connectors") -----------------------------------------------------
// Set up from here, never on its machine: each request is encrypted on this browser for the workspace and signed, so the
// passwords and tokens in it pass through Delta unread. The workspace tries each before keeping it, answers encrypted for
// your devices, and restarts to use it.

const whoseText = whose => whose === 'mine' ? 'yours' : whose === 'birthdays' ? 'birthdays' : `${whose}'s, shared with you`;

const ENGINE = {
  running: 'Running, on its own Claude account',
  'no-key': 'Not yet: it needs its model key (Model and desks)',
  'nothing-connected': 'Not yet: nothing is connected',
};

/** Its connectors, model and desks, as it describes them (one sealed request); each change redraws all three. */
async function workspaceConnectors(w, parts) {
  const body = parts.connectors;
  placeholder(body, `Asking ${w.name}…`);

  // One request, sealed for the workspace; its answer, or an error saying why not.
  const ask = async request => {
    const reply = await seal.setup(w.name, request);
    if (!reply.ok) throw new Error(reply.error ?? 'The space refused.');
    return reply;
  };
  // A small form whose Save sends a request; it stays open (with the reason) until the workspace takes it.
  const form = async (title, controls, build, ok = 'Save') => {
    const note = h('p', { class: 'hint', hidden: true });
    const reply = await dialog({
      title,
      body: [...controls, note],
      actions: [{ label: 'Cancel', kind: 'ghost', onclick: close => close(null) }, { label: ok, kind: 'primary', onclick: async () => {
        note.className = 'hint';
        note.textContent = `Trying it on ${w.name}…`;
        note.hidden = false;
        try {
          return await ask(build());
        } catch (e) {
          note.className = 'empty bad';
          note.textContent = e.message;
          return false;
        }
      } }],
    });
    return reply ?? null;
  };

  // Giving one to someone else at home (hand-over.js): offered to whoever runs the server, once somebody else is in the shared workspace.
  const places = await pageWorkspaces().catch(() => null);
  const house = places?.house;
  const canGive = runsInstall() && !!house && Object.keys(places.people?.[house] ?? {}).length > 0;
  const giveAway = async (kind, name, title) => {
    try {
      const { give } = await import('./hand-over.js');
      if (await give(w.name, house, { kind, name, title })) again();
    } catch (e) { toast(e.message); }
  };
  const again = () => workspaceConnectors(w, parts);

  // Sharing your own calendars at home (calendar-sharing.js): from any workspace but the shared one.
  const ownCalendars = !!house && house !== w.name;
  const shareOwn = () => ownCalendars ? button('Share at home', { kind: 'soft small', onclick: async () => {
    if (await (await import('./calendar-sharing.js')).shareCalendars(w.name)) again();
  } }) : null;
  // Who sees them, filled in when it's known: the calendars may be slow to answer.
  const seenBy = [];
  const whoSees = those => { if (!ownCalendars) return null; const line = h('p', { class: 'secondary', hidden: true }); seenBy.push({ line, those }); return line; };
  const showSeenBy = async () => {
    const lines = seenBy.splice(0);
    if (!lines.length) return;
    const { calendarShares, sharedText } = await import('./calendar-sharing.js');
    const state = await calendarShares();
    for (const { line, those } of lines) { const text = sharedText(state, w.name, those); if (text) { line.textContent = text; line.hidden = false; } }
  };

  const draw = d => {
    const ha = d.homeAssistant;
    const haSummary = ha && [
      ha.calendars.length ? `${ha.calendars.length} of your calendars` : null,
      Object.keys(ha.shared ?? {}).length ? `calendars of ${Object.keys(ha.shared).join(', ')}` : null,
      ha.birthdays?.length ? 'birthdays' : null,
      Object.keys(ha.todos ?? {}).length ? `to-do lists ${Object.keys(ha.todos).join(', ')}` : null,
      ha.people?.length ? `${ha.people.length === 1 ? '1 person' : `${ha.people.length} people`} followed` : null,
      ha.homeControl ? 'runs the house' : null,
      ha.shoppingInbox ? `shopping from ${ha.shoppingInbox}` : null,
    ].filter(Boolean).join(' · ');
    if (shownWorkspace !== w.name) return;  // the page moved on
    const up = d.update;
    const connected = [
      // Its program, where it updates itself from Delta (the workspace for another computer).
      up ? connectorCard('refresh', `${w.name}'s program`, [
        up.ready ? `Version ${up.running} · version ${up.ready} is ready, checked and signed by your Delta.` : `Version ${up.running} · up to date.`,
        up.problem ? `Last check: ${up.problem}` : null,
        up.mode === 'auto' ? 'A new version goes in by itself.' : 'A new version waits for you to say so here (or on the phone).',
      ], [
        up.ready ? button(`Update to ${up.ready}`, { kind: 'primary small', onclick: async () => {
          try { await ask({ op: 'update-apply' }); toast(`${w.name} is updating to ${up.ready}: it's back in a minute.`); } catch (e) { toast(e.message); }
        } }) : null,
        button('Check now', { kind: 'soft small', onclick: async () => { try { redraw(await ask({ op: 'update-check' })); } catch (e) { toast(e.message); } } }),
        button(up.mode === 'auto' ? 'Ask me first' : 'Update by itself', { kind: 'ghost small', onclick: async () => {
          try { redraw(await ask({ op: 'update-mode', mode: up.mode === 'auto' ? 'ask' : 'auto' })); } catch (e) { toast(e.message); }
        } })].filter(Boolean)) : null,
      ha ? connectorCard('home', 'Home Assistant', [ha.url, haSummary, ha.calendars.length ? whoSees(id => ha.calendars.includes(id)) : null], [
        ha.calendars.length ? shareOwn() : null,
        button('Change', { kind: 'soft small', onclick: () => homeAssistant(ha) }),
        d.others && (ha.calendars.length || Object.keys(ha.shared ?? {}).length || ha.birthdays?.length) ? button('Whose calendars', { kind: 'soft small', onclick: whoseCalendars }) : null,
        button('Remove', { kind: 'ghost small', onclick: () => remove('Home Assistant', { op: 'ha-remove' }) })].filter(Boolean)) : null,
      d.google ? connectorCard('cloud', 'Google', [d.google.account,
        d.google.needs ? 'Google stopped taking its sign-in: sign in again.' : 'Gmail, Calendar, Drive and Docs, read only and read live through Google’s own servers. Nothing is kept.',
        d.google.kind === 'web' ? 'Signed in from your devices (a Web client)' : `Signed in on ${w.name}'s computer (a Desktop client)`], [
        button('Sign in again', { kind: d.google.needs ? 'primary small' : 'soft small', onclick: () => googleAgain(d) }),
        button('Check', { kind: 'soft small', onclick: () => googleStatus(true) }),
        button('Change client', { kind: 'ghost small', onclick: () => googleSignIn(d) }),
        canGive ? button('Give to someone', { kind: 'soft small', onclick: () => giveAway('google', d.google.account, d.google.account) }) : null,
        button('Sign out', { kind: 'ghost small', onclick: () => remove('the Google account', { op: 'google-remove' }) })].filter(Boolean)) : null,
      d.googleCalendar ? connectorCard('event', 'Google Calendar', [d.googleCalendar.account,
        'Read, create, update, RSVP and let Delta block prep/travel time directly on your calendar.',
        d.googleCalendar.kind === 'web' ? 'Signed in from your devices (a Web client)' : `Signed in on ${w.name}'s computer (a Desktop client)`,
        whoSees(id => id.startsWith('google:'))], [
        shareOwn(),
        button('Sign in again', { kind: 'soft small', onclick: () => gcalAgain(d) }),
        button('Change client', { kind: 'ghost small', onclick: () => gcalSignIn(d) }),
        canGive ? button('Give to someone', { kind: 'soft small', onclick: () => giveAway('googleCalendar', d.googleCalendar.account, d.googleCalendar.account) }) : null,
        button('Sign out', { kind: 'ghost small', onclick: () => remove('Google Calendar', { op: 'gcal-remove' }) })].filter(Boolean)) : null,
      d.garmin ? connectorCard('walk', 'Garmin Connect', [d.garmin.account,
        d.garmin.pythonReady ? 'Sleep, HRV, Body Battery, resting HR, stress, steps and workouts.' : 'Python venv not found yet: re-run install-service.ps1 as Administrator.'], [
        button('Reconnect / tokens', { kind: 'soft small', onclick: () => garminSignIn(d) }),
        canGive ? button('Give to someone', { kind: 'soft small', onclick: () => giveAway('garmin', d.garmin.account, 'Garmin Connect') }) : null,
        button('Disconnect', { kind: 'ghost small', onclick: () => remove('Garmin Connect', { op: 'garmin-remove' }) })].filter(Boolean)) : null,
      ...(d.ical ?? []).map(c => connectorCard('event', `${workspaceTitle(c.name)} calendar`, [`From its iCal address, read only · ${whoseText(c.whose)}`,
        c.whose === 'mine' ? whoSees(id => id === `ical:${c.name}`) : null], [
        c.whose === 'mine' ? shareOwn() : null,
        button('Change', { kind: 'soft small', onclick: () => icalCalendar(d, c) }),
        d.others ? button('Whose calendars', { kind: 'soft small', onclick: whoseCalendars }) : null,
        canGive ? button('Give to someone', { kind: 'soft small', onclick: () => giveAway('ical', c.name, `the ${c.name} calendar`) }) : null,
        button('Remove', { kind: 'ghost small', onclick: () => remove(`the ${c.name} calendar`, { op: 'ical-remove', name: c.name }) })].filter(Boolean))),
      ...d.mail.map(m => connectorCard('mail', m.address, [`Mail · ${m.imapHost} · reads ${(m.folders ?? ['INBOX']).join(', ')}`], [
        button('Folders', { kind: 'soft small', onclick: () => folders(m) }),
        button('Password', { kind: 'soft small', onclick: () => mail(m) }),
        canGive ? button('Give to someone', { kind: 'soft small', onclick: () => giveAway('mail', m.name, m.address) }) : null,
        button('Remove', { kind: 'ghost small', onclick: () => remove(`the ${m.address} mailbox`, { op: 'mail-remove', name: m.name }) })].filter(Boolean))),
      d.monarch ? connectorCard('money', 'Monarch', [d.monarchAccounts
        ? `Finances, read-only: ${d.monarchAccounts.length === 1 ? '1 account' : `${d.monarchAccounts.length} accounts`} (not the budget)`
        : 'Finances, read-only: every account and the budget'], [
        button('Accounts', { kind: 'soft small', onclick: monarchAccounts }),
        button('Sign in again', { kind: 'soft small', onclick: monarch }),
        canGive ? button('Give to someone', { kind: 'soft small', onclick: () => giveAway('monarch', 'Monarch', 'Monarch') }) : null,
        button('Remove', { kind: 'ghost small', onclick: () => remove('Monarch', { op: 'monarch-remove' }) })].filter(Boolean)) : null,
      d.bridge ? connectorCard('sms', 'Message bridges', ["Google Messages and Messenger, from its machine's bridge (not Delta's)"], [
        button('Status', { kind: 'soft small', onclick: bridgeStatus }),
        button('Re-pair Google Messages', { kind: 'soft small', onclick: pair }),
        button('Remove', { kind: 'ghost small', onclick: () => remove('the message bridges', { op: 'bridge-remove' }) })]) : null,
      d.maps ? connectorCard('car', 'Google Maps', ['Travel times with traffic'], [
        button('Replace key', { kind: 'soft small', onclick: maps }),
        button('Remove', { kind: 'ghost small', onclick: () => remove('the Maps key', { op: 'maps-remove' }) })]) : null,
      d.localModel ? connectorCard('bolt', 'Local model', [`${d.localModel.model} at ${d.localModel.url}`, 'Jobs carrying what only it may see run here'], [
        button('Change', { kind: 'soft small', onclick: () => localModel(d) }),
        button('Remove', { kind: 'ghost small', onclick: () => remove('the local model', { op: 'local-remove' }) })]) : null,
    ].filter(Boolean);
    parts.engine.textContent = ENGINE[d.engine] ?? d.engine;
    const names = [ha ? 'Home Assistant' : null, d.google ? `Google (${d.google.account})` : null, d.googleCalendar ? `Google Calendar (${d.googleCalendar.account})` : null, d.garmin ? `Garmin (${d.garmin.account})` : null, ...(d.ical ?? []).map(c => `${workspaceTitle(c.name)} calendar`), ...d.mail.map(m => m.address), d.monarch ? 'Monarch' : null, d.bridge ? 'Message bridges' : null,
      d.maps ? 'Google Maps' : null, d.localModel ? 'Local model' : null].filter(Boolean);
    parts.connected.replaceChildren(names.length
      ? h('div', { class: 'chips' }, names.map(n => h('span', { class: 'chip', text: n })))
      : h('p', { class: 'secondary', text: 'Nothing connected yet.' }));
    body.replaceChildren(
      h('p', { class: 'hint', text: `What you type here is encrypted for ${w.name} on this browser; Delta passes it on unread. After a change, ${w.name} restarts to use it.` }), waiting,
      h('div', { class: 'tile-grid' }, ...connected,
        h('button', { class: 'card connector add', type: 'button', onclick: () => addConnector(d) },
          icon('add', 24), h('span', { class: 'title', text: 'Add a connection' }),
          h('span', { class: 'hint', text: 'Google Calendar, Garmin Connect, a Google account, iCal calendar, mailbox, Home Assistant, Monarch, message bridges, Google Maps or a local model' }))));
    drawModel(d);
    drawDesks(d);
    showWaiting(d);
    showSeenBy();
  };

  // What waits for someone: for whoever it's for, on their own workspace; and for whoever runs the shared one, there.
  const waiting = h('div', {});
  async function showWaiting(d) {
    try {
      if (d.handed?.length) waiting.replaceChildren((await import('./hand-over.js')).waitingHere(w.name, places?.default, d.handed, again));
      else if (!runsInstall() && house && house !== w.name) {
        const { waitingFor } = await import('./hand-over.js');
        waiting.replaceChildren(...[await waitingFor(house, w.name, again)].filter(Boolean));
      } else waiting.replaceChildren();
    } catch { waiting.replaceChildren(); }  // the shared one is out of touch, or not connected here
  }

  // Whose a new mailbox or calendar is, in a shared workspace.
  const ownerField = d => {
    if (!d.members?.length) return { value: () => undefined, node: null, onchange: () => {} };
    const who = h('select', {}, h('option', { value: '', text: `Shared: ${workspaceTitle(w.name)} reads it` }), d.members.map(m => h('option', { value: m.id, text: `${m.name}’s own: only their Delta reads it` })));
    return { value: () => who.value || undefined, onchange: f => who.addEventListener('change', f), node: field('For', who, { hint: 'Someone’s own waits here, unread, until they connect it in their Settings.' }) };
  };

  // Its model account: its own key (billed apart from Delta's), what it answers and cleans with, its background budget.
  const drawModel = d => {
    const pick = value => {
      const s = h('select', {}, (d.models ?? []).map(m => h('option', { value: m.model, text: m.label })));
      s.value = value;
      return s;
    };
    const answers = pick(d.model);
    const cleans = pick(d.cleanerModel);
    const budget = h('input', { type: 'number', min: 0, step: 100000, value: d.budget ?? '', placeholder: 'The same as Delta’s' });
    parts.model.replaceChildren(
      h('div', { class: 'rows' }, row('lightbulb', 'Claude account', d.foundry?.problem ? d.foundry.problem : !d.key ? 'None yet: it can\'t read or answer without one'
        : d.foundry?.claudeCode ? (d.foundry.problem ?? `Microsoft Foundry, as Claude Code on its computer is set up: ${d.foundry.resource}, ${d.foundry.signIn}`)
        : d.foundry ? `Microsoft Foundry: ${d.foundry.resource}, ${d.foundry.account ? 'signed in with its computer\'s Azure account' : 'with an API key'}`
          : d.serversKey ? 'The key of whoever runs this server. What it uses counts in your daily limit there, if you have one.'
            : 'Its own Anthropic key, billed apart from Delta',
        button(d.key ? 'Change' : 'Set', { kind: 'soft small', onclick: () => setKey(d) }))),
      field('Answers with', answers, { hint: `What ${w.name} answers Delta and you with.` }),
      field('Cleans with', cleans, { hint: 'What checks an answer is clean before it reaches Delta.' }),
      field('Background reading (tokens a day)', budget, { hint: 'Its mail, notes and checks pause until midnight past it. Empty: the same as Delta’s.' }),
      button('Save', { kind: 'primary small', onclick: async () => {
        try {
          draw(await ask({ op: 'model-save', model: answers.value, cleaner: cleans.value, budget: budget.value === '' ? null : Number(budget.value) }));
          toast(`Saved. ${workspaceTitle(w.name)} restarts to use it.`);
        } catch (e) { toast(`Couldn't save it: ${e.message}`); }
      } }));
  };

  // The desks it runs on its own data (those that read every workspace, the daily review, are Delta's).
  const drawDesks = d => {
    const boxes = (d.desks ?? []).map(x => ({ x, on: h('input', { type: 'checkbox', checked: !!x.on }) }));
    parts.desks.replaceChildren(
      h('p', { class: 'hint', text: `The desks ${w.name} runs on its own data, each a specialist that watches one area.` }),
      ...(boxes.length ? boxes.map(b => h('label', { class: 'written-down' }, b.on, ` ${b.x.title ?? b.x.name}`))
        : [h('p', { class: 'secondary', text: 'There are no desks it can run.' })]),
      boxes.length ? button('Save', { kind: 'primary small', onclick: async () => {
        try {
          draw(await ask({ op: 'desks-save', desks: boxes.filter(b => b.on.checked).map(b => b.x.name) }));
          toast(`Saved. ${workspaceTitle(w.name)} restarts to run them.`);
        } catch (e) { toast(`Couldn't save them: ${e.message}`); }
      } }) : null);
  };
  const redraw = reply => { if (reply) draw(reply); return reply; };

  /** Pick what to connect, then its setup walks through what it needs. One of each, but any number of mailboxes. */
  async function addConnector(d) {
    const kinds = [
      { icon: 'home', title: 'Home Assistant', what: 'Your calendars, to-do and shopping lists, who’s home, and running the house.',
        need: 'its address and a long-lived access token (your profile → Security)', has: !!d.homeAssistant, start: () => homeAssistant(null) },
      { icon: 'cloud', title: 'A Google account', what: 'A company’s Google Workspace: Gmail, Calendar, Drive and Docs, read only, read live through Google’s own servers when it answers.',
        need: 'an OAuth client from Google’s personal mode onboarding (its client ID and secret): a Web application one to sign in from any device, or a Desktop app one to sign in on this space’s computer', has: !!d.google, start: () => googleSignIn(d) },
      { icon: 'event', title: 'Google Calendar (read & write)', what: 'Direct personal Google Calendar: read, create, update, RSVP and let Delta block prep and travel time.',
        need: 'a Google Cloud OAuth client (client ID and secret) with the Google Calendar API enabled', has: !!d.googleCalendar, start: () => gcalSignIn(d) },
      { icon: 'walk', title: 'Garmin Connect', what: 'Sleep, HRV, Body Battery, resting HR, stress, steps and workouts for readiness-aware mornings and coaching.',
        need: 'your Garmin Connect email and password (or OAuth tokens); your password is never saved, only the OAuth tokens', has: !!d.garmin, start: () => garminSignIn(d) },
      { icon: 'event', title: 'A calendar', what: 'Reads a Google calendar from its secret iCal address: meetings, with their changes and cancellations. Read only.',
        need: 'the calendar’s secret address in iCal format (Google Calendar on a computer → Settings → the calendar → Integrate calendar)', start: () => icalCalendar(d, null) },
      { icon: 'mail', title: 'A mailbox', what: 'Reads its mail: what needs a reply, bookings, packages and bills.',
        need: 'the address and an app password (for Gmail: Google account → Security → App passwords)', start: () => addMailbox(d) },
      { icon: 'money', title: 'Monarch', what: 'Your finances, read-only: transactions, balances, bills and the budget.',
        need: 'signing in to Monarch in a new tab', has: !!d.monarch, start: monarch },
      { icon: 'sms', title: 'Message bridges', what: 'Google Messages and Messenger, from the bridge on its machine.',
        need: 'the bridge running on its machine; Messenger logs in from the phone', has: !!d.bridge, start: connectBridge },
      { icon: 'car', title: 'Google Maps', what: 'Travel times with traffic, in chat and for leaving on time.',
        need: 'an API key with the Routes API, Places API (New) and Maps Static API on', has: !!d.maps, start: maps },
      { icon: 'bolt', title: 'A local model', what: 'Runs jobs on your own GPU (Ollama), for what its cloud model may not see.',
        need: 'Ollama’s address, with a model pulled', has: !!d.localModel, start: () => localModel(d) },
    ];
    let close;
    const chosen = await dialog({
      title: `Add a connection to ${workspaceTitle(w.name)}`, wide: true, closer: c => { close = c; },
      body: [h('div', { class: 'picker' }, kinds.map(k => h('button', { class: 'picker-item', type: 'button', disabled: !!k.has, onclick: () => close(k) },
        h('span', { class: 'row-icon' }, icon(k.icon, 20)),
        h('span', { class: 'text' }, h('span', { class: 'title', text: k.has ? `${k.title} (connected)` : k.title }),
          h('span', { class: 'sub', text: k.what }), h('span', { class: 'sub need', text: `You’ll need ${k.need}.` })))))],
      actions: [{ label: 'Cancel', kind: 'ghost', onclick: c => c(null) }],
    });
    if (chosen) await chosen.start();
  }

  /** A new mailbox: its address and password, then which of its folders to read. */
  async function addMailbox(d) {
    const before = new Set(d.mail.map(m => m.name));
    const reply = await mail(null, d);
    const added = reply?.mail?.find(m => !before.has(m.name));
    if (added) await folders(added);
  }

  function connectorCard(kind, title, lines, actions) {
    return h('section', { class: 'card connector' },
      h('div', { class: 'connector-head' }, h('span', { class: 'row-icon' }, icon(kind, 20)), h('h2', { text: title })),
      ...lines.filter(Boolean).map(t => t instanceof Node ? t : h('p', { class: 'secondary', text: t })),
      h('div', { class: 'row-actions' }, actions));
  }

  // Its Claude account: an Anthropic key of its own, or a company's Microsoft Foundry (with a key, or its computer's Azure sign-in).
  async function setKey(d) {
    const f = d.foundry;
    const service = h('select', {}, h('option', { value: 'anthropic', text: 'Anthropic' }), h('option', { value: 'foundry', text: 'Microsoft Foundry (a company’s Azure)' }),
      h('option', { value: 'claudecode', text: 'Use this computer’s Claude Code settings (Foundry)' }));
    service.value = f?.claudeCode ? 'claudecode' : f ? 'foundry' : 'anthropic';
    const fromClaudeCode = h('p', { class: 'hint', text: `${w.name} uses Microsoft Foundry the way Claude Code on its computer does: the same resource, sign-in and deployments, read from there each time (Windows' environment and Claude Code's settings files). Nothing is copied. Change Claude Code's settings there and ${w.name} follows.` });
    const key = h('input', { type: 'password', autocomplete: 'off', placeholder: 'sk-ant-…' });
    const resource = h('input', { value: f?.resource ?? '', placeholder: 'https://….services.ai.azure.com', autocomplete: 'off', spellcheck: false });
    const signIn = h('select', {}, h('option', { value: 'key', text: 'With an API key' }), h('option', { value: 'account', text: 'With the Azure account on its computer' }));
    signIn.value = f?.account ? 'account' : 'key';
    const azureKey = h('input', { type: 'password', autocomplete: 'off', placeholder: f && !f.account ? 'Leave empty to keep the one it has' : '' });
    const named = (value, model) => h('input', { value: f ? value ?? '' : model, autocomplete: 'off', spellcheck: false });
    const [haiku, sonnet, opus] = [named(f?.haiku, 'claude-haiku-5-5'), named(f?.sonnet, 'claude-sonnet-5-5'), named(f?.opus, 'claude-opus-5-5')];
    const anthropic = h('div', { class: 'stack' },
      field('Anthropic API key', key, { hint: `${w.name} uses its own key, billed apart from Delta's. It's tried once before it's kept.` }));
    const azureKeyField = field('API key', azureKey, { hint: 'On the resource’s page in Foundry.' });
    const accountHint = h('p', { class: 'hint', text: `Sign in on ${w.name}'s computer first: az login, or Visual Studio.` });
    const foundry = h('div', { class: 'stack' },
      field('Foundry resource', resource, { hint: 'Its name, or its address from the Foundry page.' }),
      field('Sign in', signIn), azureKeyField, accountHint,
      h('p', { class: 'hint', text: 'What each Claude model is deployed as (Foundry → Deployments). Empty one that isn’t deployed: another one does its work.' }),
      field('Haiku', haiku), field('Sonnet', sonnet), field('Opus', opus));
    const show = () => {
      anthropic.hidden = service.value !== 'anthropic';
      foundry.hidden = service.value !== 'foundry';
      fromClaudeCode.hidden = service.value !== 'claudecode';
      azureKeyField.hidden = signIn.value !== 'key';
      accountHint.hidden = !azureKeyField.hidden;
    };
    service.addEventListener('change', show);
    signIn.addEventListener('change', show);
    show();
    redraw(await form('Its Claude account', [field('Service', service), anthropic, foundry, fromClaudeCode], () => service.value === 'anthropic'
      ? { op: 'set-key', key: key.value }
      : service.value === 'claudecode' ? { op: 'foundry-save', claudeCode: true }
      : { op: 'foundry-save', resource: resource.value, account: signIn.value === 'account', key: signIn.value === 'key' ? azureKey.value : undefined,
        haiku: haiku.value, sonnet: sonnet.value, opus: opus.value }));
  }

  // A Google account: the user's own OAuth client (personal mode, Desktop), then Google's sign-in on the workspace's computer.
  const googleCallback = () => `${location.origin}/api/google/callback`;

  async function googleSignIn(d) {
    const id = h('input', { autocomplete: 'off', spellcheck: false, placeholder: d.google ? 'Leave empty to keep the one it has' : '….apps.googleusercontent.com' });
    const secret = h('input', { type: 'password', autocomplete: 'off', spellcheck: false, placeholder: d.google ? 'Leave empty to keep the one it has' : 'GOCSPX-…' });
    const kind = h('select', {}, h('option', { value: 'web', text: 'Web application: sign in from any of your devices' }),
      h('option', { value: 'desktop', text: `Desktop app: sign in on ${w.name}'s computer` }));
    kind.value = d.google?.kind ?? 'web';
    const where = h('p', { class: 'hint' });
    const explain = () => {
      where.textContent = kind.value === 'web'
        ? `Its Authorized redirect URI (Google Auth Platform → Clients → the client): ${googleCallback()}. Google's sign-in opens here, comes back to Delta, and this browser passes it on, sealed.`
        : `Google's sign-in opens on ${w.name}'s computer: sign in with the work account there and allow what it asks (read only).`;
    };
    kind.addEventListener('change', explain);
    explain();
    let tab = null;
    const started = await form('Google account', [
      h('p', { class: 'hint', text: `From Google Cloud console → Google Auth Platform → Clients (personal mode onboarding). They're encrypted for ${w.name} here and kept only on its computer.` }),
      field('Kind of client', kind), field('Client ID', id), field('Client secret', secret), where,
    ], () => {
      if (kind.value === 'web' && !tab) tab = window.open('', '_blank');  // now, while it's still a click
      return { op: 'google-start', kind: kind.value, clientId: id.value.trim(), clientSecret: secret.value.trim(), redirect: googleCallback() };
    }, 'Sign in');
    if (!started) { tab?.close(); return; }
    if (started.web) await googleWeb(started, tab); else { tab?.close(); await googleWait(started); }
  }

  // Signing in again with the client it has (from its card, or after Delta said it stopped working).
  async function googleAgain(d) {
    const web = d.google?.kind === 'web';
    const tab = web ? window.open('', '_blank') : null;
    try {
      const started = await ask({ op: 'google-start', redirect: googleCallback() });
      if (started.web) await googleWeb(started, tab); else { tab?.close(); await googleWait(started); }
    } catch (e) {
      tab?.close();
      toast(`Google sign-in didn't start: ${e.message}`);
    }
  }

  // A Web client: Google's page in a new tab, back to Delta, which keeps the code for this browser to seal on to the workspace.
  async function googleWeb(started, tab) {
    const status = h('p', { class: 'hint', text: 'Sign in to Google in the new tab with the work account and allow what it asks (read only). This finishes on its own.' });
    body.prepend(status);
    try {
      await api('POST', `/workspaces/${encodeURIComponent(w.name)}/signin/expect`, { state: started.state });
      if (tab) tab.location = started.url; else location.assign(started.url);
      const until = Date.now() + 15 * 60000;
      for (;;) {
        if (Date.now() > until || !document.body.contains(body)) { status.remove(); return; }
        await new Promise(r => setTimeout(r, 2000));
        const got = await api('GET', `/workspaces/${encodeURIComponent(w.name)}/signin/code?state=${encodeURIComponent(started.state)}`);
        if (got.refused) throw new Error(got.refused === 'access_denied' ? 'cancelled, or your organization doesn’t allow it' : `Google said ${got.refused}`);
        if (!got.code) continue;
        status.textContent = `Connecting ${w.name} to Google…`;
        const done = await ask({ op: 'google-complete', state: started.state, code: got.code });
        status.remove();
        redraw(done);
        showGoogleServers(done);
        return;
      }
    } catch (e) {
      tab?.close();
      status.className = 'empty bad';
      status.textContent = `Google didn't connect: ${e.message}`;
    }
  }

  // Waits for the sign-in on the workspace's computer, then shows what each of Google's servers allows.
  async function googleWait(started) {
    const where = started.machine ? `on ${started.machine}` : `on ${w.name}'s computer`;
    const note = h('p', { class: 'hint', text: started.opened ? `Google's sign-in opened ${where}. Sign in there with the work account.` : `Open this ${where} to sign in:` });
    const link = started.opened ? null : h('a', { href: started.url, target: '_blank', rel: 'noopener', text: 'Google’s sign-in', attrs: { style: 'word-break:break-all' } });
    let done = false;
    let stop;
    const waiting = dialog({ title: 'Signing in to Google', body: [note, link, h('p', { class: 'secondary', text: 'Waiting for it…' })].filter(Boolean),
      closer: c => { stop = c; }, actions: [{ label: 'Close', kind: 'ghost', onclick: c => c(null) }] });
    waiting.then(() => { done = true; });
    for (let i = 0; i < 300 && !done; i++) {
      await new Promise(r => setTimeout(r, 2000));
      if (done) return;
      let st;
      try { st = await ask({ op: 'google-status' }); } catch (e) { continue; }
      if (st.state === 'waiting') continue;
      stop(null);
      if (st.state === 'failed') { toast(`Google sign-in didn't work: ${st.error}`); return; }
      if (st.state === 'connected') { redraw(st); showGoogleServers(st); }
      return;
    }
  }

  async function googleStatus(fromButton) {
    try {
      const st = await ask({ op: 'google-status' });
      if (st.state === 'connected') { redraw(st); showGoogleServers(st); }
      else if (fromButton) toast(st.state === 'failed' ? `The last sign-in didn't work: ${st.error}` : 'Signed in. It shows what each server allows right after a sign-in.');
    } catch (e) { toast(e.message); }
  }

  function showGoogleServers(st) {
    const lines = (st.servers ?? []).map(s => row(s.error ? 'warning' : 'good', s.name, s.error ? s.error : `${s.reads} read-only tools`));
    dialog({ title: `Signed in as ${st.google?.account ?? 'your Google account'}`,
      body: [h('p', { class: 'hint', text: `What ${w.name} can read, as Google's servers answered. One your organization doesn't allow says so.` }), h('div', { class: 'rows' }, lines)],
      actions: [{ label: 'Done', kind: 'primary', onclick: c => c(null) }] });
  }

  // Personal Google Calendar (direct OAuth read/write + managed time blocking).
  async function gcalSignIn(d) {
    const id = h('input', { autocomplete: 'off', spellcheck: false, placeholder: d.googleCalendar ? 'Leave empty to keep the one it has' : '….apps.googleusercontent.com' });
    const secret = h('input', { type: 'password', autocomplete: 'off', spellcheck: false, placeholder: d.googleCalendar ? 'Leave empty to keep the one it has' : 'GOCSPX-…' });
    const kind = h('select', {}, h('option', { value: 'web', text: 'Web application: sign in from any of your devices' }),
      h('option', { value: 'desktop', text: `Desktop app: sign in on ${w.name}'s computer` }));
    kind.value = d.googleCalendar?.kind ?? 'web';
    const where = h('p', { class: 'hint' });
    const explain = () => {
      where.textContent = kind.value === 'web'
        ? `Authorized redirect URI: ${googleCallback()}. Sign-in opens here, comes back to Delta, and this browser seals it on to ${w.name}.`
        : `Google's sign-in opens on ${w.name}'s computer: sign in with your personal Google account and allow Google Calendar access.`;
    };
    kind.addEventListener('change', explain);
    explain();
    let tab = null;
    const started = await form('Google Calendar (read & write)', [
      h('p', { class: 'hint', text: `Enable the Google Calendar API in Google Cloud console, then enter its OAuth client here. Encrypted for ${w.name} on this browser.` }),
      field('Kind of client', kind), field('Client ID', id), field('Client secret', secret), where,
    ], () => {
      if (kind.value === 'web' && !tab) tab = window.open('', '_blank');
      return { op: 'gcal-start', kind: kind.value, clientId: id.value.trim(), clientSecret: secret.value.trim(), redirect: googleCallback() };
    }, 'Sign in');
    if (!started) { tab?.close(); return; }
    if (started.web) await gcalWeb(started, tab); else { tab?.close(); await gcalWait(started); }
  }

  async function gcalAgain(d) {
    const web = (d.googleCalendar?.kind ?? 'web') === 'web';
    const tab = web ? window.open('', '_blank') : null;
    try {
      const started = await ask({ op: 'gcal-start', redirect: googleCallback() });
      if (started.web) await gcalWeb(started, tab); else { tab?.close(); await gcalWait(started); }
    } catch (e) {
      tab?.close();
      toast(`Google Calendar sign-in didn't start: ${e.message}`);
    }
  }

  async function gcalWeb(started, tab) {
    const status = h('p', { class: 'hint', text: 'Sign in to Google in the new tab and allow Calendar access. This finishes on its own.' });
    body.prepend(status);
    try {
      await api('POST', `/workspaces/${encodeURIComponent(w.name)}/signin/expect`, { state: started.state });
      if (tab) tab.location = started.url; else location.assign(started.url);
      const until = Date.now() + 15 * 60000;
      for (;;) {
        if (Date.now() > until || !document.body.contains(body)) { status.remove(); return; }
        await new Promise(r => setTimeout(r, 2000));
        const got = await api('GET', `/workspaces/${encodeURIComponent(w.name)}/signin/code?state=${encodeURIComponent(started.state)}`);
        if (got.refused) throw new Error(got.refused === 'access_denied' ? 'cancelled' : `Google said ${got.refused}`);
        if (!got.code) continue;
        status.textContent = `Connecting ${w.name} to Google Calendar…`;
        const done = await ask({ op: 'gcal-complete', state: started.state, code: got.code });
        status.remove();
        redraw(done);
        toast(`Google Calendar is connected to ${w.name}.`);
        return;
      }
    } catch (e) {
      tab?.close();
      status.className = 'empty bad';
      status.textContent = `Google Calendar didn't connect: ${e.message}`;
    }
  }

  async function gcalWait(started) {
    const where = started.machine ? `on ${started.machine}` : `on ${w.name}'s computer`;
    const note = h('p', { class: 'hint', text: started.opened ? `Google's sign-in opened ${where}. Allow Google Calendar access there.` : `Open this ${where} to sign in:` });
    const link = started.opened ? null : h('a', { href: started.url, target: '_blank', rel: 'noopener', text: 'Google’s sign-in', attrs: { style: 'word-break:break-all' } });
    let done = false;
    let stop;
    const waiting = dialog({ title: 'Signing in to Google Calendar', body: [note, link, h('p', { class: 'secondary', text: 'Waiting for it…' })].filter(Boolean),
      closer: c => { stop = c; }, actions: [{ label: 'Close', kind: 'ghost', onclick: c => c(null) }] });
    waiting.then(() => { done = true; });
    for (let i = 0; i < 300 && !done; i++) {
      await new Promise(r => setTimeout(r, 2000));
      if (done) return;
      let st;
      try { st = await ask({ op: 'gcal-status' }); } catch (e) { continue; }
      if (st.state === 'waiting') continue;
      stop(null);
      if (st.state === 'failed') { toast(`Google Calendar sign-in didn't work: ${st.error}`); return; }
      if (st.state === 'connected') { redraw(st); toast(`Google Calendar is connected to ${w.name}.`); }
      return;
    }
  }

  // Garmin Connect: sign in with email/password (+ automatic step-2 MFA prompt if requested) or paste OAuth token JSON.
  async function garminSignIn(d) {
    const mode = h('select', {},
      h('option', { value: 'login', text: 'Sign in with Garmin email & password' }),
      h('option', { value: 'tokens', text: 'Paste Garmin OAuth token JSON (oauth1 + oauth2)' }));
    const email = h('input', { type: 'email', autocomplete: 'off', spellcheck: false, value: d.garmin?.account && d.garmin.account.includes('@') ? d.garmin.account : '', placeholder: 'you@example.com' });
    const password = h('input', { type: 'password', autocomplete: 'off' });
    const oauth1 = h('textarea', { rows: 3, autocomplete: 'off', spellcheck: false, placeholder: '{"oauth_token": "...", ...}' });
    const oauth2 = h('textarea', { rows: 3, autocomplete: 'off', spellcheck: false, placeholder: '{"access_token": "...", ...}' });
    const loginBox = h('div', { class: 'stack' },
      field('Garmin email', email),
      field('Garmin password', password, { hint: `Encrypted for ${w.name} here; used once to mint OAuth tokens and never stored.` }));
    const tokenBox = h('div', { class: 'stack' },
      field('oauth1_token.json', oauth1),
      field('oauth2_token.json', oauth2, { hint: 'Validated before being kept inside this space.' }));
    const showMode = () => {
      loginBox.hidden = mode.value !== 'login';
      tokenBox.hidden = mode.value !== 'tokens';
    };
    mode.addEventListener('change', showMode);
    showMode();

    const pythonWarning = d.garminPython === false
      ? h('p', { class: 'empty bad', text: `Delta's Python environment wasn't found on ${w.name}'s server. Re-run install-service.ps1 as Administrator first.` })
      : null;

    const reply = await form('Garmin Connect', [
      pythonWarning,
      h('p', { class: 'hint', text: `Connects ${w.name} to Garmin Connect for sleep, HRV, Body Battery, resting HR, stress, steps and workouts.` }),
      field('Method', mode),
      loginBox,
      tokenBox,
    ].filter(Boolean), () => mode.value === 'tokens'
      ? { op: 'garmin-login', oauth1: oauth1.value.trim(), oauth2: oauth2.value.trim() }
      : { op: 'garmin-login', email: email.value.trim(), password: password.value }, 'Connect');

    if (!reply) return;
    if (reply.mfaRequired) {
      const code = h('input', { autocomplete: 'one-time-code', spellcheck: false, placeholder: '6-digit code' });
      const finished = await form('Garmin verification code', [
        h('p', { class: 'hint', text: 'Garmin sent a verification code (email/SMS/authenticator). Enter it below to finish connecting.' }),
        field('Verification code', code),
      ], () => ({ op: 'garmin-login', mfaCode: code.value.trim() }), 'Verify');
      if (finished) {
        redraw(finished);
        toast(`Garmin Connect is connected to ${w.name}.`);
      }
      return;
    }
    redraw(reply);
    toast(`Garmin Connect is connected to ${w.name}.`);
  }

  // A calendar by its secret iCal address: whose it is, and the address (kept as a secret on the workspace's machine).
  // Which of its calendars are one person's, where others are in the workspace too.
  async function whoseCalendars() {
    let now;
    try { now = await ask({ op: 'calendars' }); } catch (e) { toast(e.message); return; }
    const may = now.people.filter(p => p.sees);
    const cannot = now.people.filter(p => !p.sees).map(p => p.name);
    const value = c => c.person == null ? '' : `${c.seen ? 'seen' : 'only'}:${c.person}`;
    const rows = now.calendars.map(c => {
      const pick = h('select', {}, h('option', { value: '', text: 'Everyone’s here' }),
        may.flatMap(p => [h('option', { value: `seen:${p.id}`, text: `${p.name}’s, and the others see it` }), h('option', { value: `only:${p.id}`, text: `${p.name}’s, and nobody else sees it` })]));
      pick.value = value(c);
      if (pick.selectedIndex < 0) {  // theirs, but they aren't here or may not see calendars now
        pick.append(h('option', { value: value(c), text: 'Someone’s who can’t see calendars here' }));
        pick.value = value(c);
      }
      return { c, pick, before: value(c) };
    });
    const done = await form('Whose calendars', [
      h('p', { class: 'hint', text: 'A calendar you give someone counts as their own plans in their Delta. They don’t need to connect anything.' }),
      ...rows.map(x => field(x.c.name, x.pick)),
      cannot.length ? h('p', { class: 'hint', text: `${cannot.join(' and ')} may not see calendars here. Allow that in what they may do, then give them one.` }) : null,
    ].filter(Boolean), () => ({
      op: 'calendars-give',
      give: rows.filter(x => x.pick.value !== x.before).map(x => {
        const [how, ...who] = x.pick.value.split(':');
        return x.pick.value ? { calendar: x.c.id, person: who.join(':'), seen: how === 'seen' } : { calendar: x.c.id };
      }),
    }));
    if (done) toast(`Saved. ${workspaceTitle(w.name)} restarts to use it.`);
  }

  async function icalCalendar(d, existing) {
    const name = h('input', { value: existing?.name ?? (d.ical?.length ? '' : w.name), autocomplete: 'off', spellcheck: false, disabled: !!existing });
    const url = h('input', { type: 'password', autocomplete: 'off', spellcheck: false,
      placeholder: existing ? 'Leave empty to keep the address it has' : 'https://calendar.google.com/calendar/ical/…/basic.ics' });
    const whose = h('select', {}, h('option', { value: 'mine', text: 'Yours: your meetings and plans' }),
      h('option', { value: 'someone', text: 'Someone else’s, shared with you' }), h('option', { value: 'birthdays', text: 'Birthdays' }));
    const person = h('input', { autocomplete: 'off', placeholder: 'Whose (Pat, the team)' });
    const known = existing?.whose ?? 'mine';
    whose.value = known === 'mine' || known === 'birthdays' ? known : 'someone';
    person.value = whose.value === 'someone' ? known : '';
    const personField = field('Whose it is', person, { hint: 'Read for planning with them, never as your own plans.' });
    const whoseField = field('Whose', whose);
    const owner = ownerField(existing ? {} : d);
    const show = () => { whoseField.hidden = !!owner.value(); personField.hidden = whoseField.hidden || whose.value !== 'someone'; };
    whose.addEventListener('change', show);
    owner.onchange(show);
    show();
    const reply = await form(existing ? `The ${existing.name} calendar` : 'Add a calendar', [
      field('Name', name, { hint: 'A short name for it: lowercase letters, digits and dashes.' }),
      field('Secret address in iCal format', url, { hint: 'Google Calendar on a computer → Settings (the gear) → under “Settings for my calendars” the calendar → Integrate calendar → Secret address in iCal format. It works like a password: it’s encrypted for the space here and kept only on its machine.' }),
      owner.node, whoseField, personField,
    ].filter(Boolean), () => ({ op: 'ical-save', for: owner.value(), name: name.value, url: url.value || undefined, whose: whose.value === 'someone' ? person.value : whose.value }));
    if (!redraw(reply)) return;
    if (reply.found) toast(`${workspaceTitle(w.name)} read ${reply.found.calendar || 'the calendar'}: ${reply.found.events} events. It restarts to use it.`);
  }

  async function maps() {
    const key = h('input', { type: 'password', autocomplete: 'off' });
    redraw(await form('Google Maps', [field('API key', key, { hint: 'With the Routes API on, Places API (New) to find places by name, and Maps Static API for the maps (Google Cloud console → APIs & Services). Tried on one short route before it\'s kept.' })],
      () => ({ op: 'maps-save', key: key.value })));
  }

  // A local model (Ollama): a Sealed workspace's must run on its own machine. Then "Settings → What may come in for its local model only".
  async function localModel(d) {
    const url = h('input', { value: d.localModel?.url ?? 'http://127.0.0.1:11434' });
    const looked = await form('Local model', [
      field('Ollama’s address', url, { hint: d.sealed ? `${w.name} is Sealed: its content is processed only on its own machine, so Ollama must run there.` : 'Where Ollama runs.' }),
    ], () => ({ op: 'local-probe', url: url.value }), 'Look');
    if (!looked) return;
    if (!looked.models?.length) { toast(`Ollama at ${looked.url} has no models yet: pull one there (ollama pull …).`); return; }
    const model = h('select', {}, looked.models.map(m => h('option', { value: m, text: m })));
    model.value = looked.chosen ?? looked.models[0];
    redraw(await form('Local model', [
      h('p', { class: 'hint', text: `A job that carries what only the local model may see (its settings: "What may come in for its local model only") is drafted and cleaned on ${looked.url}. Its answer still leaves only cleaned and sealed.` }),
      field('Model', model),
    ], () => ({ op: 'local-save', url: looked.url, model: model.value })));
  }

  async function mail(m, d = {}) {
    // Returns what the workspace answered (its connectors), or null if it was cancelled.
    const address = h('input', { type: 'email', value: m?.address ?? '', disabled: !!m });
    const name = h('input', { value: m?.name ?? '', placeholder: w.name, disabled: !!m });
    const host = h('input', { value: m?.imapHost ?? 'imap.gmail.com' });
    const port = h('input', { type: 'number', value: m?.imapPort ?? 993 });
    const password = h('input', { type: 'password', autocomplete: 'off' });
    const whose = ownerField(m ? {} : d);
    return redraw(await form(m ? `Mail: ${m.address}` : 'Add a mailbox', [
      field('Address', address),
      field('Short name', name, { hint: 'Lowercase letters, digits and dashes.' }),
      field('IMAP server', host),
      field('Port', port),
      field('App password', password, { hint: 'For Gmail: Google account → Security → App passwords. Signed in once before it\'s kept.' }),
      whose.node,
    ].filter(Boolean), () => ({ op: 'mail-save', for: whose.value(), address: address.value, name: name.value || undefined, imapHost: host.value, imapPort: Number(port.value) || 993, password: password.value })));
  }

  // Monarch: the workspace registers and holds the verifier; Monarch's page opens in a new tab and sends it back to Delta,
  // which keeps the code for this browser to seal on to the workspace.
  async function monarch() {
    const tab = window.open('', '_blank');  // opened now, while it's still a click (a later one would be blocked)
    const status = h('p', { class: 'hint', text: `Asking ${w.name} to start Monarch's sign-in…` });
    body.prepend(status);
    try {
      const started = await ask({ op: 'monarch-start', redirect: `${location.origin}/api/monarch/callback` });
      await api('POST', `/workspaces/${encodeURIComponent(w.name)}/monarch/expect`, { state: started.state });
      if (tab) tab.location = started.url; else location.assign(started.url);
      status.textContent = 'Sign in to Monarch in the new tab and approve read-only access. This finishes on its own.';
      const until = Date.now() + 15 * 60000;
      for (;;) {
        if (Date.now() > until || !document.body.contains(body)) { status.remove(); return; }
        await new Promise(r => setTimeout(r, 2000));
        const got = await api('GET', `/workspaces/${encodeURIComponent(w.name)}/monarch/code?state=${encodeURIComponent(started.state)}`);
        if (!got.code) continue;
        status.textContent = `Connecting ${w.name} to Monarch…`;
        draw(await ask({ op: 'monarch-complete', state: started.state, code: got.code }));
        toast(`Monarch is connected to ${w.name}.`);
        return;
      }
    } catch (e) {
      tab?.close();
      status.className = 'empty bad';
      status.textContent = `Monarch didn't connect: ${e.message}`;
    }
  }

  // The message bridge on its machine: claimed, its messages wait there for this workspace (Messenger's login is on the phone).
  async function connectBridge() {
    if (!await confirmDialog(`Connect the message bridges to ${w.name}?`,
      `Google Messages and Messenger messages from the bridge on ${w.name}'s machine go to ${w.name}, and Delta no longer gets them. Messenger's login is on the phone.`,
      { ok: 'Connect' })) return;
    try { draw(await ask({ op: 'bridge-connect' })); } catch (e) { toast(`Couldn't connect them: ${e.message}`); }
  }

  const bridgeLines = status => [['gmessages', 'Google Messages'], ['messenger', 'Messenger']]
    .map(([key, label]) => status?.bridges?.[key] && `${label}: ${words(status.bridges[key].state)}${status.bridges[key].account ? ` (${status.bridges[key].account})` : ''}${status.bridges[key].detail ? `: ${status.bridges[key].detail}` : ''}`)
    .concat(status?.waiting ? [`${status.waiting} message batches waiting to be fetched.`] : [])
    .filter(Boolean);

  async function bridgeStatus() {
    try {
      const { status } = await ask({ op: 'bridge-status' });
      await dialog({ title: 'Message bridges', body: bridgeLines(status).map(t => h('p', { text: t })),
        actions: [{ label: 'OK', kind: 'primary', onclick: () => true }] });
    } catch (e) { toast(`Couldn't ask: ${e.message}`); }
  }

  // Re-pairing Google Messages: the emoji to tap shows here until it's paired.
  async function pair() {
    const status = h('p', { class: 'hint', text: 'Starting Google Messages pairing…' });
    body.prepend(status);
    try {
      await ask({ op: 'bridge-pair' });
      const until = Date.now() + 5 * 60000;
      while (Date.now() < until && document.body.contains(body)) {
        const p = (await ask({ op: 'bridge-status' })).status?.bridges?.gmessages?.pairing;
        if (p?.state === 'paired') { toast('Google Messages is paired.'); break; }
        if (p?.state === 'failed') { toast(`Google Messages didn't pair: ${p.error ?? 'try again'}`); break; }
        if (p?.emoji) status.textContent = `Google Messages will ask you to tap one of a few emoji: tap  ${p.emoji}`;
        await new Promise(r => setTimeout(r, 2000));
      }
    } catch (e) { toast(`Couldn't pair: ${e.message}`); }
    status.remove();
  }

  // Which folders of a mailbox it reads (Gmail labels are folders); a message in two of them is read once.
  async function folders(m) {
    let seen;
    try { seen = await ask({ op: 'mail-folders', name: m.name }); } catch (e) { toast(`Couldn't list its folders: ${e.message}`); return; }
    const boxes = seen.folders.map(f => ({ f, on: h('input', { type: 'checkbox', checked: !!f.chosen }) }));
    redraw(await form(`Mail: ${m.address}`, [
      h('p', { class: 'hint', text: 'The folders it reads. Sent is read with the first one; a message in two of them is read once.' }),
      ...boxes.map(x => h('label', { class: 'written-down' }, x.on, ` ${x.f.name}`)),
    ], () => ({ op: 'mail-folders-save', name: m.name, folders: boxes.filter(x => x.on.checked).map(x => x.f.name) })));
  }

  // Which Monarch accounts it reads; all of them brings the household's budget too.
  async function monarchAccounts() {
    let seen;
    try { seen = await ask({ op: 'monarch-accounts' }); } catch (e) { toast(`Couldn't ask Monarch: ${e.message}`); return; }
    const boxes = seen.accounts.map(a => ({ a, on: h('input', { type: 'checkbox', checked: !!a.chosen }) }));
    redraw(await form('Monarch accounts', [
      h('p', { class: 'hint', text: `The accounts ${w.name} reads, with their transactions. With every one, it reads the household's budget too; with only some, it doesn't.` }),
      ...boxes.map(x => h('label', { class: 'written-down' }, x.on, ` ${x.a.name} (${[x.a.institution, x.a.type].filter(Boolean).join(', ')})`)),
    ], () => ({ op: 'monarch-accounts-save', accounts: boxes.filter(x => x.on.checked).map(x => x.a.id) })));
  }

  async function remove(what, request) {
    if (!await confirmDialog(`Remove ${what} from ${w.name}?`, `${w.name} forgets it and stops reading it.`, { ok: 'Remove', danger: true })) return;
    try { draw(await ask(request)); } catch (e) { toast(`Couldn't remove it: ${e.message}`); }
  }

  // Home Assistant: its address and token first (tried: what can it see?), then what this workspace reads there.
  async function homeAssistant(ha) {
    const url = h('input', { type: 'url', value: ha?.url ?? '', placeholder: 'http://192.168.1.10:8123' });
    const token = h('input', { type: 'password', autocomplete: 'off', placeholder: ha ? 'Leave empty to keep the one it has' : '' });
    const seen = await form('Home Assistant', [
      field('Address', url, { hint: `As ${w.name}'s machine reaches it.` }),
      field('Long-lived access token', token, { hint: 'Home Assistant → your profile → Security. Its own token, not Delta\'s.' }),
    ], () => ({ op: 'ha-probe', url: url.value, token: token.value || undefined }), 'Next');
    if (!seen) return;
    const ROLES = [['', 'Not read'], ['mine', 'Yours'], ['shared', "Someone else's"], ['birthdays', 'Birthdays']];
    const calendars = seen.calendars.map(c => {
      const role = h('select', {}, ROLES.map(([v, label]) => h('option', { value: v, text: label })));
      role.value = c.role ?? '';
      const whose = h('input', { value: c.whose ?? '', placeholder: 'Whose (Pat, the council)', hidden: role.value !== 'shared' });
      role.addEventListener('change', () => { whose.hidden = role.value !== 'shared'; });
      return { c, role, whose, node: h('div', { class: 'field' }, h('label', { text: `${c.name} (${c.id})` }), role, whose) };
    });
    const todos = seen.todos.map(t => {
      const on = h('input', { type: 'checkbox', checked: !!t.list });
      const name = h('input', { value: t.list ?? t.id.replace(/^todo\./, '').replace(/_/g, '-'), placeholder: 'errands' });
      return { t, on, name, node: h('div', { class: 'field' }, h('label', { class: 'written-down' }, on, ` ${t.name} (${t.id})`), name) };
    });
    const people = seen.people.map(p => ({ p, on: h('input', { type: 'checkbox', checked: !!p.followed }) }));
    const house = h('input', { type: 'checkbox', checked: !!seen.homeControl });
    const shopping = h('select', {}, h('option', { value: '', text: 'None' }), seen.todos.map(t => h('option', { value: t.id, text: `${t.name} (${t.id})` })));
    shopping.value = seen.todos.find(t => t.shopping)?.id ?? '';
    redraw(await form(`Home Assistant: what ${w.name} reads`, [
      h('h3', { text: 'Calendars' }),
      ...(calendars.length ? calendars.map(x => x.node) : [h('p', { class: 'secondary', text: 'That token sees no calendars.' })]),
      h('h3', { text: 'To-do lists' }),
      h('p', { class: 'hint', text: `${w.name} can read, add to and check off the ones ticked, by the name given.` }),
      ...(todos.length ? todos.map(x => x.node) : [h('p', { class: 'secondary', text: 'That token sees no to-do lists.' })]),
      h('h3', { text: 'Shopping list' }),
      field('Fed from', shopping, { hint: `What's put on this list by voice or in Home Assistant's app moves onto ${w.name}'s shopping list, and off this one.` }),
      h('h3', { text: 'People' }),
      h('p', { class: 'hint', text: 'Whose coming and going it follows (and who counts for "nobody home").' }),
      ...(people.length ? people.map(x => h('label', { class: 'written-down' }, x.on, ` ${x.p.name} (${x.p.id})`))
        : [h('p', { class: 'secondary', text: 'That token sees no people.' })]),
      h('h3', { text: 'The house' }),
      h('label', { class: 'written-down' }, house, ' Run the house from here (what Home Assistant exposes to Assist) and check on it: batteries, doors, lights left on'),
    ], () => {
      const shared = {};
      for (const x of calendars.filter(x => x.role.value === 'shared')) {
        const who = x.whose.value.trim();
        if (!who) throw new Error(`Say whose ${x.c.name} is.`);
        (shared[who] ??= []).push(x.c.id);
      }
      return {
        op: 'ha-save', url: seen.url, token: token.value || undefined,
        calendars: calendars.filter(x => x.role.value === 'mine').map(x => x.c.id),
        shared,
        birthdays: calendars.filter(x => x.role.value === 'birthdays').map(x => x.c.id),
        todos: Object.fromEntries(todos.filter(x => x.on.checked).map(x => [x.name.value.trim().toLowerCase(), x.t.id])),
        people: people.filter(x => x.on.checked).map(x => x.p.id),
        homeControl: house.checked,
        shoppingInbox: shopping.value || undefined,
      };
    }));
  }

  try {
    draw(await ask({ op: 'connectors' }));
  } catch (e) {
    for (const box of [body, parts.model, parts.desks]) placeholder(box, `Couldn't ask ${w.name}: ${e.message}`, 'bad');
    parts.engine.textContent = 'Not answering';
  }
}

/**
 * The workspace's audit log, one sealed item a day: what Delta asked it and exactly what crossed back to Delta's model, each
 * job and what Delta sent with it, and what came in. Only this browser opens them (Delta can't read them).
 */
async function workspaceAudit(w) {
  const body = h('div', { class: 'stack' }, h('p', { class: 'secondary', text: 'Loading…' }));
  const open = dialog({ title: `What crossed: ${w.name}`, body: [body], wide: true });
  try {
    const days = await api('GET', `/workspaces/${encodeURIComponent(w.name)}/audit`);
    body.replaceChildren(...(days.length
      ? days.map(d => cardsNode([{ kind: 'sealed', data: { id: d.ref, ref: d.ref } }]))
      : [h('p', { class: 'secondary', text: `Nothing yet: ${w.name} sends its log once something has crossed.` })]));
  } catch (e) {
    if (!(e instanceof SignedOut)) body.replaceChildren(h('p', { class: 'empty bad', text: `Couldn't load: ${e.message}` }));
  }
  await open;
}

/** A workspace is added by name: the code made here pairs only that workspace (and replaces its old pairing if it had one). */
async function addWorkspace() {
  const [host, st] = await Promise.all([hostStatus(), seal.status().catch(() => null)]);
  const onServer = host.running && st?.approved;
  const name = h('input', { maxLength: 32, placeholder: 'e.g. work or club', attrs: { autocapitalize: 'off', spellcheck: 'false', pattern: '[a-z0-9][a-z0-9-]*' } });
  const made = await dialog({
    title: 'Add a space',
    body: [
      field('Its name', name, { hint: 'Lowercase letters, digits and dashes: the --name you install it with. To re-pair one that’s here already, use its name.' }),
      inApp() ? h('p', { class: 'hint', text: (onServer ? 'On this server, Delta Host installs and pairs it for you. ' : host.running ? 'Approve this computer (Devices → Encryption) to have Delta Host create it on this server. ' : '')
        + 'For another machine (a work laptop), the code that pairs it is made on Delta\'s website, where you sign in with your password.' }) : null,
      inApp() ? null : h('p', { class: 'hint', text: onServer
        ? 'On this server, Delta Host installs and pairs it for you. For another machine (a work laptop), make a code and pair it there.'
        : host.running ? 'Approve this browser (Devices → Encryption) to have Delta Host create it on this server. Or make a code to pair it by hand.'
          : 'Make a code, then pair it on the machine it runs on.' }),
    ],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => null },
      ...(onServer ? [{ label: 'Create on this server', kind: 'primary', onclick: async () => {
        const n = name.value.trim().toLowerCase();
        toast(`Creating ${n}…`);
        try { await seal.askHost('create', n); return { created: n }; }
        catch (e) { if (!(e instanceof SignedOut)) toast(e.message); return false; }
      } }] : []),
      ...(inApp() ? [] : [{ label: 'Make a code', kind: onServer ? 'soft' : 'primary', onclick: async () => {
        const n = name.value.trim().toLowerCase();
        try {
          // The check first: a browser that can't vouch for the encryption ID makes no code.
          const check = await seal.ownerCheckFor(n);
          const code = await api('POST', '/workspaces/pairing-code', { name: n });
          return { ...code, code: `${code.code}-${check}` };
        }
        catch (e) { if (!(e instanceof SignedOut)) toast(e.message); return false; }
      } }]),
    ],
  });
  if (made?.created) {
    toast(`${workspaceTitle(made.created)} is running here. Approve it once its fingerprint matches.`);
    location.hash = `#settings/workspace/${encodeURIComponent(made.created)}`;
    return;
  }
  if (!made?.code) return;
  const command = `Delta.Agent.exe workspace --name ${made.name} pair --hub ${location.origin}`;
  showCode(els.wsCode, made.code, made.expires, `the ${made.name} space only`,
    h('p', { class: 'hint', text: `On another computer (a laptop): install the space there with Delta Setup (Settings → Devices and security), open Delta Workspace, and type ${made.name}, ${location.origin} and this code, letters and all.` }),
    h('p', { class: 'hint', text: `On a server, after install-workspace.ps1 -Name ${made.name}, run this in the app folder it printed (workspace-app, beside Delta's own), with --hub http://localhost:5180 on Delta's own machine:` }),
    h('code', { class: 'command', text: command }),
    button('Copy the command', { kind: 'soft small', onclick: () => navigator.clipboard.writeText(command).then(() => toast('Copied.')) }),
    h('p', { class: 'hint', text: 'Then approve it here (or on the phone, Settings → Devices and security) once its fingerprint matches what the machine shows.' }));
  const poll = setInterval(async () => {
    if (els.wsCode.hidden) { clearInterval(poll); return; }
    const list = await api('GET', '/workspaces').catch(() => null);
    if (list?.some(w => w.name === made.name && w.online)) { clearInterval(poll); els.wsCode.hidden = true; toast(`The ${made.name} space connected.`); loadWorkspaces(); }
  }, 5000);
}

async function approveWorkspace(w, fp) {
  const ok = await confirmDialog(`Approve the ${w.name} space?`,
    `Only if, on its machine, its window (Delta Workspace) or Delta.Agent.exe workspace --name ${w.name} status shows exactly ${fp}. Approved, it can send content to your devices.`,
    { ok: 'It matches: approve' });
  if (ok && await attempt("Couldn't approve it", () => seal.approveWorkspace(w))) {
    if (shownWorkspace === w.name && location.hash.startsWith('#settings/workspace/')) workspacePage(w.name); else loadWorkspaces();
  }
}

/**
 * What Delta sees and does there, saved with this browser's signature (a loosening needs an approved device's). Only what
 * applies shows: an Open workspace's items reach Delta whole, so what a Sealed one lets cross (and speaks) is hidden for it.
 */
function flowSettings(w, current, box, boxIn, can) {
  const select = (pairs, value) => {
    const s = h('select', { disabled: !can }, pairs.map(([v, label]) => h('option', { value: v, text: label })));
    s.value = value;
    return s;
  };
  const out = select(OUT, current.out ?? 'cleaned');
  const ins = IN.map(([v, label]) => ({ v, box: h('input', { type: 'checkbox', disabled: !can, checked: incoming(current).includes(v) }), label }));
  const locals = IN.map(([v, label]) => ({ v, box: h('input', { type: 'checkbox', disabled: !can, checked: (current.localIn ?? []).includes(v) }), label }));
  const crossing = select(CROSSING, current.crossing ?? 'labels');
  const actions = select(ACTIONS, current.actions ?? 'read');
  const names = h('textarea', { rows: 4, disabled: !can, value: (current.names ?? []).join('\n'), placeholder: 'One per line: coworkers, internal projects and tools' });
  const speak = h('input', { type: 'checkbox', disabled: !can, checked: !!current.speak });
  // How long Delta keeps its sealed items: no limit (the default), or a number of days.
  const forever = h('input', { type: 'checkbox', disabled: !can, checked: current.keepDays == null });
  const keep = h('input', { type: 'number', min: 1, max: 365, disabled: !can, value: current.keepDays ?? 30, attrs: { 'aria-label': 'Days' } });
  // The days only matter with a limit: shown only then.
  const days = h('label', { class: 'field-row days' }, 'For', keep, 'days after each was sent');
  const showDays = () => { days.hidden = forever.checked; };
  forever.addEventListener('change', showDays);
  showDays();
  const save = async () => {
    const settings = {
      ...current,  // anything not shown here stays as it was
      out: out.value,
      in: ins.filter(i => i.box.checked).map(i => i.v),
      localIn: (l => l.length ? l : null)(locals.filter(i => i.box.checked).map(i => i.v)),
      crossing: crossing.value,
      names: names.value.split('\n').map(n => n.trim()).filter(Boolean),
      actions: actions.value,
      speak: speak.checked,
      keepDays: forever.checked ? null : Math.max(1, Math.min(365, parseInt(keep.value, 10) || 30)),
    };
    if (await attempt("Couldn't save them", () => seal.saveWorkspaceSettings(w.name, settings))) {
      toast('Saved. The space picks them up within a few minutes.');
      workspacePage(w.name);
    }
  };
  const checks = list => h('div', { class: 'checks' }, list.map(i => h('label', { class: 'written-down' }, i.box, ` ${i.label}`)));
  const explain = h('p', { class: 'hint' });
  const sealedOnly = h('div', { class: 'stack' },
    field("What Delta's model may read of an answer", crossing, { hint: 'The rest of the answer goes only to your devices, encrypted.' }),
    field('Names that may cross', names, { hint: 'An answer with any other name is held back from Delta.' }),
    h('label', { class: 'written-down' }, speak, ` Speak its content aloud on the phone and watch (otherwise "a ${w.name} item")`));
  const show = () => {
    const open = out.value === 'full';
    sealedOnly.hidden = open;
    explain.textContent = open ? `Delta sees everything in ${workspaceTitle(w.name)}, as plainly as its own things.`
      : 'Delta sees only times, kinds and counts, and what’s allowed below. Everything else goes only to your devices, encrypted.';
  };
  out.addEventListener('change', show);
  show();
  box.replaceChildren(...[
    can ? null : h('p', { class: 'hint', text: 'Read only: approve this browser to change these.' }),
    field('Open or Sealed', out), explain,
    sealedOnly,
    field('What Delta may do', actions, { hint: 'With Act, Delta asks you first, then runs the house, changes your lists or sets reminders through it.' }),
    field('Keep its items on Delta', h('div', { class: 'stack' }, h('label', { class: 'written-down' }, forever, ' No limit'), days),
      { hint: 'Its encrypted items, which only your devices can open.' }),
    can ? h('div', {}, button('Save', { kind: 'primary small', onclick: save })) : null,
  ].filter(Boolean));
  boxIn.replaceChildren(...[
    field('For its model', checks(ins), { hint: 'What its own model and checks may use. Letting more in needs this browser’s signature, as any loosening does.' }),
    field('For its local model only', checks(locals), { hint: 'Only if it has a local model (Connections). Never reaches the account its cloud model runs on.' }),
    can ? h('div', {}, button('Save', { kind: 'primary small', onclick: save })) : null,
  ].filter(Boolean));
}

async function removeWorkspace(w, hosted) {
  const ok = await confirmDialog(`Remove the ${w.name} space?`,
    `Its pairing ends, and Delta forgets its identity, settings and the ${w.sealedItems} item(s) it sent.${hosted ? ' Its service on this server goes too.' : ''} Its own data stays on its machine.`, { ok: 'Remove', danger: true });
  if (!ok) return;
  // Its service first: removed from Delta while still running, it would only be refused.
  if (hosted && !await attempt("Delta Host couldn't remove its service", () => seal.askHost('remove', w.name))) return;
  if (await attempt("Couldn't remove it", () => api('DELETE', `/workspaces/${encodeURIComponent(w.name)}`))) location.hash = '#settings';
}

// ---- the service ----------------------------------------------------------------------------------------------

/** Delta's own model key: whether it has one, and replacing it (typed here; each workspace has its own on its page). */
async function loadDeltaKey() {
  const { hasKey, shared } = await api('GET', '/delta/key');
  if (shared) {
    els.deltaKey.replaceChildren(row('lightbulb', 'Model key', hasKey ? 'This server’s, set by whoever runs it' : 'None yet: whoever runs this server adds it'));
    return;
  }
  const input = h('input', { type: 'password', placeholder: 'sk-ant-…', attrs: { autocomplete: 'off', spellcheck: 'false' } });
  const save = button(hasKey ? 'Replace' : 'Save', { kind: 'soft small', onclick: async () => {
    if (await attempt("Couldn't save it", () => api('PUT', '/delta/key', { key: input.value.trim() }))) { toast('Saved.'); loadDeltaKey(); }
  } });
  els.deltaKey.replaceChildren(row('lightbulb', 'Model key', hasKey ? 'Saved: Delta’s own Anthropic key' : 'None yet: Delta can’t think without one'),
    h('div', { class: 'guide-key' }, field(hasKey ? 'A new key' : 'Key', input), save));
}

async function loadModels() {
  const result = await api('GET', '/models');
  models = result.models;
  els.model.replaceChildren(...models.map((m, i) => h('option', {
    value: String(i), text: m.label || `${m.provider} · ${m.model}`,
    selected: m.provider === result.current.provider && m.model === result.current.model,
  })));
  els.modelStatus.textContent = '';
}

/** Delta's own settings (settings.json on Delta): embeddings, budgets, the caps, the checks across workspaces. */
async function loadDeltaSettings() {
  const s = await api('GET', '/delta/settings');
  const save = async change => { if (await attempt("Couldn't save it", () => api('PUT', '/delta/settings', change))) toast('Saved.'); };
  const input = (type, key, props = {}) => {
    const i = h('input', { type, value: s[key] ?? '', ...props });
    i.addEventListener('change', () => save({ [key]: type === 'number' ? Number(i.value) : i.value }));
    return i;
  };
  els.embedding.replaceChildren(field('Embedding model', input('text', 'embeddingModel', { attrs: { spellcheck: 'false' } }),
    { hint: 'The Ollama model every space embeds its text with, so what search finds in each compares. A change embeds everything again, in every space.' }));
  els.budgets.replaceChildren(...[
    s.dailyLimit == null ? null : h('p', { class: 'hint', text: `Whoever runs this server lets you use ${s.dailyLimit.toLocaleString()} tokens a day on Claude, everything together, and you’ve used ${s.usedToday.toLocaleString()} today. Past it, Delta pauses until midnight. These budgets are yours to set within that.` }),
    field('Chat (tokens a day)', input('number', 'dailyTokenBudget', { min: 0, step: 100000 }), { hint: 'Past it, Delta stops answering in chat until midnight.' }),
    field('Guests at shared devices (tokens a day)', input('number', 'guestDailyTokenBudget', { min: 0, step: 50000 }), { hint: 'Past it, guests get no more answers until midnight. Yours go on.' }),
    field('Background reading (tokens a day)', input('number', 'backgroundDailyTokenBudget', { min: 0, step: 100000 }),
      { hint: 'Delta’s own reading and checks pause until midnight past it. Each space has its own, on its own key (its Model and desks tab).' })].filter(Boolean));
  els.caps.replaceChildren(
    field('Nudges a day', input('number', 'dailyNudgeBudget', { min: 0, max: 20 }), { hint: 'What buzzes for something that can wait. What can’t wait (a flight leaving within hours changed) interrupts apart from these.' }),
    h('div', { class: 'field-row' }, h('label', { text: 'Quiet from' }), input('time', 'quietStart')),
    h('div', { class: 'field-row' }, h('label', { text: 'Until' }), input('time', 'quietEnd')));
  // Which workspace the house is in: a question only once there's more than one it could be.
  const open = (await pageWorkspaces(true)).list.map(p => p.name);
  const apart = s.houseWorkspace !== s.defaultWorkspace;
  els.houseCard.hidden = open.length < 2 && !apart;
  const own = workspaceTitle(s.defaultWorkspace);
  const house = h('select', {}, h('option', { value: s.defaultWorkspace, text: `${own}, with my own things` }),
    ...[...new Set([...open, s.houseWorkspace])].filter(n => n !== s.defaultWorkspace).map(n => h('option', { value: n, text: workspaceTitle(n) })));
  house.value = s.houseWorkspace;
  house.addEventListener('change', async () => {
    if (!await attempt("Couldn't save it", () => api('PUT', '/delta/settings', { houseWorkspace: house.value }))) { house.value = s.houseWorkspace; return; }
    s.houseWorkspace = house.value;
    toast('Saved.');
    pageWorkspaces(true).catch(() => {});  // Shopping opens there from now on
    offerMove();
  });
  // What's in your own workspace moves only when you say so, and only into a house that's yours: one shared with you isn't.
  const sharedWithMe = runsInstall() ? null : (await api('GET', '/household').catch(() => null))?.workspace;
  const move = h('div', {});
  const offerMove = () => move.replaceChildren(...(s.houseWorkspace === s.defaultWorkspace || s.houseWorkspace === sharedWithMe ? [] : [
    button(`Move the home to ${workspaceTitle(s.houseWorkspace)}…`, { kind: 'soft', onclick: () => attempt("Couldn't move it", async () => {
      await (await import('./home-move.js')).moveHome(s.defaultWorkspace, s.houseWorkspace);
    }) }),
    h('p', { class: 'hint', text: `Home control, the shopping list, and the lists and calendars you pick, from ${own}. You see the list first.` })]));
  offerMove();
  els.house.replaceChildren(field('The house is in', house,
    { hint: `Shopping and home control go there. Your own to-dos, notes and reminders stay in ${own} unless you say otherwise. Choosing it moves nothing by itself, and what you’ve moved stays there if you choose another.` }), move);
  const checks = s.checks.map(c => ({ c, on: h('input', { type: 'checkbox', checked: c.on }) }));
  for (const x of checks) x.on.addEventListener('change', () => save({ checksOff: checks.filter(y => !y.on.checked).map(y => y.c.kind) }));
  els.checks.replaceChildren(...checks.map(x => h('label', { class: 'written-down' }, x.on, ` ${x.c.title}`)));
}

async function loadBriefs() {
  const times = await api('GET', '/briefs/times');
  els.morning.value = times.morning;
  els.evening.value = times.evening;
}

async function loadUsage() {
  const usage = await api('GET', '/usage?days=1');
  const todayRow = usage.days[0];
  const rows = [];
  if (usage.backgroundPaused) rows.push(h('p', { class: 'secondary', text: 'Background reading is on the local model until midnight (over budget).' }));
  rows.push(h('h3', { class: 'label', text: 'Delta' }));
  if (!todayRow || todayRow.jobs.length === 0) rows.push(h('p', { class: 'secondary', text: 'Nothing yet today.' }));
  else for (const j of todayRow.jobs) {
    const tokens = j.inputTokens + j.outputTokens;
    const sub = `${j.model} · ${j.requests} request${j.requests === 1 ? '' : 's'} · ${(j.avgMs / 1000).toFixed(1)} s each`;
    rows.push(row('bolt', jobName(j.job), sub, pill(`${tokens.toLocaleString()} tokens`, j.budgetTokens > 0 ? 'off' : 'ok')));
  }
  // Each workspace reads on its own key, with its own budget.
  if (usage.workspaces?.length) {
    rows.push(h('h3', { class: 'label', text: 'Spaces' }));
    for (const w of usage.workspaces) {
      const sub = w.overBudget ? 'background reading paused until midnight (over its budget)' : 'background reading, on its own key';
      rows.push(row(openOrSealed(navList.find(x => x.name === w.name)?.settings).icon, workspaceTitle(w.name), sub,
        pill(`${w.tokensToday.toLocaleString()}${w.budget ? ` of ${w.budget.toLocaleString()}` : ''} tokens`, w.overBudget ? 'warn' : 'ok')));
    }
  }
  els.usage.replaceChildren(...rows);
}
