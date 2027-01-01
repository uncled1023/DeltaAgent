// The set up guide (docs/architecture/household.md, "Setting it up"): one step on the screen at a time, for people who have
// never set anything like this up. It starts with who Delta is for, just you or a household, and does the technical parts
// itself (places.js). What's done is read from what's really there (/setup/progress), so leaving and coming back loses
// nothing, and a household can be set up later from where a solo one is.
import { api, h, icon, button, toast, attempt, field, workspaceTitle, pageWorkspaces, SignedOut } from './ui.js';
import * as seal from './seal.js';

let root, state = null, at = null, poll = 0, drawn = 0;
/** The recovery key, from when it's made until it's said to be kept: it's shown only now, so leaving the page is asked about. */
let recovery = null;
addEventListener('beforeunload', e => { if (recovery) e.preventDefault(); });

/** Shown inside Settings (its heading is Settings'). */
export function mount(section) {
  root = h('div', { class: 'guide' });
  section.append(root);
}

export async function show() {
  const mine = ++drawn;
  stop();
  if (!root.childElementCount) root.replaceChildren(h('p', { class: 'secondary', text: 'One moment…' }));
  try {
    await refresh();
    if (mine !== drawn) return;
    at = recovery ? 'recovery' : steps().find(s => !s.done && !s.optional)?.key ?? null;
    draw();
  } catch (e) {
    if (!(e instanceof SignedOut)) root.replaceChildren(h('p', { class: 'empty bad', text: `Couldn't ask Delta: ${e.message}` }));
  }
}

export function hide() { drawn++; stop(); }
const stop = () => { clearInterval(poll); poll = 0; };

/** Asks again every few seconds while a step waits for something elsewhere (the phone). */
function watch(check) {
  stop();
  const mine = drawn;
  let busy = false;
  poll = setInterval(async () => {
    if (busy || document.hidden) return;
    busy = true;
    try { if (mine === drawn) await check(); } catch { /* asked again shortly */ } finally { busy = false; }
  }, 3000);
}

async function refresh() {
  const [p, st] = await Promise.all([api('GET', '/setup/progress'), secure() ? seal.status().catch(() => null) : null]);
  // For someone who was invited: whether the home is shared with them, and connected.
  const home = p.runsInstall ? null : await api('GET', '/household').catch(() => null);
  state = { p, st, home, approved: !!st?.approved };
}

/** Browsers let a page hold keys only at an https address, or on the computer itself. */
const secure = () => globalThis.isSecureContext && !!globalThis.crypto?.subtle;
const localHere = () => ['localhost', '127.0.0.1', '[::1]'].includes(location.hostname);

// ---- the steps ---------------------------------------------------------------------------------------------------------

function steps() {
  const { p, home, approved } = state;
  const household = p.usedBy === 'household';
  const ok = w => w.exists && w.approved && w.open && w.running;
  const you = { key: 'you', title: 'About you', done: p.nameKnown, draw: drawYou };
  const keep = { key: 'recovery', title: 'Your recovery key', done: !recovery && (secure() ? approved : p.encryption), draw: drawRecovery };
  const phone = { key: 'phone', title: 'Your phone', done: p.phone && p.phoneApproved, optional: true, draw: drawPhone };
  if (!p.runsInstall) {
    return [you, keep,
      p.deltaKey ? null : { key: 'claude', title: 'Claude', done: false, draw: drawNoKey },
      home?.workspace ? { key: 'home', title: 'Your home', done: home.connected, draw: drawJoinHome } : null,
      phone,
      { key: 'own', title: 'Your own mail and calendars', done: ok(p.personal), optional: true, draw: drawOwn }].filter(Boolean);
  }
  return [
    { key: 'who', title: 'Who it’s for', done: !!p.usedBy, draw: drawWho },
    you, keep,
    { key: 'claude', title: 'Connect Claude', done: p.deltaKey, draw: drawClaude },
    { key: 'ready', title: household ? 'Get your home ready' : 'Get Delta ready', done: ok(p.personal) && (!household || p.hasHouse && ok(p.house)), draw: drawReady },
    household ? { key: 'move', title: 'What you share', done: false, optional: true, draw: drawMove } : null,
    household ? { key: 'family', title: 'Your household', done: p.people > 0, optional: true, draw: drawFamily } : null,
    phone].filter(Boolean);
}

/** Saves what a step did and goes to the next one that's left; past the last, the end. */
async function next() {
  const from = at;
  await refresh();
  const all = steps();
  at = all.slice(all.findIndex(s => s.key === from) + 1).find(s => !s.done)?.key ?? all.find(s => !s.done && !s.optional)?.key ?? null;
  draw();
}

const go = key => { at = key; draw(); };

function draw() {
  stop();
  const all = steps(), i = all.findIndex(s => s.key === at);
  root.replaceChildren(...(i < 0 ? [drawEnd(all)] : [
    h('div', { class: 'guide-where' },
      i > 0 ? button('Back', { icon: 'back', kind: 'ghost small', onclick: () => go(all[i - 1].key) }) : null,
      h('span', { class: 'hint', text: `Step ${i + 1} of ${all.length}` }),
      h('div', { class: 'guide-dots', attrs: { 'aria-hidden': 'true' } }, all.map((s, n) => h('span', { class: n === i ? 'now' : s.done ? 'done' : '' }))),
      h('a', { class: 'hint guide-later', href: '#today', text: 'Finish later' })),
    h('section', { class: 'card guide-card' }, all[i].draw(all[i]))]));
  root.querySelector('.guide-card h2')?.focus();
  root.closest('.view')?.scrollTo?.(0, 0);
}

const head = (title, text) => [h('h2', { class: 'guide-title', text: title, attrs: { tabindex: '-1' } }), text ? h('p', { class: 'guide-text', text }) : null];
const foot = (...buttons) => h('div', { class: 'guide-foot' }, buttons);
const line = () => h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
const onward = (label = 'Continue') => button(label, { kind: 'primary', onclick: next });
const numbered = (...items) => h('ol', { class: 'guide-list' }, items.map(i => h('li', {}, i)));

/** A button that does something and goes on; what went wrong shows under it, and it can be pressed again. */
function doing(label, status, work) {
  return button(label, { kind: 'primary', onclick: async () => {
    status.classList.remove('bad');
    status.textContent = '';
    try { if (await work() !== false) await next(); } catch (e) {
      if (e instanceof SignedOut) return;
      status.classList.add('bad');
      status.textContent = e.message;
    }
  } });
}

// ---- who it's for --------------------------------------------------------------------------------------------------------

function drawWho() {
  const { p } = state;
  const choose = usedBy => async () => {
    if (await attempt("Couldn't save it", () => api('PUT', '/delta/settings', { usedBy }))) await next();
  };
  const choice = (usedBy, ic, title, text) => h('button', { class: `guide-choice${p.usedBy === usedBy ? ' chosen' : ''}`, type: 'button', onclick: choose(usedBy),
    attrs: { 'aria-pressed': String(p.usedBy === usedBy) } },
  icon(ic, 34), h('span', { class: 'title', text: title }), h('span', { class: 'secondary', text }));
  // A home that's shared already stays shared: what's in it has no way back to one person.
  if (p.hasHouse) return [head('Delta is for your household', 'Your home is shared already, so there’s nothing to choose here.'), foot(onward())];
  return [head('Who is Delta for?', 'You can set up a household later, too.'),
    h('div', { class: 'guide-choices' },
      choice('solo', 'person', 'Just me', 'One person. Everything in Delta is yours.'),
      choice('household', 'home', 'My household', 'You and the people you live with. You share the home, and everyone has their own private Delta.'))];
}

// ---- about you -----------------------------------------------------------------------------------------------------------

function drawYou() {
  const name = h('input', { maxLength: 100, autocomplete: 'given-name' });
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  const status = line();
  let was = null;
  api('GET', '/you').then(({ you }) => { was = you; if (!name.value && you.name !== 'the user') name.value = you.name; }).catch(() => {});
  return [head('What should Delta call you?'), field('Your first name', name),
    h('p', { class: 'hint', text: 'You can add your address and other details later, in Settings → About you.' }), status,
    foot(doing('Continue', status, async () => {
      if (!name.value.trim()) throw new Error('Type your name first.');
      was ??= (await api('GET', '/you')).you;
      await api('PUT', '/you', { name: name.value.trim(), fullName: was.fullName, nicknames: was.nicknames, timeZone: state.p.nameKnown ? was.timeZone : zone || was.timeZone });
    }))];
}

// ---- the recovery key ----------------------------------------------------------------------------------------------------

function drawRecovery(step) {
  const { st, p } = state;
  const status = line();
  if (recovery) return showRecovery();
  if (step.done) return [head('Your recovery key is made', 'It was shown once, when it was made. If you’ve lost it, keep at least one of your devices signed in: each can let in another.'), foot(onward())];
  if (!secure()) {
    return [head('This page can’t keep your key safe', p.runsInstall
      ? 'Browsers only allow that on the computer Delta is installed on, or at an address that starts with https.'
      : 'Browsers only allow that at an address that starts with https. You can do this step in the Delta app on your phone instead.'),
    p.runsInstall ? h('p', { class: 'guide-text', text: 'On the computer Delta is installed on, open Delta from http://localhost (Delta Setup’s “Open Delta” button does), sign in, and carry on there.' }) : null,
    p.runsInstall ? null : [pairing(), h('p', { class: 'hint', text: 'In the app: Settings → Devices and encryption → Set up. It shows your recovery key: write it down.' })],
    foot(button('Check again', { kind: 'soft', onclick: next }))];
  }
  if (st?.setUp) {
    // Set up before, on another device: this browser has to be let in.
    const input = h('input', { autocomplete: 'off', spellcheck: false });
    watch(async () => { await refresh(); if (state.approved) await next(); });
    return [head('Let this browser in', 'You’ve set Delta up on another device. For your privacy, one of your devices has to let this browser in.'),
      numbered('On your phone, open the Delta app → Settings → Devices and encryption.', h('span', {}, 'Approve ', h('strong', { text: st.me?.device?.name ?? st.me?.name ?? 'this browser' }), ' if it shows ', h('strong', { text: st.me?.fingerprint ?? '' }), '.')),
      h('p', { class: 'hint', text: 'This page goes on by itself when you have.' }),
      h('details', { class: 'disclosure' }, h('summary', { text: 'I have my recovery key instead' }), h('div', { class: 'stack' }, field('Recovery key', input), status,
        doing('Use it', status, async () => { await seal.useRecovery(input.value); })))];
  }
  return [head('Keep your private things private', 'Delta locks what’s private with a key that only your devices have. In case you ever lose them all, you get one spare: your recovery key.'),
    h('p', { class: 'guide-text', text: 'Have a pen ready, or a password manager open. It’s shown only once.' }), status,
    foot(button('Show my recovery key', { kind: 'primary', onclick: async () => {
      try { recovery = await seal.setUp(); draw(); } catch (e) { if (!(e instanceof SignedOut)) { status.classList.add('bad'); status.textContent = e.message; } }
    } }))];
}

function showRecovery() {
  const status = line();
  const kept = h('input', { type: 'checkbox' });
  return [head('Write this down', 'Keep it somewhere safe that isn’t this computer. Without it, losing all your devices means starting over.'),
    h('div', { class: 'code recovery-key' }, h('div', { class: 'code-digits', text: recovery })),
    h('div', {}, button('Copy it', { kind: 'soft small', onclick: async () => {
      try { await navigator.clipboard.writeText(recovery); toast('Copied. Paste it into your password manager.'); } catch { toast("Couldn't copy. Select it instead."); }
    } })),
    h('label', { class: 'written-down' }, kept, ' I’ve saved it somewhere safe'), status,
    foot(doing('Continue', status, async () => {
      if (!kept.checked) throw new Error('Tick the box once it’s saved: it won’t be shown again.');
      recovery = null;
    }))];
}

// ---- Claude --------------------------------------------------------------------------------------------------------------

const drawNoKey = () => [head('Almost there', 'Delta isn’t connected to Claude yet, so it can’t answer. Ask the person who invited you to finish setting it up.'), foot(button('Check again', { kind: 'soft', onclick: next }))];

function drawClaude(step) {
  const key = h('input', { type: 'password', placeholder: 'sk-ant-…', attrs: { autocomplete: 'off', spellcheck: 'false' } });
  const status = line();
  const household = state.p.usedBy === 'household';
  if (step.done) return [head('Claude is connected', 'To use another key, go to Settings → Its model, briefs and usage.'), foot(onward())];
  return [head('Connect Claude', 'Claude is the AI Delta thinks with. It’s made by a company called Anthropic, and you pay them directly for what Delta uses.'),
    numbered(
      h('span', {}, 'Open ', h('a', { href: 'https://console.anthropic.com/', attrs: { target: '_blank', rel: 'noopener' }, text: 'console.anthropic.com' }), ' and sign in, or make an account.'),
      'Add a little credit there, under Billing. A Claude subscription doesn’t count: this is separate.',
      'Open API keys, choose Create key, and copy it.',
      'Paste it here.'),
    field('Your key', key, { hint: `It’s like a password: don’t share it.${household ? ' Everyone in your household uses this one, and you can set a daily limit for each person.' : ''}` }), status,
    foot(doing('Connect', status, async () => {
      if (!key.value.trim()) throw new Error('Paste the key first.');
      await api('PUT', '/delta/key', { key: key.value.trim(), try: true });
      key.value = '';
    }))];
}

// ---- getting it ready: nothing to do but wait ------------------------------------------------------------------------------

function drawReady(step) {
  const { p } = state;
  const household = p.usedBy === 'household';
  const jobs = [
    { title: 'Your private space', text: 'For your own notes, to-dos, mail and calendars.', place: p.personal, run: places => say => places.ready(p.personal.name, say) },
    household ? { title: 'Your home’s shared space', text: 'For the shopping list, shared to-dos, and the house.', place: p.house, run: places => say => places.readyHouse(p.house.name, say) } : null,
  ].filter(Boolean);
  const rows = jobs.map(() => ({ mark: h('span', { class: 'row-icon' }), sub: h('div', { class: 'sub' }) }));
  const mark = (i, name, text) => { rows[i].mark.replaceChildren(icon(name, 20)); rows[i].sub.textContent = text; };
  jobs.forEach((j, i) => mark(i, step.done ? 'check' : 'hourglass', j.text));
  const status = line();
  const list = h('div', { class: 'rows' }, jobs.map((j, i) => h('div', { class: 'row' }, rows[i].mark, h('div', { class: 'text' }, h('div', { class: 'title', text: j.title }), rows[i].sub))));
  if (step.done) return [head('Everything’s ready'), list, foot(onward())];
  return [head(household ? 'Get your home ready' : 'Get Delta ready', 'Delta does this part. It takes a minute or two, and you can leave this page open.'), list, status,
    foot(doing('Start', status, async () => {
      if (!state.approved) throw new Error('Do the recovery key step first.');
      const places = await import('./places.js');
      for (const [i, j] of jobs.entries()) {
        mark(i, 'hourglass', 'Starting…');
        try { await j.run(places)(text => mark(i, 'hourglass', text)); } catch (e) { mark(i, 'warning', 'Not finished. Start again to carry on from here.'); throw e; }
        mark(i, 'check', 'Ready');
      }
    }))];
}

// ---- a household: what's shared, and who's in it ----------------------------------------------------------------------------

function drawMove() {
  const { personal, house } = state.p;
  return [head('What does your household share?', 'Pick what everyone at home should have, like the shopping list and the lights. Nothing moves until you’ve seen the list and chosen.'),
    h('p', { class: 'guide-text', text: 'Moving something back isn’t possible yet, so if you’re not sure about something, leave it: you can move it later, in Settings → Your household. Your mail, messages and chats always stay yours.' }),
    foot(button('Not now', { kind: 'ghost', onclick: next }),
      button('Show me the list', { kind: 'primary', onclick: async () => {
        await attempt("Couldn't get the list", async () => {
          const moved = await (await import('./home-move.js')).moveHome(personal.name, house.name);
          if (moved !== false) await next();
        });
      } }))];
}

function drawFamily() {
  const box = h('div', { class: 'stack' }, h('p', { class: 'secondary', text: 'One moment…' }));
  const end = foot(button('Nobody else for now', { kind: 'ghost', onclick: next }));
  const load = async () => {
    const people = await (await import('./people.js')).family(box, load);
    if (people) end.replaceChildren(onward('That’s everyone'));
  };
  load().catch(e => { if (!(e instanceof SignedOut)) box.replaceChildren(h('p', { class: 'hint tone-warn', text: e.message })); });
  return [head('Who lives with you?', 'Add each person, and Delta gives you a link to send them. They choose their own password, and their chats are private: you can’t read them, and they can’t read yours.'),
    box, end];
}

/** Someone who was invited: the home connects by itself when their link said which it is; otherwise they're asked. */
function drawJoinHome(step) {
  if (step.done) return [head('Your home is connected'), foot(onward())];
  const box = h('div', {}, h('p', { class: 'secondary', text: 'Connecting your home…' }));
  const mine = drawn;
  (async () => {
    const household = await import('./household.js');
    const done = async () => { if (mine === drawn && at === 'home') await next(); };
    try { await household.connectQuietly(); } catch (e) { if (e instanceof SignedOut) return; toast(e.message); }
    if ((await api('GET', '/household')).connected) await done(); else await household.show(box, done);
  })().catch(e => { if (!(e instanceof SignedOut)) box.replaceChildren(h('p', { class: 'hint tone-warn', text: e.message })); });
  return [head('Your home', 'The shopping list, and whatever else is shared with you at home.'), box, foot(button('Later', { kind: 'ghost', onclick: next }))];
}

// ---- the phone -------------------------------------------------------------------------------------------------------------

/** Where to get the app, and a code to type in it. */
function pairing() {
  const get = h('span', { text: 'Install the Delta app on your phone (Android).' });
  api('GET', '/updates/available').then(list => {
    const app = list.find(x => x.component === 'phone');
    if (app) get.replaceChildren('On your phone (Android), open ', h('strong', { text: !localHere() ? location.origin : state.p.address ?? 'this page' }), ', sign in, and ', h('a', { href: app.url, attrs: { download: app.file }, text: 'download the app' }), '. Open the file to install it.');
  }).catch(() => {});
  const code = h('div', { class: 'guide-code' });
  const make = button('Show my code', { kind: 'soft small', onclick: () => attempt("Couldn't make a code", async () => {
    const made = await api('POST', '/pairing/code');
    const until = new Date(made.expires).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });
    code.replaceChildren(h('div', { class: 'code-digits', text: `${made.code.slice(0, 3)} ${made.code.slice(3)}` }), h('p', { class: 'hint', text: `Works once, until ${until}.` }));
    make.querySelector('span').textContent = 'New code';
  }) });
  return numbered(get,
    h('span', {}, 'In the app, open Settings → Connection. For Delta’s address, type ', h('strong', { text: !localHere() ? location.origin : state.p.address ?? 'the address you open Delta at from other devices' }), '.'),
    h('span', {}, 'Then type this code: ', make, code));
}

function drawPhone(step) {
  if (step.done) return [head('Your phone is connected', 'To add another device, go to Settings → Devices and encryption.'), foot(onward())];
  const approve = h('div', { class: 'stack' });
  let asked = null;
  const check = async () => {
    await refresh();
    if (state.p.phone && state.p.phoneApproved) { toast('Your phone is connected.'); await next(); return; }
    const k = state.approved ? state.st.keys.filter(x => !x.valid && !x.revocation && x.device?.kind === 'phone').at(-1) : null;
    if (!k || asked === k.keyId) return;
    asked = k.keyId;
    const status = line();
    approve.replaceChildren(h('div', { class: 'code' },
      h('p', { text: `${k.device.name} is connecting. On it, open Settings → Devices and encryption. Does it show exactly this?` }),
      h('div', { class: 'code-digits guide-print', text: k.fingerprint }), status,
      h('div', { class: 'row-actions' }, button('Yes, it’s the same', { kind: 'primary', onclick: async () => {
        try { await seal.approveKey(k); asked = null; await check(); } catch (e) { if (!(e instanceof SignedOut)) status.textContent = e.message; }
      } }), button('No', { kind: 'soft', onclick: () => approve.replaceChildren(h('p', { class: 'hint tone-warn', text: 'Then don’t connect it. Under Settings → Devices and encryption, remove it, and start again with a new code.' })) }))));
  };
  watch(check);
  check().catch(() => {});
  return [head('Connect your phone', 'For reminders, talking to Delta, and asking it things when you’re out. No Android phone? Skip this, and use this website on any phone.'),
    pairing(), approve, h('p', { class: 'hint', text: 'This page goes on by itself when it’s connected.' }), foot(button('Skip for now', { kind: 'ghost', onclick: next }))];
}

// ---- someone who was invited: a private space of their own -------------------------------------------------------------------

function drawOwn(step) {
  const { personal, host } = state.p;
  const status = line();
  if (step.done) return [head('Your private space is ready'), foot(onward())];
  return [head('Want Delta to read your mail or calendar?', 'It gets a private space only your Delta can read. You don’t need one for what you share at home.'),
    host ? null : h('p', { class: 'hint tone-warn', text: 'This can’t be set up just now: Delta’s helper isn’t running. Ask whoever set Delta up.' }), status,
    foot(button('Not now', { kind: 'ghost', onclick: next }), host ? doing('Set it up', status, async () => {
      if (!state.approved) throw new Error('Do the recovery key step first.');
      await (await import('./places.js')).ready(personal.name, text => { status.textContent = text; });
    }) : null)];
}

// ---- the end ---------------------------------------------------------------------------------------------------------------

function drawEnd(all) {
  const { p, home } = state;
  const page = (name, tab) => `#settings/workspace/${encodeURIComponent(name)}/${tab}`;
  const more = [
    p.personal.exists ? ['mail', 'Your mail and calendars', 'So Delta can remind you, and answer questions about them.', page(p.personal.name, 'connectors')] : null,
    p.runsInstall ? ['home', 'Your smart home', 'Lights, locks and sensors, through Home Assistant.', page(p.hasHouse ? p.house.name : p.personal.name, 'connectors')] : null,
    p.runsInstall && p.usedBy !== 'household' ? ['people', 'Share Delta at home', 'Set up a household, and invite the people you live with.', '#settings/people'] : null,
    home?.workspace && home.connected ? ['shopping', 'The shopping list', `Shared with everyone in ${workspaceTitle(home.workspace)}.`, '#shopping'] : null,
  ].filter(Boolean);
  const left = all.filter(s => !s.done && s.key !== 'move');
  pageWorkspaces(true).catch(() => {});
  return h('section', { class: 'card guide-card' }, head('You’re all set', 'Delta is ready. Say hello in Chat, or connect more:'),
    h('div', { class: 'rows' }, more.map(([ic, title, text, href]) => h('a', { class: 'row guide-more', href }, h('span', { class: 'row-icon' }, icon(ic, 20)),
      h('div', { class: 'text' }, h('div', { class: 'title', text: title }), h('div', { class: 'sub', text })), icon('chevron', 20)))),
    left.length ? h('div', {}, h('h3', { class: 'label', text: 'You skipped' }), h('div', { class: 'row-actions' }, left.map(s => button(s.title, { kind: 'soft small', onclick: () => go(s.key) })))) : null,
    h('details', { class: 'disclosure' }, h('summary', { text: 'Go back to a step' }), h('div', { class: 'guide-steps' }, all.map(s => button(s.title, { icon: s.done ? 'check' : undefined, kind: 'ghost small', onclick: () => go(s.key) })))),
    foot(h('a', { class: 'btn ghost', href: '#today', text: 'Go to Today' }), h('a', { class: 'btn primary', href: '#chat', text: 'Say hello' })));
}
