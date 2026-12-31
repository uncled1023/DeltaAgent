// Hiding something at home from someone else there (Hides.cs): a gift, a surprise. The house's workspace doesn't send a delivery
// or a plan to their Delta while it's hidden. It can be one of them, several or all: a to-do, a note or something to buy
// that's hidden from all of them becomes only the user's meanwhile.
import { api, h, button, toast, attempt, dialog, confirmDialog, field, peoplePicker, and, SignedOut } from './ui.js';

/**
 * What to show for an item: { mine, text, others, from (who of them it's hidden from, by id), until, leaves (hidden from all of
 * them, it's only the user's) }, or null when there's nobody to hide it from.
 */
export const hideState = gid => gid ? api('GET', `/hidden/${encodeURIComponent(gid)}`).catch(e => { if (e instanceof SignedOut) throw e; return null; }) : Promise.resolve(null);

/** "Hide from Robin…", "Change who sees it…" or "Show it to them again"; null when the user can do none. */
export const hideButton = (state, item, done) => !state || (state.text && !state.mine) ? null
  : button(hideLabel(state), { icon: !state.text ? 'close' : several(state) ? 'people' : 'check', kind: 'ghost', onclick: () => hideItem(state, item, done) });

const several = state => state.others.length > 1;

export const hideLabel = state => !state.text ? hideFrom(state.others.map(p => p.name)) : several(state) ? 'Change who sees it…' : 'Show it to them again';

/** The button's words, from who else sees it. */
export const hideFrom = names => names.length === 1 ? `Hide from ${names[0]}…` : 'Hide from someone…';

/**
 * Asks who shouldn't see it and until when, then hides it or shows it again. item: { gid, name }. done gets where it is now (a
 * global id), or null while it's on its way.
 */
export async function hideItem(state, item, done) {
  let now = null, moving = false;
  const call = async body => { const r = await api('POST', `/hidden/${encodeURIComponent(item.gid)}`, body); now = r.now ?? null; moving = !!r.moving; };
  const send = body => attempt(body.show ? "Couldn't show it" : "Couldn't hide it", () => call(body));
  const show = async () => {
    if (!await send({ show: true })) return false;
    toast(moving ? 'It’s on its way.' : several(state) ? 'Everyone at home can see it again.' : 'They can see it again.');
    await done(now);
    return undefined;
  };
  if (state.text && !several(state)) {
    if (await confirmDialog('Show it to them again?', `“${item.name}” is ${state.text.replace(/^H/, 'h')}. Their Delta gets it again.`, { ok: 'Show it' })) await show();
    return;
  }
  const only = several(state) ? null : state.others[0].name;
  const nameOf = id => state.others.find(p => p.id === id)?.name ?? '';
  const who = only ? null : peoplePicker(state.others, state.from ?? [], () => say());
  const until = h('input', { value: state.until ?? '', attrs: { type: 'date' } });
  const hint = h('p', { class: 'hint' });
  const say = () => {
    const all = only || who.ids().length === state.others.length;
    hint.textContent = `${only ?? 'They'} won’t see it in Delta: not in the lists, in chat, or in notifications. ${state.leaves
      ? all ? 'It’s only yours until you show it again.' : 'Everyone else at home still does.'
      : state.money ? 'Totals leave it out and say some items are hidden. The account’s balance still counts it, and so does the bank’s own app.' : 'Delta can’t hide it anywhere else, such as in an email, the calendar’s own app or the store’s.'}`;
  };
  say();
  dialog({
    title: only ? `Hide it from ${only}?` : 'Who shouldn’t see it?',
    body: [
      h('p', { text: item.name }),
      who?.node,
      hint,
      field('Show it again on', until, { hint: 'Leave it empty to keep it hidden until you show it.' }),
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      state.text ? { label: 'Show it to everyone', kind: 'ghost', onclick: show } : null,
      { label: 'Hide', kind: 'primary', onclick: async () => {
        const from = who?.ids() ?? null;
        if (from && !from.length) {
          if (state.text) return show();
          toast('Pick who shouldn’t see it.');
          return false;
        }
        if (!await send({ from, until: until.value || null })) return false;
        toast(moving ? 'It’s on its way. A long recording takes a while; you can carry on.' : `Hidden from ${only ?? and(from.map(nameOf))}.`);
        await done(now);
        return undefined;
      } },
    ].filter(Boolean),
  });
}
