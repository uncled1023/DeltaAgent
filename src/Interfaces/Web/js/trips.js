// Trips: upcoming trips (from booking emails and the calendar) and standalone plans, each trip's days, and an
// editor for any booking. What you change in a booking stays as you set it when Delta reads its email again.
import { api, askSharing, whereIs, h, icon, button, toast, attempt, dialog, confirmDialog, field, autogrow, placeholder, SignedOut } from './ui.js';
import { workspaceName } from './loops.js';
import * as seal from './seal.js';
import { cardsNode } from './chat.js';
import { openHistory } from './history.js';
import { hideState, hideLabel, hideItem } from './hide.js';
import { shareTripButton } from './trip-sharing.js';

const KINDS = {
  flight: 'Flight', hotel: 'Hotel', car: 'Car rental', train: 'Train', bus: 'Bus', restaurant: 'Restaurant', event: 'Event',
  appointment: 'Appointment', meeting: 'Meeting', errand: 'Errand', other: 'Other',
};
const KIND_ICONS = { flight: 'flight', hotel: 'hotel', car: 'car', train: 'train', bus: 'train', restaurant: 'restaurant', event: 'event', appointment: 'event', meeting: 'event', errand: 'event', other: 'event' };
const NOTE_ICONS = { warn: 'warning', info: 'info', good: 'good' };
const SOURCES = { email: 'From an email', calendar: 'From your calendar', text: 'From a text', voicemail: 'From a voicemail', manual: 'You added this' };

let els, list = null, key = null;

export function mount(section) {
  els = {
    section,
    head: h('header', { class: 'page-head' }),
    body: h('div', { class: 'trips-body' }),
  };
  section.append(els.head, els.body);
}

/** #trips: the list; #trips/<key>: one trip. */
export function show([tripKey] = []) {
  key = tripKey ?? null;
  if (key) showTrip(key); else showList();
}

const kindIcon = kind => icon(KIND_ICONS[kind] ?? 'event', 18);

// ---- the list --------------------------------------------------------------------------------------------

async function showList() {
  els.head.replaceChildren(h('h1', { text: 'Trips' }), h('div', { class: 'page-actions' }, button('Add a plan', { icon: 'add', kind: 'primary', onclick: () => editBooking(null) })));
  if (!list) placeholder(els.body, 'Loading…');
  else renderList();
  try {
    [list] = await Promise.all([api('GET', '/trips'), askSharing()]);
    await seal.openCards(list, () => {});  // a Sealed workspace's bookings, on an approved browser
    if (key === null) renderList();
  } catch (e) {
    if (!(e instanceof SignedOut) && key === null) placeholder(els.body, `Couldn't load trips: ${e.message}`, 'bad');
  }
}

function renderList() {
  const { trips, plans, theirs = [] } = list;
  const parts = [];
  parts.push(h('h2', { class: 'section-title', text: 'Upcoming trips' }));
  if (trips.length === 0) parts.push(h('p', { class: 'empty', text: 'No trips coming up. Delta finds them in booking emails.' }));
  else parts.push(h('div', { class: 'cards' }, trips.map(tripCard)));
  parts.push(h('h2', { class: 'section-title', text: 'Plans' }));
  if (plans.length === 0) parts.push(h('p', { class: 'empty', text: 'No other plans. Dinners, shows and the like show up here.' }));
  else parts.push(h('div', { class: 'list' }, plans.map(bookingRow)));
  // What others at home share that the user isn't going on, by whose it is.
  for (const whose of new Set(theirs.map(t => t.whose))) {
    parts.push(h('h2', { class: 'section-title', text: `${whose}’s trips and plans` }));
    parts.push(h('p', { class: 'hint', text: `${whose} shares these with you. Delta doesn’t count them as yours.` }));
    for (const t of theirs.filter(x => x.whose === whose && x.trip)) {
      parts.push(h('p', { class: 'secondary' }, h('strong', { text: t.title }), ` · ${t.dates}`), h('div', { class: 'list' }, t.bookings.map(bookingRow)));
    }
    const single = theirs.filter(x => x.whose === whose && !x.trip).flatMap(t => t.bookings);
    if (single.length && theirs.some(x => x.whose === whose && x.trip)) parts.push(h('p', { class: 'secondary' }, h('strong', { text: 'Other plans' })));
    if (single.length) parts.push(h('div', { class: 'list' }, single.map(bookingRow)));
  }
  els.body.replaceChildren(...parts);
}

function tripCard(t) {
  const when = t.days === 0 ? 'Now' : t.days === 1 ? 'Tomorrow' : `In ${t.days} days`;
  return h('a', { class: 'trip-card', href: `#trips/${encodeURIComponent(t.key)}` },
    h('div', { class: 'trip-top' },
      h('span', { class: 'pill off', text: when }),
      t.weather ? h('span', { class: 'hint', text: `${t.weather.condition}, ${t.weather.high}°${t.weather.typical ? ' (typical)' : ''}` }) : null),
    h('h3', { text: t.destination }),
    h('p', { class: 'secondary', text: `${t.dates}${t.nights ? ` · ${t.nights} night${t.nights === 1 ? '' : 's'}` : ''}` }),
    t.seen ? h('p', { class: 'hint', text: t.seen }) : null,
    t.note ? h('p', { class: `note ${t.note.kind}` }, icon(NOTE_ICONS[t.note.kind] ?? 'info', 16), h('span', { text: t.note.text })) : null,
    h('div', { class: 'trip-kinds' }, t.bookings.slice(0, 8).map(b => h('span', { class: 'chip', attrs: { title: b.title } }, kindIcon(b.kind), b.short))));
}

// A booking by its key: Delta's own by number, another workspace's by global id (a change goes to that workspace). A Sealed
// workspace's is only its times ("Work flight"): nothing to edit here.
const bookingKey = b => b.key ?? b.bookingKey ?? b.id ?? b.bookingId;

/** Whose a booking is, or who sees it: "Robin's", "Shared with Robin", "in Household, shared with Robin". */
const about = b => b.whose ? `${b.whose}’s` : b.seen || (b.workspace ? whereIs(b.workspace, 'calendars', b.hidden) : '');

function bookingRow(b) {
  const cancelled = b.status === 'cancelled';
  return h('article', { class: `item${cancelled ? ' closed' : ''}` },
    h('div', { class: 'item-row' },
      h('span', { class: 'kind-icon' }, kindIcon(b.kind)),
      h('button', { class: 'item-main', type: 'button', disabled: !!b.sealed, onclick: () => editBooking(bookingKey(b)) },
        h('span', { class: 'item-title', text: b.title }),
        h('span', { class: 'item-sub', text: [about(b), b.start, b.sub].filter(Boolean).join(' · ') })),
      cancelled ? h('span', { class: 'pill bad', text: 'Cancelled' }) : null,
      b.link ? h('a', { class: 'btn ghost icon-only', href: b.link, target: '_blank', rel: 'noopener noreferrer', attrs: { 'aria-label': 'Open where it came from', title: 'Open where it came from' } }, icon('open', 18)) : null,
      shareTripButton({ ...b, key: bookingKey(b) }, refresh, { iconOnly: true }),
      b.sealed || b.mayChange === false ? null : button('Edit', { icon: 'edit', iconOnly: true, kind: 'ghost', onclick: () => editBooking(bookingKey(b)) })));
}

// ---- one trip --------------------------------------------------------------------------------------------

async function showTrip(tripKey) {
  const summary = list?.trips.find(t => t.key === tripKey);
  els.head.replaceChildren(
    h('div', { class: 'title-block' },
      h('a', { class: 'btn ghost small back', href: '#trips' }, icon('back', 18), h('span', { text: 'Trips' })),
      h('h1', { text: summary?.destination ?? 'Trip' }),
      summary ? h('p', { class: 'secondary', text: summary.dates }) : null),
    h('div', { class: 'page-actions' }, button('Add a plan', { icon: 'add', kind: 'soft', onclick: () => editBooking(null) })));
  placeholder(els.body, 'Getting the trip ready…');
  let trip;
  try {
    [trip] = await Promise.all([api('GET', `/trips/${encodeURIComponent(tripKey)}`), askSharing()]);
    await seal.openCards(trip, () => {});  // a Sealed workspace's bookings, on an approved browser
  } catch (e) {
    if (e instanceof SignedOut || key !== tripKey) return;
    if (/gone|404/.test(e.message)) { location.hash = '#trips'; return; }  // its dates changed: the key did too
    placeholder(els.body, `Couldn't load the trip: ${e.message}`, 'bad');
    return;
  }
  if (key !== tripKey) return;
  els.head.querySelector('h1').textContent = trip.destination;
  const share = shareTripButton({ key: tripKey, seen: trip.seen, shareable: trip.shareable }, refresh);
  if (share) els.head.querySelector('.page-actions').prepend(share);
  const sub = els.head.querySelector('.title-block p') ?? els.head.querySelector('.title-block').appendChild(h('p', { class: 'secondary' }));
  sub.textContent = [trip.dates, trip.nights ? `${trip.nights} night${trip.nights === 1 ? '' : 's'}` : '', trip.leaveBy ? `leave by ${trip.leaveBy}` : '', trip.seen ?? ''].filter(Boolean).join(' · ');

  const parts = [];
  if (trip.notes.length) {
    parts.push(h('div', { class: 'notes' }, trip.notes.map(n => h('p', { class: `note ${n.kind}` }, icon(NOTE_ICONS[n.kind] ?? 'info', 16), h('span', { text: n.text })))));
  }
  // Each Sealed workspace's side of the trip: its cleaned line, and its full notes opened on this browser if it's approved.
  for (const w of trip.workspaceNotes ?? []) {
    parts.push(h('div', { class: 'notes' },
      w.line ? h('p', { class: 'note info' }, icon('info', 16), h('span', { text: `${workspaceName(w.workspace)}: ${w.line}` })) : null,
      w.card ? cardsNode([{ kind: 'sealed', data: { id: w.card, ref: w.card } }]) : null));
  }
  if (trip.weather.length) {
    parts.push(h('div', { class: 'weather-strip' }, trip.weather.map(w => h('div', { class: 'weather-day' },
      h('span', { class: 'hint', text: w.day }),
      h('strong', { text: `${w.high}°` }),
      h('span', { class: 'hint', text: `${w.low}°` }),
      h('span', { class: 'secondary small', text: w.typical ? `${w.condition} (typical)` : w.condition })))));
  }
  for (const d of trip.schedule) {
    parts.push(h('h2', { class: 'section-title', text: d.date }));
    parts.push(h('div', { class: 'list' }, d.items.map(item => h('article', { class: `item${item.flagged ? ' flagged' : ''}` },
      item.leg ? h('p', { class: 'leg hint' }, icon(item.leg.walk ? 'walk' : 'car', 14), ` ${item.leg.minutes} min ${item.leg.walk ? 'walk' : 'drive'} from ${item.leg.from}`) : null,
      h('div', { class: 'item-row' },
        h('span', { class: 'time', text: item.time || '' }),
        h('span', { class: 'kind-icon' }, kindIcon(item.kind)),
        h('button', { class: 'item-main', type: 'button', disabled: !!item.sealed, onclick: () => editBooking(bookingKey(item)) },
          h('span', { class: 'item-title', text: item.title }),
          item.sub || about(item) ? h('span', { class: 'item-sub', text: [about(item), item.sub].filter(Boolean).join(' · ') }) : null),
        item.sealed ? null : button('Edit', { icon: 'edit', iconOnly: true, kind: 'ghost', onclick: () => editBooking(bookingKey(item)) }))))));
  }
  // Open-dated tickets and passes aren't on a day.
  const anyDay = summary?.bookings.filter(b => b.start === 'Any day') ?? [];
  if (anyDay.length) {
    parts.push(h('h2', { class: 'section-title', text: 'Any day' }));
    parts.push(h('div', { class: 'list' }, anyDay.map(bookingRow)));
  }
  els.body.replaceChildren(...parts);
}

async function refresh() {
  list = null;
  if (key) {
    try { list = await api('GET', '/trips'); } catch { /* the trip page says what's wrong */ }
    if (list && !list.trips.some(t => t.key === key)) { location.hash = '#trips'; return; }
    showTrip(key);
  } else showList();
}

// ---- the booking editor ------------------------------------------------------------------------------------

/** Times as the editor holds them: "2026-12-01T10:00" (a time), "2026-12-01" (a day), "" (no date). */
function timeControl(value, { allowNone }) {
  const mode = h('select', { attrs: { 'aria-label': 'Kind of time' } },
    h('option', { value: 'time', text: 'Date and time' }), h('option', { value: 'day', text: 'Day only' }),
    h('option', { value: 'none', text: allowNone === 'start' ? 'No date (open ticket)' : 'None' }));
  const at = h('input', { type: 'datetime-local' });
  const date = h('input', { type: 'date' });
  mode.value = !value ? 'none' : value.length > 10 ? 'time' : 'day';
  at.value = value.length > 10 ? value : value ? `${value}T12:00` : '';
  date.value = value ? value.slice(0, 10) : '';
  const sync = () => { at.hidden = mode.value !== 'time'; date.hidden = mode.value !== 'day'; };
  mode.addEventListener('change', () => {
    if (mode.value === 'day' && at.value) date.value = at.value.slice(0, 10);
    if (mode.value === 'time' && date.value && !at.value) at.value = `${date.value}T12:00`;
    sync();
  });
  sync();
  return {
    node: h('div', { class: 'time-control' }, mode, at, date),
    get value() { return mode.value === 'time' ? at.value : mode.value === 'day' ? date.value : ''; },
    focus: () => mode.focus(),
  };
}

async function editBooking(id) {
  let b = { kind: 'restaurant', status: 'confirmed', title: '', provider: '', confirmation: '', start: '', end: '', fromPlace: '', toPlace: '', address: '', details: '', source: 'manual', yours: [] };
  if (id !== null) {
    try { b = await api('GET', `/bookings/${encodeURIComponent(id)}/edit`); } catch (e) { if (!(e instanceof SignedOut)) toast(`Couldn't open it: ${e.message}`); return; }
  }
  const adding = id === null;
  const yours = f => !adding && b.source !== 'manual' && b.yours.includes(f);
  const kind = h('select', {}, Object.entries(KINDS).map(([k, label]) => h('option', { value: k, text: label })));
  kind.value = KINDS[b.kind] ? b.kind : 'other';
  const title = h('input', { value: b.title, maxLength: 160, required: true, placeholder: 'Dinner at Boathouse Grill' });
  const provider = h('input', { value: b.provider, maxLength: 160, placeholder: 'Airline, hotel, venue…' });
  const status = h('select', {}, h('option', { value: 'confirmed', text: 'Booked' }), h('option', { value: 'cancelled', text: 'Cancelled' }));
  status.value = b.status === 'cancelled' ? 'cancelled' : 'confirmed';
  const start = timeControl(b.start, { allowNone: 'start' });
  const end = timeControl(b.end ?? '', { allowNone: 'end' });
  const from = h('input', { value: b.fromPlace, maxLength: 160 });
  const to = h('input', { value: b.toPlace, maxLength: 160 });
  const address = h('input', { value: b.address, maxLength: 300 });
  const confirmation = h('input', { value: b.confirmation, maxLength: 80 });
  const details = autogrow(h('textarea', { rows: 3, value: b.details, maxLength: 2000 }));
  const route = [field('From', from, { yours: yours('fromPlace') }), field('To', to, { yours: yours('toPlace') })];
  const showRoute = () => route.forEach(r => { r.hidden = !['flight', 'train', 'bus', 'car'].includes(kind.value); });
  kind.addEventListener('change', showRoute);
  showRoute();

  const readOnly = b.mayChange === false;
  const body = [
    b.whose ? h('p', { class: 'hint', text: readOnly ? `${b.whose} shares this with you. Only they can change it.` : `${b.whose} shares this with you, and lets you change it: the change is made on their trips too.` })
      : !adding ? h('p', { class: 'hint' }, SOURCES[b.source] ?? `From ${b.source}`,
      b.source !== 'manual' ? '. What you change here stays as you set it, even when Delta reads it again.' : '.',
      b.id == null && b.key ? ` It's in ${workspaceName(b.key.split(':')[0])}: the change goes there.` : '') : null,
    h('div', { class: 'grid' },
      field('What', kind, { yours: yours('kind') }),
      field('Status', status, { yours: yours('status') }),
      field('Name', title, { wide: true, yours: yours('title') }),
      field('With', provider, { yours: yours('provider') }),
      field('Confirmation', confirmation, { yours: yours('confirmation') }),
      field('Starts', start.node, { wide: true, yours: yours('start'), hint: "Local time where it happens, as booked." }),
      field('Ends', end.node, { wide: true, yours: yours('end') }),
      ...route,
      field('Address', address, { wide: true, yours: yours('address') }),
      field('Notes', details, { wide: true, yours: yours('details') })),
  ];

  const save = async () => {
    if (!title.value.trim()) { title.focus(); toast('It needs a name.'); return false; }
    const edit = {
      kind: kind.value, status: status.value, title: title.value.trim(), provider: provider.value.trim(), confirmation: confirmation.value.trim(),
      start: start.value, end: end.value, fromPlace: from.value.trim(), toPlace: to.value.trim(), address: address.value.trim(), details: details.value.trim(),
    };
    if (edit.end && edit.start && edit.end < edit.start) { toast("It can't end before it starts."); return false; }
    const ok = await attempt("Couldn't save", () => adding ? api('POST', '/bookings', edit) : api('PUT', `/bookings/${encodeURIComponent(id)}`, edit));
    if (!ok) return false;
    toast(adding ? 'Added.' : b.whose ? 'Saved. It can take a minute to show here.' : 'Saved.');
    refresh();
  };
  const remove = async () => {
    const question = b.whose ? `“${b.title}” comes off ${b.whose}’s trips, not only yours.` : b.source === 'manual' ? `"${b.title}" is deleted.` : `"${b.title}" comes off your trips, and stays off when Delta reads its ${b.source === 'email' ? 'email' : b.source} again.`;
    if (!await confirmDialog('Remove this?', question, { ok: 'Remove', danger: true })) return false;
    const before = b.status;
    if (!await attempt("Couldn't remove it", () => api('DELETE', `/bookings/${encodeURIComponent(id)}`))) return false;
    refresh();
    if (b.whose) toast('Removed. It can take a minute to go from here.');
    else if (b.source !== 'manual') {
      toast('Removed.', { action: 'Undo', onAction: async () => { if (await attempt("Couldn't undo", () => api('PUT', `/bookings/${encodeURIComponent(id)}`, { status: before === 'removed' ? 'confirmed' : before }))) refresh(); } });
    } else toast('Deleted.');
  };

  const hidden = adding || b.whose ? null : await hideState(b.gid);
  if (readOnly) body.at(-1).querySelectorAll('input, select, textarea').forEach(x => { x.disabled = true; });
  if (hidden?.text) body.unshift(h('p', { class: 'hint', text: `${hidden.text}.` }));
  dialog({
    title: adding ? 'Add a plan' : readOnly ? b.title : 'Change booking',
    wide: true,
    body,
    left: adding || readOnly ? [] : [{ label: 'Remove', icon: 'delete', kind: 'ghost danger-text', onclick: remove },
      ...(!b.whose && b.key?.split(':').length === 3 ? [{ label: 'History', icon: 'history', kind: 'ghost', onclick: () => {
        openHistory({ kind: 'booking', item: b.key.split(':')[2], name: b.title, place: b.key.split(':')[0], onchange: refresh });
      } }] : []),
      ...(hidden && (!hidden.text || hidden.mine) ? [{ label: hideLabel(hidden), icon: 'close', kind: 'ghost', onclick: () => { hideItem(hidden, { gid: b.gid, name: b.title }, refresh); } }] : [])],
    actions: readOnly ? [{ label: 'Close', kind: 'ghost', onclick: close => close() }] : [{ label: 'Cancel', kind: 'ghost', onclick: close => close() }, { label: adding ? 'Add' : 'Save', kind: 'primary', onclick: save }],
  });
}
