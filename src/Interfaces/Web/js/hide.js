// Hiding a delivery or a plan at home from someone else there (Hides.cs): a gift, a surprise. The house's workspace doesn't send
// it to their Delta while it's hidden.
import { api, h, button, toast, attempt, dialog, confirmDialog, field, SignedOut } from './ui.js';

/** What to show for an item: { mine, text, others }, or null when there's nobody to hide it from. */
export const hideState = gid => gid ? api('GET', `/hidden/${encodeURIComponent(gid)}`).catch(e => { if (e instanceof SignedOut) throw e; return null; }) : Promise.resolve(null);

/** "Hide from Robin…" or "Show it to them again"; null when the user can do neither. */
export const hideButton = (state, item, done) => !state || (state.text && !state.mine) ? null
  : button(hideLabel(state), { icon: state.text ? 'check' : 'close', kind: 'ghost', onclick: () => hideItem(state, item, done) });

export const hideLabel = state => state.text ? 'Show it to them again' : state.others.length === 1 ? `Hide from ${state.others[0].name}…` : 'Hide from someone…';

/** Asks, then hides it or shows it again. item: { gid, name }. */
export async function hideItem(state, item, done) {
  const send = body => attempt(body.show ? "Couldn't show it" : "Couldn't hide it", () => api('POST', `/hidden/${encodeURIComponent(item.gid)}`, body));
  if (state.text) {
    if (await confirmDialog('Show it to them again?', `“${item.name}” is ${state.text.replace(/^H/, 'h')}. Their Delta gets it again.`, { ok: 'Show it' }) && await send({ show: true })) {
      toast('They can see it again.');
      await done();
    }
    return;
  }
  const only = state.others.length === 1 ? state.others[0].name : null;
  const who = only ? null : h('select', {}, h('option', { value: '', text: 'Everyone else' }), ...state.others.map(p => h('option', { value: p.id, text: p.name })));
  const until = h('input', { attrs: { type: 'date' } });
  dialog({
    title: only ? `Hide it from ${only}?` : 'Hide it from someone?',
    body: [
      h('p', { text: item.name }),
      h('p', { class: 'hint', text: `${only ?? 'They'} won’t see it in Delta: not in the lists, in chat, or in notifications. Delta can’t hide it anywhere else, such as in an email, the calendar’s own app or the store’s.` }),
      who ? field('Hide it from', who) : null,
      field('Show it again on', until, { hint: 'Leave it empty to keep it hidden until you show it.' }),
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Hide', kind: 'primary', onclick: async () => {
        // Whoever runs the house has an empty id, so it's which one was picked, not its value.
        const from = who && who.selectedIndex > 0 ? [state.others[who.selectedIndex - 1].id] : null;
        if (!await send({ from, until: until.value || null })) return false;
        toast(only ? `Hidden from ${only}.` : 'Hidden.');
        await done();
        return undefined;
      } },
    ],
  });
}
