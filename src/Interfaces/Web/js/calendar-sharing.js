// The user's own calendars shared at home, one by one and person by person (docs/architecture/household.md, "Sharing your own
// calendar"): what each of the others sees of each. Delta keeps the choice and sends the house a copy that follows the calendar.
import { api, h, and, attempt, dialog, field, toast } from './ui.js';

const LEVELS = { busy: 'When you’re busy', details: 'All of it', change: 'All of it, and may change it' };
const SAID = { busy: 'busy times', details: 'all of it', change: 'may change it' };

/** What's shared and what could be; null from an older Delta. */
export const calendarShares = () => api('GET', '/calendar-shares').catch(() => null);

/** Who sees what of a workspace's calendars, in words: "Shared at home: Family with Robin (busy times)". those: of which, by id. */
export function sharedText(state, workspace, those = () => true) {
  const calendars = state?.workspaces.find(w => w.workspace === workspace)?.calendars.filter(c => those(c.id)) ?? [];
  const name = id => state.with.find(p => p.id === id)?.name;
  const list = calendars.map(c => ({ c, who: Object.entries(c.levels).filter(([id]) => name(id)).map(([id, level]) => `${name(id)} (${SAID[level] ?? level})`) })).filter(x => x.who.length);
  if (!list.length) return null;
  return `Shared at home: ${list.map(x => `${calendars.length > 1 ? `${x.c.name} with ` : 'with '}${and(x.who)}`).join('; ')}.${state.problem ? ` Not up to date there: ${state.problem}` : ''}`;
}

/** Asks what each person sees of each calendar of one workspace. Resolves true when it's saved. */
export async function shareCalendars(workspace) {
  let state;
  if (!await attempt('Couldn’t look up your calendars', async () => { state = await api('GET', '/calendar-shares'); })) return false;
  const calendars = state.workspaces.find(w => w.workspace === workspace)?.calendars ?? [];
  if (!calendars.length) { toast('No calendar can be read here right now.'); return false; }
  const rows = calendars.map(c => {
    // Someone it's shared with who may not see calendars now keeps what they were given, for when they may again.
    const people = state.with.map(p => {
      const now = c.levels[p.id] ?? '';
      const pick = h('select', {}, h('option', { value: '', text: 'Nothing' }),
        Object.entries(LEVELS).filter(([level]) => level === now || !c.missing && (level !== 'change' || c.adds)).map(([level, text]) => h('option', { value: level, text })));
      pick.value = now;
      return { id: p.id, name: p.name, pick };
    });
    const hint = c.missing ? 'It can’t be read right now, so it can only be stopped.'
      : c.edits ? null : c.adds ? '“May change it” only adds events here: this calendar’s can’t be moved or removed through Home Assistant.' : 'Read only: nobody can change it from Delta.';
    return { c, people, hint };
  });
  return await dialog({
    title: 'Share calendars at home',
    body: [
      h('p', { class: 'hint', text: `Pick what ${state.with.length ? and(state.with.map(p => p.name)) : 'the others'} can see of your calendars. What they see follows yours, and stops when you stop it.` }),
      state.why ? h('p', { class: 'hint tone-warn', text: state.why }) : null,
      ...rows.flatMap(({ c, people, hint }) => people.map((p, i) =>
        field(`${c.name}: what ${p.name} sees`, p.pick, { hint: i === people.length - 1 ? hint : null }))),
      h('p', { class: 'hint', text: 'You can still hide a single event from someone: Today, See all, then the button beside it.' }),
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: close => close(null) },
      { label: 'Save', kind: 'primary', onclick: async () => {
        let r;
        const picked = rows.map(({ c, people }) => ({ id: c.id, levels: {
          ...Object.fromEntries(Object.entries(c.levels).filter(([id]) => !people.some(p => p.id === id))),
          ...Object.fromEntries(people.filter(p => p.pick.value).map(p => [p.id, p.pick.value])),
        } })).filter(c => Object.keys(c.levels).length);
        if (!await attempt('Couldn’t change what’s shared', async () => { r = await api('PUT', '/calendar-shares', { workspace, calendars: picked }); })) return false;
        toast(r.moving ? 'Saved. It’s on its way; it can take a minute.' : 'Saved.');
        return true;
      } },
    ],
  }) === true;
}
