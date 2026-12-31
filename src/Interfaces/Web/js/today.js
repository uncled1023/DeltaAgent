// Today: the home page, as on the phone app's Today screen, from the same GET /api/today. The date and greeting with
// Delta's read of the day, anything broken, the weather and the next hours, what's up next (and the next two weeks), what
// you owe / wait on / have to answer, who needs you, what Delta noticed (each can be rated, dismissed or corrected), the
// next trip, packages that matter today, plans coming up, and "when you talk to" reminders. Rows open where they came
// from: a Delta page, the email in Gmail, the day in Google Calendar.
import { api, askSharing, whereIs, sharedWith, h, icon, button, toast, attempt, calendarDay, when, today as dayHere, dialog, correctInsight, talkAbout, reactToInsight, placeholder, SignedOut } from './ui.js';
import { summary as packageCard } from './packages.js';
import { waitingEverywhere, approve, kindIcon as actionIcon, placeName } from './actions.js';
import { presenceChip } from './presence.js';
import { hideState, hideItem } from './hide.js';
import * as seal from './seal.js';
import { cardsNode } from './chat.js';

let els, app, loaded = 0, visible = false, asking = 0, goes = 0, drawn = '', moved = 0;

export function mount(section, shared) {
  app = shared;
  els = {
    presence: presenceChip('in-today'), waiting: h('div', { hidden: true }),
    head: h('header', { class: 'page-head today-head' }), body: h('div', { class: 'today' }) };
  section.append(els.head, els.body);
  document.addEventListener('visibilitychange', () => { if (visible && !document.hidden) { loadIfStale(); loadWaiting(); } });
}

export function show() {
  visible = true;
  loadIfStale();
  loadWaiting();  // always: it's decided on Actions, and on the phone
}

export function hide() {
  visible = false;
  clearTimeout(goes);
}

export function signedOut() {
  loaded = 0;
  asking++;
  hide();  // nothing asks again behind the sign-in form
  drawn = '';
  els?.waiting.replaceChildren();
}

function loadIfStale() {
  if (Date.now() - loaded > 2 * 60 * 1000) load();
}

async function load() {
  if (!loaded) {
    renderHead(null);
    placeholder(els.body, 'Loading…');
  }
  try {
    const [t] = await Promise.all([api('GET', '/today'), askSharing()]);
    loaded = Date.now();
    render(t);
    seal.openCards(t, () => render(t));  // a Sealed workspace's events and loops, on an approved browser
  } catch (e) {
    if (e instanceof SignedOut) return;
    if (!loaded) placeholder(els.body, `Couldn't load: ${e.message}`, 'bad');
    else toast(`Couldn't refresh: ${e.message}`);
  }
}

// ---- waiting for you ---------------------------------------------------------------------------------------

/** What Delta has ready to do, everywhere, by itself: a workspace that takes a while doesn't hold the page up. */
async function loadWaiting() {
  const mine = ++asking;
  clearTimeout(goes);
  let found;
  try {
    found = await waitingEverywhere();
  } catch {
    return;  // Today itself says so when Delta can't be reached
  }
  if (mine !== asking) return;
  const { list, lost } = found;
  // The same as before stays as it is, and one that changed can't take a tap meant for what was there.
  const now = JSON.stringify([dayHere(), list, lost]);
  if (now !== drawn) {
    [moved, drawn] = [Date.now(), now];
    els.waiting.hidden = !list.length && !lost.length;
    els.waiting.replaceChildren(...(els.waiting.hidden ? [] : [card('Waiting for you', [...list.slice(0, WAITING).map(waitingRow),
      ...(lost.length ? [h('p', { class: 'hint tone-warn', text: `${lost.join(', ')} didn’t answer, so anything waiting there isn’t shown.` })] : [])],
    h('a', { class: 'btn ghost small', href: '#actions', text: list.length > WAITING ? `See all ${list.length}` : 'Actions' }))]));
  }
  // A message counting down is gone within ten seconds of its end.
  const next = list.find(a => a.status === 'pendingSend');
  if (next && visible) goes = setTimeout(loadWaiting, Math.max(5000, new Date(next.executeAt) - Date.now() + 10000));
}

const WAITING = 4, GOALS = 5;  // the rest are on their pages

/** Something to approve here. A message is read before it's sent, so that opens Actions, where all of it is. */
function waitingRow(a) {
  const going = a.status === 'pendingSend';
  // What it would do is always said: the title can be as short as "Add calendar block".
  const what = a.summary !== a.title ? a.summary : '', why = a.resultNote || (a.because !== what && a.because !== a.title ? a.because : '');
  const act = going || a.message
    ? h('a', { class: `btn small ${going ? 'ghost' : 'soft'}`, href: '#actions', text: going ? 'Look' : 'Read it', attrs: { 'aria-label': `${going ? 'Look at' : 'Read'} ${a.title}` } })
    : button('Do it', { icon: 'check', kind: 'soft small', onclick: async () => {
      if (Date.now() - moved < 600) return;
      let result;
      const ok = await attempt("Couldn't do it", async () => { result = await approve(a); });
      if (ok) toast(result?.message || 'Done.');
      await loadWaiting();
      app.refreshBadge();
    } });
  return h('div', { class: 'today-row' }, badge(actionIcon(a.kind), going ? 'amber' : 'blue'),
    h('span', { class: 'today-row-text' }, h('span', { class: 'item-title normal', text: a.title }),
      what ? h('span', { class: 'item-sub wrap', text: what }) : null,
      why ? h('span', { class: `item-sub wrap${a.resultNote ? ' tone-warn' : ''}`, text: why }) : null,
      h('span', { class: 'hint', text: `${placeName(a.place)}${going ? ` · goes by itself ${when(a.executeAt)}` : a.expires ? ` · goes away ${when(a.expires)}` : ''}` })),
    act);
}

// ---- goals this week ---------------------------------------------------------------------------------------

function goalRow(m) {
  const now = dayHere(), late = m.due < now;
  const says = late ? `was due ${calendarDay(m.due)}` : m.due === now ? 'today' : m.due === dayHere(1) ? 'tomorrow' : `by ${calendarDay(m.due)}`;
  return linked(`delta://goals/${m.goalId}`, 'today-row', badge('flag', late ? 'amber' : 'green'), rowText(m.title, `${m.goal} · ${says}`),
    late ? tonedChip('Overdue', 'danger') : null);
}

// ---- links: where a row goes, on the web ------------------------------------------------------------------

/**
 * Delta's links are made for the phone: a Delta screen (delta://trips, delta://package/12), Gmail and web pages, the
 * Android calendar at a time (content://com.android.calendar/time/<ms>), a conversation or an app. Here a Delta screen is
 * its page, the calendar is that day in Google Calendar, and what only the phone can open (texts, apps) has no link.
 */
/** The page or address a link opens (another workspace's note, delta://notes/<id>/<workspace>, opens in it). */
export function webLink(link) {
  if (!link) return null;
  if (link.startsWith('delta://')) {
    const target = link.slice('delta://'.length);
    return target.startsWith('package/') ? `#packages/${target.slice('package/'.length)}` : `#${target}`;
  }
  if (/^https?:\/\//i.test(link)) return link;
  const calendar = /^content:\/\/com\.android\.calendar\/time\/(\d+)/.exec(link);
  if (calendar) {
    const d = new Date(Number(calendar[1]));
    return `https://calendar.google.com/calendar/r/day/${d.getFullYear()}/${d.getMonth() + 1}/${d.getDate()}`;
  }
  return null;
}

/** The link if the web can open it, else where to go instead (a text conversation opens Loops here). */
const or = (link, fallback) => (webLink(link) ? link : fallback);

/** A row that opens its link (a Delta page here, anything else in a new tab), or a plain row without one. */
function linked(link, cls, ...children) {
  const href = webLink(link);
  if (!href) return h('div', { class: cls }, ...children);
  const outside = !href.startsWith('#');
  return h('a', { class: `${cls} linked`, href, ...(outside ? { target: '_blank', rel: 'noopener noreferrer' } : {}) }, ...children);
}

// ---- the page --------------------------------------------------------------------------------------------

function renderHead(t) {
  const now = new Date();
  els.head.replaceChildren(
    h('div', { class: 'title-block' },
      h('span', { class: 'secondary', text: t?.date ?? now.toLocaleDateString(undefined, { weekday: 'long', month: 'long', day: 'numeric' }) }),
      h('h1', { class: 'today-greeting', text: t ? `${t.greeting}, ${t.name}` : 'Hello' }), els.presence),
    h('div', { class: 'page-actions' }, button('Refresh', { icon: 'refresh', kind: 'ghost', iconOnly: true, onclick: () => { load(); loadWaiting(); } })));
}

function render(t) {
  renderHead(t);
  const top = [];
  // Delta's read of the day (the morning brief, or the evening wrap-up once it's out), and what in it no card shows.
  if (t.brief?.blurb) {
    top.push(h('div', { class: 'today-brief' },
      h('p', { class: 'today-blurb', text: t.brief.blurb }),
      ...(t.brief.items ?? []).map(briefRow),
      // Each Sealed workspace's own part, opened on this browser if it's approved.
      t.brief.parts?.length ? cardsNode(t.brief.parts.map(ref => ({ kind: 'sealed', data: { id: ref, ref } }))) : null,
      t.brief.kind === 'evening' ? h('a', { class: 'btn ghost small', href: '#review', text: 'Review: done, later or not a thing' }) : null));
  }
  for (const a of t.alerts ?? []) {
    // An alert with a target (a settings section, or a workspace's connectors) is fixed there; others just inform.
    const target = a.target === 'workspace' ? `delta://settings/workspace/${encodeURIComponent(a.workspace)}` : a.target ? 'delta://settings/delta' : null;
    top.push(linked(target, 'today-alert',
      icon('warning', 22),
      h('span', { class: 'today-alert-text' }, h('span', { class: 'item-title', text: a.title }),
        a.note || a.target ? h('span', { class: 'item-sub wrap', text: a.note ?? (a.target === 'workspace' ? 'Fix it in its connectors' : 'Fix it in Settings') }) : null)));
  }

  const main = [];
  if (t.weather) main.push(weatherCard(t.weather));
  if (t.counts) main.push(metrics(t.counts));
  if (t.wellness) {
    main.push(card('Wellness', [linked('delta://wellness', 'today-row', badge('heart', t.wellness.low ? 'amber' : 'green'),
      rowText(t.wellness.low ? 'Low recovery today' : 'How you recovered', t.wellness.note))]));
  }
  main.push(els.waiting, upNext(t.events ?? []));
  if (t.needsYou?.length) main.push(card('Needs you', t.needsYou.map(needRow)));
  if (t.noticed?.length) main.push(card('Delta noticed', t.noticed.map(noticedRow)));

  if (t.goals?.length) {
    main.push(card('Goals this week', t.goals.slice(0, GOALS).map(goalRow),
      h('a', { class: 'btn ghost small', href: '#goals', text: t.goals.length > GOALS ? `See all ${t.goals.length}` : 'Goals' })));
  }

  const side = [];
  if (t.trip) side.push(tripCard(t.trip));
  if (t.packages?.length) side.push(packagesCard(t.packages));
  if (t.plans?.length) {
    side.push(card('Coming up', t.plans.map(p => linked(or(p.link, 'delta://trips'), 'today-row',
      badge(kindIcon(p.kind), 'purple'), rowText(p.title, p.when)))));
  }
  if (t.talkTo?.length) {
    side.push(card('When you talk to', t.talkTo.map(r => linked(or(r.link, 'delta://loops'), 'today-row',
      avatar(r.person), rowText(r.person, r.what)))));
  }

  els.body.replaceChildren(  // (not null for nothing: replaceChildren would show it as the word "null")
    ...(top.length ? [h('div', { class: 'today-top' }, ...top)] : []),
    h('div', { class: 'today-grid' }, h('div', { class: 'today-col' }, ...main), side.length ? h('div', { class: 'today-col' }, ...side) : null));
}

// ---- building blocks -------------------------------------------------------------------------------------

const card = (title, rows, extra) => h('section', { class: 'card today-card' },
  h('div', { class: 'today-card-head' }, h('h2', { text: title }), extra ?? null), ...rows);

const badge = (name, tone, size = 20) => h('span', { class: `today-badge t-${tone}` }, icon(name, size));

const rowText = (title, sub) => h('span', { class: 'today-row-text' },
  h('span', { class: 'item-title normal', text: title }), sub ? h('span', { class: 'item-sub wrap', text: sub }) : null);

const tonedChip = (text, tone) => h('span', { class: `chip today-chip t-${tone}`, text });

/** A person's initials on a colour of their own (the same name, the same colour). */
function avatar(name = '?') {
  const words = name.trim().split(/\s+/).filter(Boolean);
  const initials = (words.length > 1 ? words[0][0] + words.at(-1)[0] : (words[0] ?? '?')[0]).toUpperCase();
  const tones = ['blue', 'teal', 'purple', 'pink', 'green', 'amber'];
  const hash = [...name].reduce((n, c) => (n * 31 + c.charCodeAt(0)) >>> 0, 7);
  return h('span', { class: `today-avatar t-${tones[hash % tones.length]}`, text: initials, attrs: { 'aria-hidden': 'true' } });
}

// ---- weather ---------------------------------------------------------------------------------------------

export function weatherIcon(condition, isDay) {
  const day = isDay ?? (new Date().getHours() >= 6 && new Date().getHours() < 17);
  switch (condition) {
    case 'sunny': return 'sunny';
    case 'clear-night': return 'night';
    case 'partlycloudy': return day ? 'partly' : 'partlynight';
    case 'rainy': case 'pouring': return 'rain';
    case 'snowy': case 'snowy-rainy': case 'hail': return 'snow';
    case 'lightning': case 'lightning-rainy': return 'storm';
    case 'fog': return 'fog';
    case 'windy': case 'windy-variant': return 'wind';
    default: return 'cloud';
  }
}

function weatherCard(w) {
  return h('section', { class: 'today-weather t-blue' },
    w.place ? h('span', { class: 'today-place' }, icon('place', 16), h('span', { text: w.place })) : null,
    h('div', { class: 'today-weather-top' },
      h('div', {},
        h('div', { class: 'today-temp', text: `${w.temperature}°` }),
        h('div', { class: 'today-condition', text: w.text ?? '' }),
        w.high != null ? h('div', { class: 'secondary', text: `High ${w.high}° · Low ${w.low}°` }) : null),
      icon(weatherIcon(w.condition, w.isDay), 64)),
    w.hourly?.length ? h('div', { class: 'today-hours' }, ...w.hourly.map(x => h('div', { class: 'today-hour' },
      h('span', { class: 'hint', text: x.time }), icon(weatherIcon(x.condition, x.isDay), 22), h('span', { text: `${x.temperature}°` })))) : null);
}

// ---- up next and the next two weeks ----------------------------------------------------------------------

function eventRow(e, day) {
  const sub = [e.seen || (e.workspace ? whereIs(e.workspace, 'calendars', e.hidden) : ''), e.end ? `until ${e.end}` : '', e.location ?? ''].filter(Boolean).join(' · ');
  return linked(e.link, 'today-event',
    h('span', { class: 'today-event-time' }, h('span', { class: 'item-title', text: e.time }), day ? h('span', { class: 'hint', text: day }) : null),
    h('span', { class: 'today-event-bar' }),
    h('span', { class: 'today-row-text' },
      h('span', { class: 'item-title normal', text: e.title }),
      sub ? h('span', { class: 'item-sub wrap', text: sub }) : null,
      e.relative ? tonedChip(e.relative, 'accent') : null));
}

function upNext(events) {
  const all = h('button', { class: 'btn ghost small', type: 'button', text: 'See all', onclick: openSchedule });
  return card('Up next', events.length ? events.map(e => eventRow(e, e.day))
    : [h('p', { class: 'secondary', text: 'Nothing on the calendar today or tomorrow.' })], all);
}

/** An event others at home see: with a button to hide it from them, or show it again. A booking has it in its editor (Trips). */
function hideable(e, row) {
  if (!e.gid || !e.seen && !sharedWith(e.workspace, 'calendars').length) return row;
  return h('div', { class: 'today-hideable' }, row, button(`Who sees ${e.title}`, { icon: 'person', iconOnly: true, kind: 'ghost', onclick: async () => {
    const state = await hideState(e.gid);
    if (!state) toast('You can’t hide this one.');
    else if (state.text && !state.mine) toast(`${state.text}.`);
    else hideItem(state, { gid: e.gid, name: e.title }, () => {});
  } }));
}

/** Everything over the next two weeks, from every source (the app's Schedule page). */
async function openSchedule() {
  const body = h('div', { class: 'today-schedule' }, h('p', { class: 'secondary', text: 'Loading…' }));
  const open = dialog({ title: 'Next two weeks', body: [body], wide: true });
  try {
    const [s] = await Promise.all([api('GET', '/schedule?days=14&items=200'), askSharing()]);
    const days = (s.days ?? []).filter(d => d.items?.length);
    const draw = () => body.replaceChildren(...(days.length ? days.map(d => h('div', { class: 'today-schedule-day' },
      h('h3', { class: 'section-title', text: d.label }),
      ...d.items.map(e => eventRow(e)).map((row, i) => { if (d.items[i].past) row.classList.add('past'); return hideable(d.items[i], row); })))
      : [h('p', { class: 'secondary', text: 'Nothing planned for the next two weeks.' })]));
    draw();
    seal.openCards(days, draw);
  } catch (e) {
    if (!(e instanceof SignedOut)) body.replaceChildren(h('p', { class: 'empty bad', text: `Couldn't load: ${e.message}` }));
  }
  await open;
}

// ---- what needs you ----------------------------------------------------------------------------------------

function metrics(c) {
  const tile = (n, label, tone) => h('a', { class: `today-metric t-${tone}`, href: '#loops' },
    h('span', { class: 'today-metric-value', text: String(n ?? 0) }), h('span', { class: 'secondary', text: label }));
  return h('div', { class: 'today-metrics' }, tile(c.owe, 'You owe', 'amber'), tile(c.waiting, 'Waiting on', 'purple'), tile(c.replies, 'To reply', 'teal'));
}

function needRow(i) {
  const parts = [i.person ? avatar(i.person) : badge('check', 'amber'), rowText(i.title, i.note), i.urgent ? tonedChip('Overdue', 'danger') : null];
  if (i.id == null && i.gid == null) return linked(or(i.link, 'delta://loops'), 'today-row', ...parts);
  const row = h('button', { class: 'today-row', type: 'button', onclick: () => openNeed(i, row) }, ...parts);
  return row;
}

/**
 * Something that needs you (a loop, or an email waiting on a reply, through its loop): open where it came from, or settle it
 * here as on Loops. Done or won't do on an email's loop settles the email too, so it leaves Needs you and To reply.
 */
function openNeed(i, row) {
  const email = i.kind === 'email';
  const href = webLink(i.link);
  let closeIt;
  const settle = (status, done) => async () => {
    closeIt();
    if (await attempt("Couldn't update it", () => (i.gid ? api('POST', `/items/${encodeURIComponent(i.gid)}/status`, { status }) : api('POST', `/loops/${i.id}`, { status })))) { row.remove(); toast(done); }
  };
  const choice = (name, title, sub, onclick) => h('button', { class: 'reason', type: 'button', onclick },
    icon(name, 22), h('span', { class: 'reason-text' }, h('span', { class: 'item-title', text: title }), h('span', { class: 'hint', text: sub })));
  const choices = h('div', { class: 'reasons' },
    href ? h('a', { class: 'reason', href, ...(href.startsWith('#') ? {} : { target: '_blank', rel: 'noopener noreferrer' }), onclick: () => closeIt() },
      icon('open', 22), h('span', { class: 'reason-text' }, h('span', { class: 'item-title', text: email ? 'Open the email' : 'Open' }), h('span', { class: 'hint', text: 'Where it came from' }))) : null,
    choice('check', email ? 'Replied' : 'Done', email ? "I've answered it" : "I've handled it", settle('done', 'Marked done.')),
    choice('block', email ? 'No reply needed' : "Won't do", email ? "It doesn't need an answer from me" : 'Not doing this one',
      settle('wontDo', email ? "Won't ask about it again." : "Marked won't do.")));
  dialog({ title: i.title, body: [i.note ? h('p', { class: 'secondary', text: i.note }) : null, choices], closer: close => { closeIt = close; } });
}

// ---- what Delta noticed ------------------------------------------------------------------------------------

function noticedStyle(kind) {
  switch (kind) {
    case 'scheduleConflict': case 'awayConflict': return ['eventbusy', 'amber'];
    case 'tripLodging': case 'deliveryAway': case 'travel': return ['luggage', 'teal'];
    case 'birthday': return ['cake', 'pink'];
    case 'people': case 'theirNeed': case 'theirClash': return ['people', 'pink'];
    case 'unansweredText': return ['sms', 'blue'];
    case 'money': case 'finance': case 'budget': case 'cashPlan': return ['money', 'green'];
    case 'homeBattery': case 'homeSafety': case 'homeOpen': case 'homeAwayLights': return ['home', 'purple'];
    default: return ['lightbulb', 'gray'];
  }
}

function noticedRow(i) {
  const [name, tone] = noticedStyle(i.kind);
  const row = h('button', { class: 'today-row', type: 'button', onclick: () => openNoticed(i, row) },
    badge(name, tone), rowText(i.title, [i.workspace ? whereIs(i.workspace, i.area) : '', i.detail].filter(Boolean).join(' · ')),
    i.when ? tonedChip(i.when, i.severity === 'urgent' ? 'danger' : tone) : null);
  return row;
}

/** One noticed thing: open where it came from, or say what it was worth (Delta weighs each kind by these answers). */
function openNoticed(i, row) {
  const href = webLink(i.link);
  const react = (action, done) => async close => {
    close();
    if (await attempt("Couldn't save that", () => reactToInsight(i, action))) {
      if (!['useful', 'notUseful'].includes(action)) row.remove();  // done, dismissed or muted: it goes
      toast(done);
    }
  };
  const choice = (name, title, sub, onclick) => h('button', { class: 'reason', type: 'button', onclick },
    icon(name, 22), h('span', { class: 'reason-text' }, h('span', { class: 'item-title', text: title }), h('span', { class: 'hint', text: sub })));
  let closeIt;
  const choices = h('div', { class: 'reasons' },
    href ? h('a', { class: 'reason', href, ...(href.startsWith('#') ? {} : { target: '_blank', rel: 'noopener noreferrer' }), onclick: () => closeIt() },
      icon('open', 22), h('span', { class: 'reason-text' }, h('span', { class: 'item-title', text: 'Open' }), h('span', { class: 'hint', text: 'Where it came from' }))) : null,
    choice('check', 'Done', "I've handled it", () => react('done', 'Marked done.')(closeIt)),
    choice('star', 'Useful', 'More like this', () => react('useful', 'Thanks. Delta will keep these coming.')(closeIt)),
    choice('block', 'Not useful', 'Fewer like this', () => react('notUseful', 'Got it. Fewer like this.')(closeIt)),
    choice('close', 'Dismiss', 'Hide it until something changes', () => react('dismiss', 'Dismissed.')(closeIt)),
    i.correctable ? choice('edit', 'Correct…', 'Tell it what it got wrong or should know', () => { closeIt(); correctInsight(i); }) : null,
    i.id != null || i.gid ? choice('chat', 'Talk to Delta about it', "Say what's wrong, what it should know, or what to do", async () => { closeIt(); if (await talkAbout(i)) load(); }) : null,
    choice('delete', "Don't tell me again", 'About this one, ever', () => react('mute', 'Delta won’t mention it again.')(closeIt)));
  dialog({ title: i.title, body: [i.detail ? h('p', { class: 'secondary', text: i.detail }) : null,
    // A Sealed workspace's side of it, opened on this browser if it's approved.
    i.card ? cardsNode([{ kind: 'sealed', data: { id: i.card, ref: i.card } }]) : null, choices], closer: close => { closeIt = close; } });
}

// ---- trips, packages ---------------------------------------------------------------------------------------

export function kindIcon(kind) {
  switch (kind) {
    case 'flight': return 'flight';
    case 'hotel': return 'hotel';
    case 'car': return 'car';
    case 'train': case 'bus': return 'train';
    case 'restaurant': return 'restaurant';
    case 'event': return 'ticket';
    case 'appointment': case 'calendar': return 'event';
    case 'meeting': return 'people';
    case 'errand': return 'snooze';
    default: return 'place';
  }
}

function tripCard(trip) {
  const m = /^In (\d+) days$/.exec(trip.when ?? '');
  return h('a', { class: 'card today-trip', href: '#trips' },
    h('div', { class: 'today-trip-top' },
      h('span', { class: `today-countdown${m ? '' : ' words'}` }, h('span', { class: 'today-countdown-n', text: m ? m[1] : trip.when }), m ? h('span', { class: 'hint', text: 'days' }) : null),
      h('span', { class: 'today-row-text' },
        h('span', { class: 'today-kicker', text: 'Next trip' }),
        h('span', { class: 'today-trip-title', text: (trip.title ?? '').replace(/^Trip to /, '') }),
        h('span', { class: 'secondary', text: trip.dates }))),
    trip.highlights?.length ? h('div', { class: 'trip-kinds' }, ...trip.highlights.map(x => h('span', { class: 'chip' }, icon(kindIcon(x.kind), 14), x.title))) : null);
}

function packagesCard(packages) {
  const waiting = packages.filter(p => p.waiting).length;
  return card('Packages', [h('div', { class: 'today-packages' }, ...packages.map(packageCard))],
    h('a', { class: 'btn ghost small', href: '#packages', text: waiting ? `${waiting} at the post office` : 'See all' }));
}

// ---- the brief ---------------------------------------------------------------------------------------------

function briefStyle(category) {
  switch (category) {
    case 'schedule': return ['event', 'blue'];
    case 'owe': return ['check', 'amber'];
    case 'waiting': return ['hourglass', 'purple'];
    case 'reply': return ['mail', 'teal'];
    case 'shopping': return ['shopping', 'green'];
    case 'birthday': return ['cake', 'pink'];
    case 'travel': return ['luggage', 'teal'];
    case 'weather': return ['partly', 'blue'];
    default: return ['lightbulb', 'gray'];
  }
}

function briefRow(item) {
  const [name, tone] = briefStyle(item.category ?? 'note');
  return linked(item.link, 'today-row', badge(name, tone, 18),
    h('span', { class: 'today-row-text' }, h('span', { class: 'item-title', text: item.title }), item.detail ? h('span', { class: 'item-sub wrap', text: item.detail }) : null),
    item.when ? tonedChip(item.when, tone) : null);
}
