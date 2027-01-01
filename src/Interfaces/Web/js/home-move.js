// Moving the home from your own workspace to the house's (docs/architecture/household.md, "Moving what's there"). This browser
// leads: it asks the first what it has, and carries what you pick to the second, sealed by the one for the other. Neither this
// browser nor Delta can open that: Home Assistant's token is in it.
import { api, workspaceTitle, h, toast, dialog, SignedOut } from './ui.js';
import * as seal from './seal.js';

const plural = (n, one, many = `${one}s`) => `${n.toLocaleString()} ${n === 1 ? one : many}`;
const WHOSE = { mine: 'yours', birthdays: 'birthdays' };

async function ask(name, request) {
  const reply = await seal.setup(name, request);
  if (!reply.ok) throw new Error(reply.error || `${workspaceTitle(name)} couldn’t do it.`);
  return reply;
}

/** Asks what there is to move, lets the person pick, and moves it. Resolves true when something moved, null when there's nothing to. */
export async function moveHome(from, to) {
  const [own, house] = [workspaceTitle(from), workspaceTitle(to)];
  const offer = await ask(from, { op: 'home-offer' });
  const has = offer.shopping.open + offer.shopping.history > 0 || offer.shopping.inbox;
  if (!offer.home && !has && !offer.lists.length && !offer.calendars.length) {
    toast('There’s nothing to share yet. New things for the house go to the shared space from now on.');
    return null;
  }

  const picks = [];
  const pick = (kind, value, text, on, hint) => {
    const box = h('input', { type: 'checkbox', checked: on });
    picks.push({ kind, value, box });
    return h('div', {}, h('label', { class: 'written-down' }, box, ` ${text}`), hint ? h('p', { class: 'hint', text: hint }) : null);
  };
  const chosen = kind => picks.filter(p => p.kind === kind && p.box.checked).map(p => p.value);
  const group = (title, nodes) => nodes.length ? [h('h3', { class: 'label', text: title }), ...nodes] : [];

  const { move, stay } = offer.playbooks;
  const homeHint = [`Lights, locks and sensors, who’s home, and the checks on the house.`,
    move.length ? `With ${move.length === 1 ? 'this playbook' : 'these playbooks'}: ${move.join(', ')}.` : null,
    stay.length ? `${stay.length === 1 ? 'This playbook uses' : 'These playbooks use'} the house and your own things too, so ${stay.length === 1 ? 'it stays in' : 'they stay in'} ${own} and can’t use the house from there: ${stay.join(', ')}.` : null,
  ].filter(Boolean).join(' ');
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });

  let receipt = null;  // what the house has taken: from then on, only letting go is left to do
  const left = await dialog({
    title: `What goes to ${house}?`,
    body: [
      h('p', { class: 'hint', text: `The people you invite see what you pick, as far as you let them. The rest stays yours. Moving something back isn’t possible yet. Facts about the house are picked in the Notebook, under About you.` }),
      ...group('The house', [
        offer.home ? pick('home', true, 'Home control', true, homeHint) : null,
        has ? pick('shopping', true, 'The shopping list', true,
          `${plural(offer.shopping.open, 'thing')} to buy${offer.shopping.history ? `, and ${plural(offer.shopping.history, 'earlier one')}, so “buy again” still knows them` : ''}.`) : null].filter(Boolean)),
      ...group('Lists', offer.lists.map(l => pick('lists', l, l, false))),
      ...group('Calendars', offer.calendars.map(c => pick('calendars', c.id, `${c.name} (${WHOSE[c.whose] ?? c.whose})`, false))),
      h('p', { class: 'hint', text: `A copy is saved first. Delta is away for a few seconds while it moves.` }),
      status,
    ],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => null },
      { label: 'Move', kind: 'primary', onclick: async () => {
        const choice = { home: chosen('home').length > 0, shopping: chosen('shopping').length > 0, lists: chosen('lists'), calendars: chosen('calendars') };
        if (!choice.home && !choice.shopping && !choice.lists.length && !choice.calendars.length) { status.textContent = 'Choose something to move.'; return false; }
        try {
          if (!receipt) {
            status.textContent = `${own} is packing it…`;
            const keys = await seal.workspaceKeys(from);
            const { box } = await ask(from, { op: 'home-pack', to, agree: (await seal.workspaceKeys(to)).agree, ...choice });
            status.textContent = `${house} is trying it and taking it…`;
            receipt = (await ask(to, { op: 'home-take', from, sign: keys.sign, box })).receipt;
            for (const p of picks) p.box.disabled = true;
          }
          status.textContent = `${own} is letting go of it…`;
          const done = await ask(from, { op: 'home-done', to, receipt });
          const lists = [...choice.lists, ...choice.shopping ? ['shopping'] : []];
          // Only so chat finds them at once: it finds out by itself when a phone next fetches its lists.
          if (lists.length) await api('POST', '/delta/lists/moved', { to, lists }).catch(e => { if (e instanceof SignedOut) throw e; });
          return done.left;
        } catch (e) {
          if (e instanceof SignedOut) return null;
          status.textContent = receipt ? `${house} has it, but ${own} hasn’t let go yet, so it’s in both: ${e.message} Press Move again to finish. Nothing is doubled.`
            : `Nothing moved. ${e.message}`;
          return false;
        }
      } },
    ],
  });
  if (typeof left !== 'number') return false;
  toast(left ? `Moved, except ${plural(left, 'thing')} on the shopping list that changed meanwhile. Move the home again to bring ${left === 1 ? 'it' : 'them'} along.`
    : `The home is in ${house} now.`);
  return true;
}
