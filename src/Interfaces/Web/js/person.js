// A person's page, the part you and Delta write together: who they're related to, and how they communicate (PeopleApi.cs).
// The forms stay on the page while the rest of it is drawn again, so what you're typing in one is never lost.
import { engineApi, h, button, toast, attempt, confirmDialog, field, autogrow } from './ui.js';
import { historyButton, openHistory } from './history.js';

const RELATIONS = ['spouse of', 'partner of', 'parent of', 'child of', 'sibling of', 'grandparent of', 'grandchild of', 'relative of', 'friend of', 'neighbor of',
  'manager of', 'reports to', 'works with', 'board member with'];
const STYLE = [
  ['warmth', 'Tone', 'Warm and joking, brief and formal…', 200],
  ['typicalResponseNorm', 'How they answer', 'Quick by text, a day or two by email…', 200],
  ['preferredChannel', 'Best way to reach them', 'Text, email, call', 60],
  ['sensitiveTopics', 'Careful with', 'What not to bring up', 250],
  ['workingHabits', 'When they work', 'Off on Fridays, early riser…', 250],
];
const capital = s => s ? s[0].toUpperCase() + s.slice(1) : '';

/** Their relations: the ones Delta noticed first (used only once kept). Answers and changes call reload. */
export function relations(name, where, reload, names) {
  const first = name.split(' ')[0], key = `rel-${Math.random().toString(36).slice(2, 8)}`;
  const waiting = h('div', { class: 'suggested', hidden: true }), rows = h('div', { class: 'list facts' });
  const how = h('input', { placeholder: 'sibling of', maxLength: 40, attrs: { 'aria-label': `What ${first} is to them`, list: `${key}-how`, required: '' } });
  const who = h('input', { placeholder: 'Someone’s name', maxLength: 80, attrs: { 'aria-label': 'Who', list: `${key}-who`, required: '' } });
  const form = h('form', { class: 'add-row relation-form' }, h('span', { class: 'secondary', text: `${first} is` }), how, who, button('Add', { icon: 'add', kind: 'primary', type: 'submit' }),
    h('datalist', { id: `${key}-how` }, ...RELATIONS.map(value => h('option', { value }))),
    h('datalist', { id: `${key}-who` }, ...names.filter(n => n !== name).map(value => h('option', { value }))));
  form.addEventListener('submit', async e => {
    e.preventDefault();
    if (await attempt("Couldn't add it", () => engineApi('POST', '/people/relations', { person: name, relation: how.value.trim(), other: who.value.trim() }, where))) {
      how.value = who.value = '';
      reload();
    }
  });
  const answer = async (r, keep) => {
    if (await attempt("Couldn't save that", () => engineApi('POST', `/people/relations/${r.id}/decide`, { answer: keep ? 'keep' : 'turnDown' }, where))) reload();
  };
  const draw = (list = []) => {
    const asked = list.filter(r => r.status === 'pending'), kept = list.filter(r => r.status === 'kept');
    waiting.hidden = !asked.length;
    waiting.replaceChildren(h('div', { class: 'suggested-head' }, h('h2', { text: 'Is this right?' }), h('span', { class: 'hint', text: 'From their messages. Nothing is used until you keep it.' })),
      ...asked.map(r => h('article', { class: 'review-item' },
        h('span', { class: 'item-title normal', text: capital(r.text) }), r.why ? h('span', { class: 'item-sub', text: r.why }) : null,
        h('div', { class: 'review-actions' },
          button('Keep', { icon: 'check', kind: 'primary small', onclick: () => answer(r, true) }),
          button('Not right', { icon: 'close', kind: 'ghost small', onclick: () => answer(r, false) })))));
    rows.replaceChildren(...kept.map(r => h('div', { class: 'item fact' }, h('div', { class: 'item-row' },
      h('div', { class: 'item-main' }, h('span', { class: 'item-title normal', text: capital(r.text) }),
        r.why ? h('span', { class: 'item-sub wrap', text: r.why }) : null),
      button('History', { icon: 'history', iconOnly: true, kind: 'ghost', onclick: () => openHistory({ kind: 'personRelation', item: r.id, name: capital(r.text), place: where, onchange: reload }) }),
      button('Remove', { icon: 'delete', iconOnly: true, kind: 'ghost', onclick: async () => {
        if (await confirmDialog('Remove this?', `${name}: ${r.text}. Delta won’t suggest it again.`, { ok: 'Remove', danger: true })
          && await attempt("Couldn't remove it", () => engineApi('DELETE', `/people/relations/${r.id}`, undefined, where))) reload();
      } })))));
  };
  return { el: h('div', { class: 'person-part' }, h('h2', { class: 'section-title', text: 'Connections' }), waiting, rows, form), draw };
}

/**
 * How they communicate: five fields, each saved when you leave it. Delta fills what you haven't. Drawn again, a field you're in,
 * or with something typed that isn't saved (its save is on its way, or failed), keeps it.
 */
export function style(name, where) {
  let now = null, saving = 0;
  const marks = [];
  const save = async (body, says) => {
    saving++;
    try {
      const ok = await attempt("Couldn't save it", async () => { now = await engineApi('PUT', `/people/${encodeURIComponent(name)}/style`, body, where); });
      if (ok) { toast(says); show(); }
      return ok;
    } finally {
      saving--;
    }
  };
  const fields = STYLE.map(([key, label, hint, max]) => {
    const area = autogrow(h('textarea', { rows: 1, maxLength: max, placeholder: hint }));
    let filled = '', sending = null;  // what Delta has, as filled in here; what's being saved
    // On leaving it, not on "change": a browser forgets a change was made when the page is drawn again around the field.
    area.addEventListener('blur', async () => {
      const text = area.value.trim();
      if (!area.isConnected || text === filled || text === sending) return;
      sending = text;
      if (await save({ [key]: text }, text ? 'Saved. Delta won’t change it.' : 'Cleared. Delta fills it in when it notices.')) filled = text;
      if (sending === text) sending = null;
    });
    const yours = h('span', { class: 'yours', text: 'changed by you' });
    const release = button('Let Delta update it', { kind: 'ghost small', onclick: () => save({ release: [key] }, 'Delta may update it again.') });
    const box = field(label, area, { wide: true });
    box.querySelector('label').append(yours);
    marks.push(fill => {
      yours.hidden = release.hidden = !now?.userEdited.includes(key);
      const has = now?.[key] ?? '';
      if (!fill || document.activeElement === area || area.value.trim() !== filled) return;
      filled = has;
      if (area.value.trim() !== has) { area.value = has; area.dispatchEvent(new Event('input')); }
    });
    return h('div', { class: 'stack tight' }, box, release);
  });
  const show = (fill = false) => marks.forEach(mark => mark(fill));
  return {
    el: h('div', { class: 'person-part' },
      h('div', { class: 'person-part-head' }, h('h2', { class: 'section-title', text: 'How they communicate' }), historyButton({ kind: 'personStyle', item: name, name, place: where, onchange: () => reload() })),
      h('p', { class: 'hint', text: 'Used when Delta drafts a message to them. Delta fills this in from their messages; what you write yourself, it leaves alone.' }),
      h('div', { class: 'person-style' }, ...fields)),
    draw(value) { if (!saving) { now = value ?? now; show(true); } },
  };

  async function reload() {
    await attempt("Couldn't load it", async () => { now = await engineApi('GET', `/people/${encodeURIComponent(name)}/style`, undefined, where); show(true); });
  }
}
