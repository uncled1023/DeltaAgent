// Sharing one to-do or note with everyone at home, and taking it back (Shares.cs). What came from an email or a meeting is
// shared as the task alone: the dialog says so before anything goes.
import { api, sharePlace, whereIs, peopleOf, peoplePicker, doersOf, doingChoices, doingOf, localOf, ownerOf, h, toast, attempt, dialog, confirmDialog, field } from './ui.js';

/** Whether it's the user's alone and there's someone to share it with. */
export const canShare = gid => { const home = sharePlace(); return !!home && !!ownerOf(gid) && ownerOf(gid) !== home; };

/**
 * Asks, then shares it. item: { gid, name, note (a note, not a to-do), found (Delta found it in something), source ("the email") }.
 * done gets where it is now (a global id), or null while it's still on its way.
 */
export function shareItem(item, done) {
  const home = sharePlace();
  const people = peopleOf(home, 'lists');
  const who = people.length > 1 ? peoplePicker(people, people.map(p => p.id), () => say()) : null;
  const without = () => who ? people.map(p => p.id).filter(id => !who.ids().includes(id)) : [];
  const doing = item.note ? null : h('select', {});
  const hint = h('p', { class: 'hint' });
  // Only those who see it can do it.
  const say = () => {
    const out = without();
    hint.textContent = who && !who.ids().length ? 'Pick someone to share it with.' : `${whereIs(home, 'lists', { from: out })}. Whoever sees it can change it too. ${item.note ? 'Its text and its file go with it. To-dos Delta found in it stay yours.'
      : item.found ? `They get the task and its days, not ${item.source} it came from.` : ''}`;
    if (!doing) return;
    const was = doing.value, doers = doersOf(home).filter(d => !out.includes(d.id));
    doing.replaceChildren(...(doers.length > 1 ? doingChoices(doers) : [{ value: 'either', text: 'You' }]).map(c => h('option', c)));
    if ([...doing.options].some(o => o.value === was)) doing.value = was;
  };
  say();
  dialog({
    title: `Share this ${item.note ? 'note' : 'to-do'}?`,
    body: [
      h('p', { text: item.name }),
      who?.node,
      hint,
      doing ? field('Who does it', doing) : null,
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Share', kind: 'primary', onclick: async () => {
        const { doing: which, person } = doing ? doingOf(doing.value) : {};
        const out = without();
        if (who && !who.ids().length) { toast('Pick someone to share it with.'); return false; }
        let r;
        if (!await attempt("Couldn't share it", async () => { r = await api('POST', '/shares', { gid: item.gid, doing: which, doer: person, without: out }); })) return false;
        toast(r.moving ? 'It’s on its way. A long recording takes a while; you can carry on.' : `${whereIs(home, 'lists', { from: out })}.`);
        await done(r.now ?? null);
        return undefined;
      } },
    ],
  });
}

export async function stopSharing(item, done) {
  if (!await confirmDialog('Stop sharing it?', `“${item.name}” goes back to being only yours. ${whereIs(sharePlace() ?? ownerOf(item.gid), 'lists').replace(/^Shared with /, '')} won’t see it any more.`, { ok: 'Stop sharing' })) return;
  let r;
  if (!await attempt("Couldn't stop sharing it", async () => { r = await api('DELETE', `/shares/${encodeURIComponent(item.gid)}`); })) return;
  toast(r.moving ? 'It’s on its way back.' : 'Only you see it now.');
  await done(r.now ?? null);
}

/** What the user shared: the global ids they may take back. Without an answer, none. */
export const sharedByMe = async () => new Set((await api('GET', '/shares').catch(() => [])).filter(s => !s.moving).map(s => s.to));

/** A note's address on this site: its workspace is named, so it's right whichever is chosen. */
export const notePage = gid => `#notes/${localOf(gid)}/${encodeURIComponent(ownerOf(gid))}`;

