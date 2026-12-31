// The user's own trips and plans shared at home, one by one and person by person (docs/architecture/household.md, "Sharing a
// trip"): what each of the others sees, and whether they're going too. Delta keeps the choice and sends the house a copy that
// follows the bookings.
import { api, h, and, attempt, button, dialog, field, toast } from './ui.js';

const LEVELS = { plan: 'What, when and where', details: 'All of it, with confirmation numbers', change: 'All of it, and may change it' };

/** The button for a trip or plan; item: { key, seen, shareable }. Null when it isn't the user's to share. */
export const shareTripButton = (item, done, opts = {}) => item.shareable
  ? button(item.seen?.startsWith('Shared') ? 'Change who sees it' : 'Share', { icon: 'people', kind: 'ghost', ...opts, onclick: () => shareTrip(item.key, done) }) : null;

/** Asks who sees a trip (its key) or a plan (its booking's), and as how much of it. */
export async function shareTrip(key, done) {
  let state;
  if (!await attempt('Couldn’t look up who sees it', async () => { state = await api('GET', `/trip-shares/${encodeURIComponent(key)}`); })) return;
  const it = state.trip ? 'the trip' : 'it';
  const rows = state.with.map(p => {
    const pick = h('select', {}, h('option', { value: '', text: 'Nothing' }), Object.entries(LEVELS).map(([level, text]) => h('option', { value: level, text })));
    pick.value = p.level ?? '';
    const going = h('input', { type: 'checkbox', checked: !!p.going });
    const also = h('label', { class: 'check-line' }, going, h('span', { text: `${p.name} is going too` }));
    const sync = () => { also.hidden = !pick.value; };
    pick.addEventListener('change', sync);
    sync();
    return { p, pick, going, nodes: [field(`What ${p.name} sees`, pick), also] };
  });
  dialog({
    title: state.trip ? `Share ${state.name}` : `Share “${state.name}”`,
    body: [
      h('p', { class: 'hint', text: state.trip
        ? `All ${state.bookings === 1 ? 'of its one booking' : `${state.bookings} of your bookings`} on it, and what you add to it later. What ${state.with.length ? and(state.with.map(p => p.name)) : 'the others'} can see follows yours, and stops when you stop it.`
        : 'What they see follows yours, and stops when you stop it.' }),
      state.others ? h('p', { class: 'hint', text: `${state.others === 1 ? 'One booking on it isn’t' : `${state.others} bookings on it aren’t`} yours to share from here (the house’s, someone else’s, or work’s): ${state.others === 1 ? 'that one stays' : 'those stay'} as ${state.others === 1 ? 'it is' : 'they are'}.` }) : null,
      state.why ? h('p', { class: 'hint tone-warn', text: state.why }) : null,
      state.problem ? h('p', { class: 'hint tone-warn', text: `Not up to date there: ${state.problem}` }) : null,
      ...rows.flatMap(r => r.nodes),
      h('p', { class: 'hint', text: `Someone who’s going has ${it} on their own trips, and their Delta reminds them of it. For someone who isn’t, it’s kept apart, as yours. A confirmation number is enough to change or cancel a booking.` }),
      state.trip ? h('p', { class: 'hint', text: 'To keep one booking on it a surprise, open that booking and hide it.' }) : null,
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: close => close() },
      { label: 'Save', kind: 'primary', onclick: async () => {
        let r;
        const people = Object.fromEntries(rows.filter(x => x.pick.value).map(x => [x.p.id, { level: x.pick.value, going: x.going.checked }]));
        if (!await attempt('Couldn’t change who sees it', async () => { r = await api('PUT', `/trip-shares/${encodeURIComponent(key)}`, { people }); })) return false;
        toast(r.moving ? 'Saved. It’s on its way; it can take a minute.' : 'Saved.');
        done();
        return undefined;
      } },
    ],
  });
}
