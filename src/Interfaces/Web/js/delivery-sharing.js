// The user's own packages shared at home, all of them or one by one, and person by person (docs/architecture/household.md,
// "Sharing deliveries"). Delta keeps the choice and sends the house a copy that follows the packages.
import { api, h, attempt, button, dialog, field, toast } from './ui.js';

const LEVELS = { coming: 'Only that something’s coming', details: 'What it is too' };

/** The button for a package's card. Null when it isn't the user's to share. */
export const shareDeliveryButton = (card, done) => card.shareable
  ? button(card.seen?.startsWith('Shared') ? 'Change who sees it' : 'Share', { icon: 'people', kind: 'ghost', onclick: () => shareDeliveries(card.gid, done) }) : null;

/** Asks who sees a package (its global id), or all of them (null), and how much of it. */
export async function shareDeliveries(gid, done) {
  const page = gid ? `/delivery-shares/${encodeURIComponent(gid)}` : '/delivery-shares';
  let state;
  if (!await attempt('Couldn’t look up who sees it', async () => { state = await api('GET', page); })) return;
  const rows = state.with.map(p => {
    const pick = h('select', {}, h('option', { value: '', text: 'Nothing' }), Object.entries(LEVELS).map(([level, text]) => h('option', { value: level, text })));
    pick.value = p.level ?? '';
    return { p, pick, node: field(`What ${p.name} sees`, pick) };
  });
  dialog({
    title: gid ? `Share “${state.name}”` : 'Who sees your packages',
    body: [
      h('p', { class: 'hint', text: gid ? 'What they see follows yours, and stops when you stop it.'
        : 'All the packages in your own email, and those to come. What you picked for one package stays as it is.' }),
      state.why ? h('p', { class: 'hint tone-warn', text: state.why }) : null,
      state.problem ? h('p', { class: 'hint tone-warn', text: `Not up to date there: ${state.problem}` }) : null,
      ...rows.map(r => r.node),
      h('p', { class: 'hint', text: gid ? '“Only that something’s coming” gives the carrier and the day, not the store or what’s in it. Whoever sees it can say they have it.'
        : 'A new package is shared as soon as Delta reads about it. For someone you buy surprises for, pick “Only that something’s coming”: it doesn’t give the store or what’s in it.' }),
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: close => close() },
      { label: 'Save', kind: 'primary', onclick: async () => {
        let r;
        const people = Object.fromEntries(rows.filter(x => x.pick.value).map(x => [x.p.id, x.pick.value]));
        if (!await attempt('Couldn’t change who sees it', async () => { r = await api('PUT', page, { people }); })) return false;
        toast(r.moving ? 'Saved. It’s on its way; it can take a minute.' : 'Saved.');
        done();
        return undefined;
      } },
    ],
  });
}
