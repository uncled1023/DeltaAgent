// The user's own goals shared at home, one by one and person by person, and the goals others there share with the user
// (docs/architecture/household.md, "Sharing goals"). Delta keeps the choice and sends the house a copy that follows the goal.
import { api, h, icon, attempt, button, calendarDay, dialog, field, toast, today } from './ui.js';

const LEVELS = { see: 'See it', together: 'Work on it too' };

/** Asks who at home sees a goal, and what they may do. */
export async function shareGoal(id, done) {
  let state;
  if (!await attempt('Couldn’t look up who sees it', async () => { state = await api('GET', `/goal-shares/${id}`); })) return;
  const rows = state.with.map(p => {
    const pick = h('select', {}, h('option', { value: '', text: 'Nothing' }), Object.entries(LEVELS).map(([level, text]) => h('option', { value: level, text })));
    pick.value = p.level ?? '';
    return { p, pick, node: field(`What ${p.name} may do`, pick) };
  });
  dialog({
    title: `Share “${state.name}”`,
    body: [
      h('p', { class: 'hint', text: 'What they see follows your goal, and stops when you stop it.' }),
      state.why ? h('p', { class: 'hint tone-warn', text: state.why }) : null,
      state.problem ? h('p', { class: 'hint tone-warn', text: `Not up to date there: ${state.problem}` }) : null,
      ...rows.map(r => r.node),
      h('p', { class: 'hint', text: 'They see its title, date and milestones. “Work on it too” lets them mark milestones done and add some. Why it matters, your notes and what’s linked to it are never shared.' }),
    ].filter(Boolean),
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: close => close() },
      { label: 'Save', kind: 'primary', onclick: async () => {
        let r;
        const people = Object.fromEntries(rows.filter(x => x.pick.value).map(x => [x.p.id, x.pick.value]));
        if (!await attempt('Couldn’t change who sees it', async () => { r = await api('PUT', `/goal-shares/${id}`, { people }); })) return false;
        toast(r.moving ? 'Saved. It’s on its way; it can take a minute.' : 'Saved.');
        done();
        return undefined;
      } },
    ],
  });
}

// The milestone being added to someone else's goal, by its global id: the list is drawn again whenever something changes.
const typed = new Map();

/** The goals others at home share with the user; those they work on too can be ticked and added to. */
export function theirGoals(theirs, done) {
  if (!theirs?.length) return [];
  return [h('h2', { class: 'section-title', text: 'Shared with you' }), h('div', { class: 'list goals-list' }, ...theirs.map(g => theirGoal(g, done)))];
}

function theirGoal(g, done) {
  const finished = g.steps.filter(s => s.status === 'done').length;
  const steps = [...g.steps].sort((a, b) => (a.status === 'open' ? 0 : 1) - (b.status === 'open' ? 0 : 1) || (a.due ?? '9999').localeCompare(b.due ?? '9999'));
  const sub = [`${g.whose}’s goal`, g.targetDate ? `by ${calendarDay(g.targetDate, false)}` : null,
    g.status === 'paused' ? 'paused' : g.status === 'completed' ? 'done' : null].filter(Boolean).join(' · ');
  return h('div', { class: `item goal their-goal${g.status === 'completed' ? ' closed' : ''}` },
    h('div', { class: 'item-row' }, h('div', { class: 'item-main static' },
      h('span', { class: 'item-title', text: g.title }), h('span', { class: 'item-sub', text: sub }),
      steps.length ? h('span', { class: 'goal-progress' },
        h('progress', { max: steps.length, value: finished, attrs: { 'aria-label': `${finished} of ${steps.length} milestones done` } }),
        h('span', { class: 'hint', text: `${finished}/${steps.length}` })) : null)),
    steps.length ? h('div', { class: 'list' }, ...steps.map(s => theirStep(g, s, done))) : null,
    g.together ? addStep(g, done) : null);
}

/** Their Delta makes the change, so it can take a moment: the button waits, and it's asked once. */
async function change(g, body, control, done) {
  control.disabled = true;
  const ok = await attempt("Couldn't save that", () => api('POST', '/their-goals', { gid: g.gid, ...body }));
  control.disabled = false;
  if (ok) await done();
  return ok;
}

function theirStep(g, s, done) {
  const late = s.status === 'open' && s.due && s.due < today();
  const isDone = s.status === 'done';
  const tick = g.together ? h('button', { class: `check${isDone ? ' on' : ''}`, type: 'button',
    attrs: { 'aria-label': isDone ? `Not done: ${s.title}` : `Done: ${s.title}`, 'aria-pressed': String(isDone) },
    onclick: () => change(g, { step: s.key, done: !isDone }, tick, done) }, icon('check', 16)) : null;
  const sub = [s.due ? `${late ? 'was due' : 'due'} ${calendarDay(s.due)}` : null, isDone && !g.together ? 'done' : null].filter(Boolean).join(' · ');
  return h('div', { class: `item milestone${isDone ? ' closed' : ''}` }, h('div', { class: 'item-row' }, tick,
    h('div', { class: 'item-main static' }, h('span', { class: 'item-title normal', text: s.title }),
      sub ? h('span', { class: `item-sub${late ? ' tone-warn' : ''}`, text: sub }) : null)));
}

function addStep(g, done) {
  const was = typed.get(g.gid) ?? { title: '', due: '' };
  const name = h('input', { value: was.title, attrs: { maxlength: '200', placeholder: 'Add a milestone', 'aria-label': `New milestone for ${g.title}` } });
  const due = h('input', { type: 'date', value: was.due, attrs: { 'aria-label': 'Due' } });
  for (const control of [name, due]) control.addEventListener('input', () => typed.set(g.gid, { title: name.value, due: due.value }));
  const add = button('Add', { icon: 'add', kind: 'soft', type: 'submit' });
  return h('form', { class: 'goal-add', onsubmit: e => {
    e.preventDefault();
    if (add.disabled || !name.value.trim()) return;
    change(g, { title: name.value.trim(), due: due.value || null }, add, () => { typed.delete(g.gid); return done(); });
  } }, name, due, add);
}
