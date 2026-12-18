// The evening review (#review), as in the app: the evening's line, then what's worth a look (things you owe that are
// overdue, due soon or new today, people who missed a day they promised, what Delta noticed), each with Done, Later… (pick
// the day and time Delta brings it back) and Not a thing. A settled row leaves the list. The rows are Delta's (/api/review).
import { api, h, icon, button, toast, attempt, dialog, placeholder, SignedOut } from './ui.js';
import * as seal from './seal.js';

let els;

export function mount(section) {
  els = { head: h('header', { class: 'page-head' }, h('h1', { text: 'Evening review' })), body: h('div', { class: 'review' }) };
  section.append(els.head, els.body);
}

export async function show() {
  placeholder(els.body, 'Loading…');
  let data;
  try {
    data = await api('GET', '/review');
    await seal.openCards(data.items, () => {});  // a Sealed workspace's loops, on an approved browser
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.body, `Couldn't load: ${e.message}`, 'bad');
    return;
  }
  const parts = [];
  if (data.blurb) parts.push(h('p', { class: 'review-blurb', text: data.blurb }));
  if (!data.items.length) parts.push(h('p', { class: 'empty', text: 'Nothing to look over. 🎉' }));
  parts.push(...data.items.map(row));
  els.body.replaceChildren(...parts);
}

const ICONS = { owe: 'check', waiting: 'person', note: 'info' };

function row(item) {
  const card = h('div', { class: 'card review-item' },
    h('div', { class: 'review-text' },
      h('span', { class: 'item-title' }, icon(ICONS[item.category] ?? 'info', 18), h('span', { text: ` ${item.title}` })),
      item.detail ? h('span', { class: 'item-sub clamp', text: item.detail }) : null,
      item.when ? h('span', { class: 'chip', text: item.when }) : null,
      item.link && !item.link.startsWith('delta://') ? h('a', { class: 'hint', href: item.link, target: '_blank', rel: 'noopener', text: 'Open source' }) : null),
    h('div', { class: 'review-actions' }, ...item.actions.slice(0, 3).map(a => button(a.label, {
      kind: a.id === 'done' ? 'primary small' : 'ghost small',
      onclick: async () => {
        const settled = a.opens ? await later(a.subject, item.title) : await attempt('Couldn’t save', () => act(a.subject, a.id));
        if (settled) leave(card);
      },
    }))));
  return card;
}

function leave(card) {
  card.remove();
  if (!els.body.querySelector('.review-item')) els.body.append(h('p', { class: 'empty', text: 'All looked over. 🎉' }));
}

const act = (subject, action, until) => api('POST', '/act', { subject, action, until, via: 'web' });

const pad = n => String(n).padStart(2, '0');
const local = d => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
const at = (days, hour) => { const d = new Date(); d.setDate(d.getDate() + days); d.setHours(hour, 0, 0, 0); return d; };
const say = d => d.toLocaleString(undefined, { weekday: 'short', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });

/** Later…: when Delta should bring it back. Resolves true once it's put off. */
function later(subject, title) {
  const now = new Date();
  const choices = [];
  if (now.getHours() < 17) choices.push(['This evening', at(0, 18)]);
  choices.push(['Tomorrow morning', at(1, 9)], ['Tomorrow evening', at(1, 18)]);
  const toSaturday = (6 - now.getDay() + 7) % 7;
  if (toSaturday >= 2) choices.push(['This weekend', at(toSaturday, 9)]);
  else choices.push(['Monday morning', at((1 - now.getDay() + 7) % 7 || 7, 9)]);
  const custom = h('input', { type: 'datetime-local', value: local(at(1, 9)).replace(' ', 'T'), attrs: { min: local(now).replace(' ', 'T') } });
  const put = async (when, close) => {
    if (!(when > new Date())) { toast('Pick a time later than now.'); return false; }
    if (await attempt('Couldn’t put it off', () => act(subject, 'later', local(when)))) {
      toast(`Back ${say(when)}`);
      close(true);
    }
    return false;
  };
  let closeIt;
  return dialog({
    title: 'Bring it back',
    closer: c => { closeIt = c; },
    body: [
      h('p', { class: 'secondary', text: title }),
      h('div', { class: 'later-choices' }, ...choices.map(([label, when]) => button(`${label} · ${say(when)}`, {
        kind: 'ghost', icon: 'snooze', onclick: () => put(when, closeIt),
      }))),
      h('div', { class: 'later-custom' }, custom),
    ],
    actions: [{ label: 'Bring it back then', kind: 'primary', onclick: close => put(new Date(custom.value), close) }],
  }).then(v => v === true);
}
