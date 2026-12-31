// Giving someone at home a mailbox or another connector (docs/architecture/household.md, "Giving someone a connector"). It waits
// in the shared workspace, unread, until they take it into their own. This browser carries it, sealed by one workspace for the
// next: neither it nor Delta can open what it signs in with.
import { workspaceTitle, h, button, toast, dialog, confirmDialog, field } from './ui.js';
import * as seal from './seal.js';

const KIND = { mail: 'Mailbox', ical: 'Calendar', googleCalendar: 'Google Calendar', google: 'Google account', garmin: 'Garmin Connect', monarch: 'Monarch' };
export const handedTitle = x => x.kind === 'monarch' ? 'Monarch' : `${KIND[x.kind] ?? 'Connector'}: ${x.title}`;

async function ask(name, request) {
  const reply = await seal.setup(name, request);
  if (!reply.ok) throw new Error(reply.error || `${workspaceTitle(name)} couldn’t do it.`);
  return reply;
}

/** Asks who, then gives it to them. Resolves true when it left <from>. */
export async function give(from, house, what) {
  const [own, shared] = [workspaceTitle(from), workspaceTitle(house)];
  const { members } = await ask(house, { op: 'connectors' });
  if (!members?.length) { toast(`Nobody else is in ${shared} yet.`); return false; }
  const who = h('select', {}, members.map(m => h('option', { value: m.id, text: m.name })));
  const status = h('p', { class: 'secondary', attrs: { 'aria-live': 'polite' } });
  return await dialog({
    title: `Give ${what.title} to someone`,
    body: [
      field('Who', who),
      h('p', { class: 'hint', text: `${own} stops reading it now. It waits in ${shared}, unread, until they connect it to a workspace of their own (Settings → their workspace). You can take it back until then.` }),
      h('p', { class: 'hint', text: `What ${own} already read from it stays there.` }),
      status,
    ],
    actions: [{ label: 'Cancel', kind: 'ghost', onclick: close => close(null) }, { label: 'Give', kind: 'primary', onclick: async () => {
      const it = { kind: what.kind, name: what.name };
      let kept = false;
      try {
        status.textContent = `${own} is packing it…`;
        const { box, stamp } = await ask(from, { op: 'hand-pack', ...it, to: house, agree: (await seal.workspaceKeys(house)).agree });
        await ask(house, { op: 'hand-keep', from, sign: (await seal.workspaceKeys(from)).sign, box, person: who.value });
        kept = true;
        status.textContent = `${own} is letting go of it…`;
        await ask(from, { op: 'hand-done', ...it, stamp });
        toast(`It’s ready for ${who.selectedOptions[0].text}. Tell them: it’s in their Settings, on their own workspace’s page.`);
        return true;
      } catch (e) {
        status.textContent = kept ? `It’s ready for them, but ${own} still reads it: ${e.message} Press Give again to finish.` : `Nothing changed. ${e.message}`;
        return false;
      }
    } }],
  }) === true;
}

/** Puts what waits in <house> into <to>, a workspace of whoever is using this browser. */
async function take(house, to, id) {
  const { box } = await ask(house, { op: 'hand-out', id, to, agree: (await seal.workspaceKeys(to)).agree });
  await ask(to, { op: 'hand-take', from: house, sign: (await seal.workspaceKeys(house)).sign, box });
  await ask(house, { op: 'hand-taken', id });  // if this is lost it's offered again, and taking it again changes nothing
}

/** For whoever it's for: what waits for them, to connect to <to>. Null when there's nothing. */
export async function waitingFor(house, to, onchange) {
  const { handed } = await ask(house, { op: 'handed' });
  if (!handed?.length) return null;
  return card('Ready for you', `Whoever runs this server set ${handed.length === 1 ? 'this' : 'these'} up for you. Connected, only ${workspaceTitle(to)} reads ${handed.length === 1 ? 'it' : 'them'}.`,
    handed.map(x => line(handedTitle(x), [button('Connect', { kind: 'primary small', onclick: e => run(e, async () => {
      await take(house, to, x.id);
      toast(`${handedTitle(x)} is connected. ${workspaceTitle(to)} restarts to use it.`);
      onchange();
    }) }), button('No thanks', { kind: 'ghost small', onclick: e => run(e, async () => {
      if (!await confirmDialog('Leave it?', 'It’s deleted, and nobody’s Delta reads it. It would have to be connected again.', { ok: 'Delete', danger: true })) return;
      await ask(house, { op: 'hand-taken', id: x.id });
      onchange();
    }) })])));
}

/** For whoever runs the shared workspace: what others haven't taken yet. */
export function waitingHere(house, to, handed, onchange) {
  return card('Waiting to be connected', 'Nobody’s Delta reads these until the person connects them in their own Settings.', handed.map(x => line(
    `${handedTitle(x)} · for ${x.name ?? 'someone who isn’t here any more'}`,
    [to && to !== house ? button(`Take back to ${workspaceTitle(to)}`, { kind: 'soft small', onclick: e => run(e, async () => {
      await take(house, to, x.id);
      toast(`${workspaceTitle(to)} has it again.`);
      onchange();
    }) }) : null, button('Delete', { kind: 'ghost small', onclick: e => run(e, async () => {
      if (!await confirmDialog('Delete it?', 'It would have to be connected again.', { ok: 'Delete', danger: true })) return;
      await ask(house, { op: 'hand-taken', id: x.id });
      onchange();
    }) })].filter(Boolean))));
}

async function run(event, work) {
  const pressed = event.currentTarget;
  pressed.disabled = true;
  try { await work(); } catch (e) { toast(e.message); } finally { pressed.disabled = false; }
}

const line = (title, actions) => h('div', { class: 'stack' }, h('p', { text: title }), h('div', { class: 'row-actions' }, actions));
const card = (title, hint, lines) => h('section', { class: 'card' }, h('h2', { text: title }), h('p', { class: 'hint', text: hint }), ...lines);
