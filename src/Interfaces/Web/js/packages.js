// Packages: what's on the way, what's waiting at the post office (and the last day to pick it up), what just arrived,
// and today's mail from the USPS scans, from every workspace. #packages/<key> is one package: its card, what to do, and its
// history (key: Delta's own number, or another workspace's global id; that one's history stays in its workspace).
// The cards are worked out by Delta, so this page, the app and chat say the same thing.
import { api, engineApi, askSharing, whereIs, sharedWith, chosenWorkspace, h, icon, button, toast, attempt, confirmDialog, placeholder, day, whileSaving, SignedOut } from './ui.js';
import { shrink } from './attach.js';
import { hideState, hideButton } from './hide.js';
import { workspaceName } from './loops.js';
import { shareDeliveryButton, shareDeliveries } from './delivery-sharing.js';

let els, data = null;

export function mount(section) {
  els = { head: h('header', { class: 'page-head' }), body: h('div', { class: 'packages' }) };
  els.slip = h('input', { type: 'file', attrs: { accept: 'image/*', capture: 'environment', hidden: '' } });
  els.slip.addEventListener('change', () => sendSlip(els.slip.files?.[0]));
  section.append(els.head, els.body, els.slip);
}

/** #packages: the list; #packages/<id>: one package. */
export function show([id] = []) {
  if (id) showPackage(/^\d+$/.test(id) ? Number(id) : decodeURIComponent(id)); else showList();
}

// ---- the list ------------------------------------------------------------------------------------------

async function showList() {
  els.head.replaceChildren(h('h1', { text: 'Packages' }), h('div', { class: 'page-actions' },
    els.who = button('Who sees your packages', { icon: 'people', kind: 'ghost', onclick: () => shareDeliveries(null, showList) }),
    button('Pickup slip', { icon: 'camera', onclick: () => els.slip.click() })));
  els.who.hidden = !data?.sharing;
  if (!data) placeholder(els.body, 'Loading…');
  try {
    [data] = await Promise.all([api('GET', '/packages?days=3'), askSharing()]);
    els.who.hidden = !data.sharing;
    renderList();
    whileSaving('packages', data.packages, () => { if (!location.hash.startsWith('#packages/')) showList(); }, els.body);
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.body, `Couldn't load: ${e.message}`, 'bad');
  }
}

function renderList() {
  const waiting = data.packages.filter(p => p.waiting);
  const rest = data.packages.filter(p => !p.waiting);
  const parts = [];
  if (data.packages.length === 0) {
    parts.push(h('p', { class: 'empty', text: 'Nothing on the way. Packages show up here from shipping emails and USPS Informed Delivery; a notice left in your PO box can be added with Pickup slip.' }));
  }
  if (waiting.length) parts.push(h('h2', { class: 'section-title', text: 'Waiting at the post office' }), h('div', { class: 'package-grid' }, ...waiting.map(summary)));
  if (rest.length) parts.push(h('h2', { class: 'section-title', text: waiting.length ? 'Everything else' : 'On the way and just delivered' }), h('div', { class: 'package-grid' }, ...rest.map(summary)));
  if (data.mail.length) {
    const days = [...new Set(data.mail.map(m => m.day))];
    parts.push(h('h2', { class: 'section-title', text: 'Mail (USPS scans)' }), ...days.map(d => h('div', { class: 'card mail-day' },
      h('span', { class: 'hint', text: day(`${d}T12:00:00`) }),  // a date alone would be read as UTC midnight: the day before here
      ...data.mail.filter(m => m.day === d).map(m => h('div', { class: `mail-piece${m.important ? ' important' : ''}` },
        icon(m.important ? 'warning' : 'mail', 18),
        h('div', {}, h('span', { class: 'item-title normal', text: m.from }), h('span', { class: 'item-sub', text: m.summary })))))));
  }
  els.body.replaceChildren(...parts);
}

const chip = p => h('span', { class: `chip tone-${p.tone}`, text: p.chip });

// Where it lives and whether a change is on its way to it ("HGC · saving…"); nothing for Delta's own.
const where = p => [p.whose ? null : p.seen ? p.seen : p.workspace && p.workspace !== 'personal' ? whereIs(p.workspace, 'shopping', p.hidden) : null, p.pending ? 'saving…' : null].filter(Boolean).join(' · ');

export function summary(p) {
  const sub = [where(p), p.subtitle].filter(Boolean).join(' · ');
  return h('a', { class: 'package-card', href: `#packages/${p.key ?? p.id}` },
    h('span', { class: `package-icon tone-${p.tone}` }, icon(p.waiting ? 'mailbox' : 'package', 20)),
    h('span', { class: 'package-text' },
      h('span', { class: 'item-title', text: p.title }),
      sub ? h('span', { class: 'item-sub clamp', text: sub }) : null,
      chip(p)));
}

// ---- one package --------------------------------------------------------------------------------------

/** One package; again (quiet: without "Loading…" first) while a change to it is on its way to its workspace. */
async function showPackage(id, quiet = false) {
  els.head.replaceChildren(h('a', { class: 'btn ghost small back-link', href: '#packages' }, icon('back', 18), h('span', { text: 'Packages' })));
  if (!quiet) placeholder(els.body, 'Loading…');
  let p, hidden;
  try {
    [p] = await Promise.all([api('GET', `/packages/${encodeURIComponent(id)}`), askSharing()]);
    hidden = await hideState(p.card.gid);
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.body, e.message.includes('404') ? 'This package isn’t there any more.' : `Couldn't load: ${e.message}`, 'bad');
    return;
  }
  const c = p.card;
  const date = s => s ? new Date(`${s}T12:00:00`).toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric' }) : '—';
  const steps = h('ol', { class: 'steps' }, ...c.steps.map((s, i) => h('li', {
    class: `${i <= c.stage ? 'done' : ''}${i === c.stage ? ` now tone-${c.tone}` : ''}`, text: s,
  })));
  const tiles = h('div', { class: 'tiles' },
    tile('Expected', date(c.expected)),
    c.waiting ? tile('Pick up by', date(c.pickupBy)) : tile('Where', c.where || '—'),
    tile('Carrier', c.carrierName === 'carrier' ? '—' : c.carrierName, c.tracking));
  const notes = [...c.notes, ...(hidden?.text ? [{ kind: 'info', text: `${hidden.text}.` }] : []), ...(c.whose ? [{ kind: 'info', text: `${c.whose} shares this with you.${c.state === 'active' && c.status !== 'delivered' ? ' If you have it, say so here: it’s marked for them too.' : ''}` }] : []),
    ...(c.seen?.startsWith('Shared') ? [{ kind: 'info', text: `${c.seen}.` }] : []),
    ...(c.id == null && !c.whose ? [{ kind: 'info', text: `${sharedWith(c.workspace, 'shopping').length ? `${whereIs(c.workspace, 'shopping', c.hidden)}, in` : 'In'} ${workspaceName(c.workspace)}${c.pending ? ' · saving…' : ''}. Its updates stay there.` }] : [])].map(n => h('div', { class: `note ${n.kind === 'bad' ? 'warn' : n.kind}` }, icon(n.kind === 'info' ? 'info' : 'warning', 18), h('span', { text: n.text })));

  const actions = [];
  if (c.waiting) {
    const po = p.postOffice;
    const q = po.address || po.name || 'post office';
    if (!c.whose) actions.push(h('a', { class: 'btn', href: `https://www.google.com/maps/search/?api=1&query=${encodeURIComponent(q)}`, target: '_blank', rel: 'noopener' }, icon('open', 18), h('span', { text: 'Directions' })));
    actions.push(button('Picked up', { icon: 'check', kind: 'primary', onclick: () => act(c, id, 'picked-up', 'Marked picked up.') }));
  }
  if (c.trackUrl) actions.push(h('a', { class: 'btn', href: c.trackUrl, target: '_blank', rel: 'noopener' }, icon('open', 18), h('span', { text: `Track with ${c.carrierName}` })));
  if (c.state === 'active' && c.status !== 'delivered' && !c.waiting) {
    actions.push(button('Got it', { icon: 'check', onclick: () => act(c, id, 'picked-up', 'Marked as received.') }));
    if (!c.whose) actions.push(button('Not mine', { icon: 'close', kind: 'ghost', onclick: async () => {
      if (!await confirmDialog('Hide this package?', 'Delta stops showing and reminding you about it.', { ok: 'Hide' })) return;
      if (await attempt("Couldn't hide it", () => api('POST', path(c, 'hide')))) location.hash = '#packages';
    } }));
  }

  const share = shareDeliveryButton(c, () => showPackage(id, true));
  if (share) actions.push(share);
  const hide = hideButton(hidden, { gid: c.gid, name: c.title }, () => showPackage(id, true));
  if (hide) actions.push(hide);

  const history = [...p.events].reverse().map(e => h(e.link ? 'a' : 'div', {
    class: 'event', ...(e.link ? { href: e.link, target: '_blank', rel: 'noopener' } : {}),
  },
  h('span', { class: 'item-title normal', text: STATUS[e.status] ?? e.status }),
  e.detail ? h('span', { class: 'item-sub', text: e.detail }) : null,
  h('span', { class: 'hint', text: `${new Date(e.at).toLocaleString(undefined, { weekday: 'short', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })} · ${SOURCE[e.source] ?? 'Email'}` })));

  els.body.replaceChildren(h('div', { class: 'package-page' },
    h('div', { class: 'card package-main' },
      h('h1', { class: 'package-title', text: c.title }), c.subtitle ? h('p', { class: 'secondary', text: c.subtitle }) : null, chip(c), steps, tiles, ...notes),
    actions.length ? h('div', { class: 'package-actions' }, ...actions) : null,
    history.length ? h('div', { class: 'card' }, h('h2', { text: 'Updates' }), h('div', { class: 'events' }, ...history)) : null));
  const here = location.hash;  // only while it's still the package open
  whileSaving('package', [c], () => { if (location.hash === here) showPackage(id, true); }, els.body);
}

const tile = (label, value, sub) => h('div', { class: 'tile' }, h('span', { class: 'hint', text: label }), h('span', { class: 'tile-value', text: value }),
  sub ? h('span', { class: 'hint mono', text: sub }) : null);

const STATUS = {
  ordered: 'Ordered', labelCreated: 'Label created', inTransit: 'On the way', outForDelivery: 'Out for delivery', delivered: 'Delivered',
  held: 'Waiting at the post office', attempted: 'Delivery attempted', exception: 'Delayed', returned: 'Going back to the sender',
  cancelled: 'Cancelled', pickedUp: 'Picked up',
};
const SOURCE = { digest: 'Informed Delivery', slip: 'Your photo', user: 'Marked by hand', email: 'Email', carrier: 'The carrier' };

// Delta's own by number; another workspace's by its global id, sent on to that workspace.
const path = (c, what) => c.id != null ? `/packages/${c.id}/${what}` : `/items/${encodeURIComponent(c.gid)}/${what}`;

async function act(c, id, what, done) {
  if (await attempt("Couldn't save that", () => api('POST', path(c, what)))) {
    toast(done);
    showPackage(id);
  }
}

// ---- a photo of a notice left in the PO box ---------------------------------------------------------------

async function sendSlip(file) {
  els.slip.value = '';
  if (!file) return;
  toast('Reading the notice…');
  const image = await shrink(file);
  let card;
  // Read in the workspace chosen (the one with the PO box, Personal unless changed): its card, by that workspace's global id.
  if (await attempt("Couldn't read it", async () => { card = await engineApi('POST', '/packages/slip', { image, mediaType: 'image/jpeg' }); })) {
    const where = chosenWorkspace();
    location.hash = !where ? `#packages/${card.id}`
      : `#packages/${encodeURIComponent(`${where}:package:${card.id}`)}`;
  }
}
