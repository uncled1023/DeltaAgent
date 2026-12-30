// The house, for someone it's shared with (docs/architecture/household.md, "Inviting someone"): their own Delta connects to its
// workspace without anyone typing a code. The invitation said which workspace, by its fingerprint, so this browser approves
// that one and no other; without it (another browser, or it was shared later) the person compares the fingerprint themself.
import { api, workspaceTitle, h, button, toast, confirmDialog, pageWorkspaces } from './ui.js';
import * as seal from './seal.js';

const plain = print => (print ?? '').replaceAll(/[^0-9a-z]/gi, '').toLowerCase();
const keyOf = username => `delta-household:${username}`;
const WAIT = 90000;

/** What the invitation said, kept until it's connected. Per person: people may share a browser. */
export function expect(username, house, print) {
  localStorage.setItem(keyOf(username), JSON.stringify({ house, print: plain(print) }));
}

let username = null;
async function expected() {
  username ??= (await api('GET', '/me')).username;
  try { return JSON.parse(localStorage.getItem(keyOf(username))); } catch { return null; }
}

/** When the invitation said which it is: connects it, with nothing to ask. Otherwise nothing: Settings offers it. */
export async function connectQuietly() {
  const e = await expected();
  if (!e) return;
  const offer = await api('GET', '/household');
  if (offer.workspace !== e.house) return;  // not offered (yet)
  if (!(await seal.status()).approved) return;
  await connect(offer);
  toast(`${workspaceTitle(e.house)} is connected.`);
}

let connecting = null;
export function connect(offer, ask = null) {
  connecting ??= connectNow(offer.workspace, ask).finally(() => { connecting = null; });
  return connecting;
}

async function connectNow(name, ask) {
  const title = workspaceTitle(name);
  const find = async () => (await api('GET', '/workspaces')).find(w => w.name === name);
  let w = await find();
  if (!w?.online) {
    await api('POST', '/household/join', { check: await seal.ownerCheckFor(name) });
    const until = Date.now() + WAIT;
    do {
      if (Date.now() > until) throw new Error(`${title} didn’t connect. Try again in a moment; if it still doesn’t, ask whoever runs this server.`);
      await new Promise(r => setTimeout(r, 1500));
      w = await find();
    } while (!w?.online);
  }
  if (!w.approved) {
    const print = await seal.workspaceFingerprint(name, w.signPub);
    const e = await expected();
    if (e?.house === name ? e.print !== plain(print) : !await ask?.(title, print)) {
      throw new Error(e?.house === name ? `This isn’t the ${title} your invitation was for, so it wasn’t approved. Tell whoever invited you.`
        : `${title} wasn’t approved.`);
    }
    await seal.approveWorkspace(w);
  }
  const settings = JSON.parse(w.settings || '{}');
  // Open, so their Delta can read it. Nothing of theirs goes in: it's everyone's.
  if (settings.out !== 'full') await seal.saveWorkspaceSettings(name, { ...settings, out: 'full', actions: 'act', in: [], localIn: null });
  await api('PUT', '/delta/settings', { houseWorkspace: name });
  if (await expected()) localStorage.removeItem(keyOf(username));
  pageWorkspaces(true).catch(() => {});
}

const compare = (title, print) => confirmDialog(`Is this ${title}?`,
  `Ask whoever shares it to open Settings → People → ${title} beside your name, and compare. Only if it shows exactly ${print}.`, { ok: 'It matches: connect' });

/** In Settings: the house, when it's shared and not connected here yet. */
export async function show(box, onchange) {
  const offer = await api('GET', '/household');
  if (!offer.workspace || offer.connected) { box.replaceChildren(); return; }
  const title = workspaceTitle(offer.workspace);
  const approved = (await seal.status().catch(() => null))?.approved;
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  const go = button('Connect', { kind: 'primary', disabled: !approved, onclick: async () => {
    go.disabled = true;
    status.textContent = `Connecting ${title}…`;
    try {
      await connect(offer, compare);
      toast(`${title} is connected.`);
      await show(box, onchange);
      onchange?.();
    } catch (e) {
      status.textContent = e.message;
      go.disabled = false;
    }
  } });
  box.replaceChildren(h('section', { class: 'card' }, h('h2', { text: `${title} is shared with you` }),
    h('p', { class: 'secondary', text: approved ? 'Connect it, and your Delta can use what you’re allowed in it. Your own things stay out of it unless you put them there.'
      : 'To connect it, set up encryption and approve this browser first (Devices and encryption).' }),
    h('div', { class: 'row-actions' }, go, approved ? null : h('a', { class: 'btn soft', href: '#settings/devices', text: 'Devices and encryption' })), status));
}
