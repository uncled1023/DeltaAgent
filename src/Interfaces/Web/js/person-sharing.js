// People in the user's own contacts shared at home, one by one and person by person (docs/architecture/household.md, "Sharing
// people"). Delta keeps the choice and sends the house a copy that follows the contacts.
import { api, h, attempt, button, dialog, field, toast } from './ui.js';

const LEVELS = { birthday: 'Their birthday', contact: 'How to reach them too' };

/** "02-25" as "Feb 25". */
export const birthdayText = mmdd => mmdd ? new Date(2024, Number(mmdd.slice(0, 2)) - 1, Number(mmdd.slice(3))).toLocaleDateString(undefined, { month: 'short', day: 'numeric' }) : '';

const relationText = relation => (relation ?? '').replaceAll('_', ' ');
const warnings = state => [
  state.why ? h('p', { class: 'hint tone-warn', text: state.why }) : null,
  state.problem ? h('p', { class: 'hint tone-warn', text: `Not up to date there: ${state.problem}` }) : null,
];
const check = (on, label, ...after) => {
  const box = h('input', { type: 'checkbox', checked: on });
  return { box, node: h('label', { class: 'check-line' }, box, h('span', { text: label }), ...after) };
};
const saved = (r, done) => { toast(r.moving ? 'Saved. It’s on its way; it can take a minute.' : 'Saved.'); done(); };

/** Asks who at home sees one of the user's people (their global id), and how much, each with what else is told. */
export async function sharePerson(gid, done) {
  const page = `/person-shares/${encodeURIComponent(gid)}`;
  let state;
  if (!await attempt('Couldn’t look up who sees them', async () => { state = await api('GET', page); })) return;
  const rows = state.with.map(p => {
    const pick = h('select', {}, h('option', { value: '', text: 'Nothing' }), Object.entries(LEVELS).map(([level, text]) => h('option', { value: level, text })));
    pick.value = p.level ?? '';
    const facts = state.facts.map(f => ({ text: f.text, ...check(p.facts.includes(f.text), f.text) }));
    const more = facts.length ? h('div', { class: 'share-facts' }, h('p', { class: 'hint', text: `Also tell ${p.name}:` }), ...facts.map(f => f.node)) : null;
    const show = () => { if (more) more.hidden = !pick.value; };
    pick.addEventListener('change', show);
    show();
    return { p, pick, facts, node: h('div', {}, field(`What ${p.name} sees`, pick), more) };
  });
  dialog({
    title: `Share ${state.name}`,
    body: [
      h('p', { class: 'hint', text: 'What they see follows your contacts, and stops when you stop it.' }),
      ...warnings(state), ...rows.map(r => r.node),
      h('p', { class: 'hint', text: `Their birthday comes with their name${state.relation ? ` and that they’re your ${relationText(state.relation)}` : ''}. “How to reach them” adds phone numbers, email addresses, nicknames, city and work. Your notes on their card, and what Delta only noticed, are never shared.` }),
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: close => close() },
      { label: 'Save', kind: 'primary', onclick: async () => {
        let r;
        const people = Object.fromEntries(rows.filter(x => x.pick.value).map(x => [x.p.id, { level: x.pick.value, facts: x.facts.filter(f => f.box.checked).map(f => f.text) }]));
        if (!await attempt('Couldn’t change who sees them', async () => { r = await api('PUT', page, { people }); })) return false;
        saved(r, done);
        return undefined;
      } },
    ],
  });
}

/** Asks what each at home sees of the user's people, all in one list. */
export async function shareSeveral(done) {
  let state;
  if (!await attempt('Couldn’t look up who’s shared', async () => { state = await api('GET', '/person-shares'); })) return;
  const who = h('select', {}, state.with.map(p => h('option', { value: p.id, text: p.name })));
  const search = h('input', { type: 'search', attrs: { placeholder: 'Search your contacts', 'aria-label': 'Search your contacts', autocomplete: 'off' } });
  const list = h('div', { class: 'list pick-list share-list' });
  const picked = new Map();  // for each at home, the rows as they're picked: choosing another keeps them
  let rows = [];
  // Those with a birthday are in sight; the rest of the contacts come up in a search, or when they're shared already.
  const filter = () => {
    const words = search.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    for (const r of rows) {
      const said = `${r.p.name} ${relationText(r.p.relation)}`.toLowerCase();
      r.node.hidden = words.length ? !words.every(w => said.includes(w)) : !(r.p.birthday || r.was || r.pick.value);
    }
  };
  const fill = () => {
    rows = picked.get(who.value) ?? state.people.map(p => {
      const was = p.to[who.value] ?? '';
      const pick = h('select', { attrs: { 'aria-label': `What they see of ${p.name}` } }, h('option', { value: '', text: 'Not shared' }),
        Object.entries(LEVELS).map(([level, text]) => h('option', { value: level, text })));
      pick.value = was;
      const sub = [relationText(p.relation), birthdayText(p.birthday)].filter(Boolean).join(' · ');
      return { p, was, pick, node: h('div', { class: 'item item-row' }, h('span', { class: 'item-main static' }, h('span', { class: 'item-title normal', text: p.name }),
        sub ? h('span', { class: 'item-sub', text: sub }) : null), pick) };
    });
    picked.set(who.value, rows);
    list.replaceChildren(...rows.map(r => r.node));
    filter();
  };
  who.addEventListener('change', fill);
  search.addEventListener('input', filter);
  if (state.with.length) fill();
  dialog({
    title: 'Who you share from your contacts',
    wide: true,
    body: [
      h('p', { class: 'hint', text: 'Their birthday comes with their name and what they are to you. “How to reach them” adds phone numbers, email addresses, nicknames, city and work.' }),
      ...warnings(state), state.with.length ? field('For', who) : null, state.with.length ? search : null, state.with.length ? list : null,
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: close => close() },
      { label: 'Save', kind: 'primary', onclick: async () => {
        let r = null;
        const ok = await attempt('Couldn’t change who’s shared', async () => {
          for (const [person, its] of picked) {
            const changed = level => its.filter(x => x.pick.value === level && x.was !== level);
            for (const level of ['', ...Object.keys(LEVELS)]) {
              const now = changed(level);
              if (!now.length) continue;
              const gids = now.map(x => x.p.gid);
              r = await api('PUT', '/person-shares', level ? { person, level, add: gids } : { person, remove: gids });
              now.forEach(x => { x.was = level; });  // done: not sent again if the next one fails
            }
          }
        });
        if (!ok) return false;
        if (r) saved(r, done);
        return undefined;
      } },
    ],
  });
}

/** The people others at home share with the user, each as much as they were given. */
export function theirPeople(theirs) {
  if (!theirs?.length) return [];
  return [h('h2', { class: 'section-title', text: 'Shared with you' }), h('div', { class: 'list facts' }, ...theirs.map(p => h('div', { class: 'item fact' },
    h('div', { class: 'item-row' }, h('div', { class: 'item-main static' },
      h('span', { class: 'item-title normal', text: p.name }),
      h('span', { class: 'item-sub', text: [p.who, p.birthday ? `birthday ${birthdayText(p.birthday)}` : '', p.organization, p.city].filter(Boolean).join(' · ') }),
      p.phones.length || p.emails.length ? h('span', { class: 'item-sub' }, ...[...p.phones.map(n => h('a', { href: `tel:${n.replace(/[^+\d]/g, '')}`, text: n })),
        ...p.emails.map(e => h('a', { href: `mailto:${encodeURIComponent(e)}`, text: e }))].flatMap((a, i) => i ? [' · ', a] : [a])) : null,
      ...p.facts.map(f => h('span', { class: 'item-sub', text: f })))))))];
}
