// Shopping: Delta's shopping list, grouped by where you'd get each thing (a store you pinned it to, else the kind of store
// that sells it), with what you usually buy by now and what you bought lately (one click puts it back). The groups are worked
// out by Delta, so this page, the app and chat say the same thing. Type "2 lbs ground beef": the amount is read from it.
import { api, engineApi, chosenWorkspace, sharedWith, whereIs, ownPlace, workspacePicker, h, icon, button, toast, attempt, placeholder, age, SignedOut } from './ui.js';
import { historyButton } from './history.js';
import { hideState, hideItem, hideFrom } from './hide.js';

// mine: with the shared list, what's on the user's own, which only they see; until: what's shared again on a day, by its global id.
let els, data = null, mine = null, until = {}, editing = null;

const KIND_ICON = {
  store: 'place', grocery: 'shopping', general: 'shopping', hardware: 'home', pharmacy: 'good', pet: 'person', electronics: 'phone',
  sports: 'walk', toys: 'star', books: 'notebook', garden: 'weather', craft: 'edit', office: 'mail', other: 'more',
};

export function mount(section) {
  const input = h('input', { attrs: { placeholder: 'Add something: "2 lbs ground beef", "milk"', 'aria-label': 'Add to the shopping list', maxlength: '200', autocomplete: 'off' } });
  const form = h('form', { class: 'shopping-add', onsubmit: e => { e.preventDefault(); add(input); } },
    input, button('Add', { icon: 'add', kind: 'primary', type: 'submit' }));
  els = {
    head: h('header', { class: 'page-head' }, h('h1', { text: 'Shopping' })),
    form, input,
    list: h('div', { class: 'shopping-list' }),
    side: h('aside', { class: 'shopping-side' }),
    stores: h('datalist', { id: 'shopping-stores' }),
    // Whose list: each workspace keeps its own.
    picker: workspacePicker(() => { data = null; load(); }, true, 'shopping'),
  };
  els.head.append(els.picker);  // there even when the list can't load, to choose another
  section.append(els.head, form, h('div', { class: 'shopping-layout' }, els.list, els.side), els.stores);
}

export function show() {
  load();
}

async function load() {
  if (!data) placeholder(els.list, 'Loading…');
  try {
    data = await engineApi('GET', '/shopping');
    const own = sharedWith(data.in, 'shopping').length ? ownPlace() : null;
    [mine, until] = own && own !== data.in ? await Promise.all([
      engineApi('GET', '/shopping', undefined, own).catch(() => null),
      api('GET', '/hidden').then(all => Object.fromEntries(all.map(x => [x.gid, x.text])), () => ({}))]) : [null, {}];
    render();
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.list, `Couldn't load: ${e.message}`, 'bad');
  }
}

function render() {
  els.head.replaceChildren(h('h1', { text: 'Shopping' }), data.count ? h('span', { class: 'hint', text: `${data.count} on the list` }) : null, els.picker);
  els.stores.replaceChildren(...data.stores.map(s => h('option', { attrs: { value: s } })));

  els.list.replaceChildren(...(data.groups.length ? data.groups.map(group) : [h('p', { class: 'empty', text:
    'Nothing on the list. Add things here, in the app, or by telling Delta ("put milk on the list"). When you\'re at a store that sells something on it, Delta reminds you.' })]),
  ...(mine?.count ? [h('div', { class: 'shopping-group' },
    h('h2', { class: 'section-title' }, icon('person', 16), h('span', { text: 'Only you see these' })),
    h('div', { class: 'list' }, ...mine.groups.flatMap(g => g.items).map(i => row(i, mine.in))))] : []));

  const side = [];
  if (data.buyAgain.length) {
    side.push(h('div', { class: 'card' },
      h('h2', { text: 'Usually bought by now' }),
      h('div', { class: 'list' }, ...data.buyAgain.map(a => h('div', { class: 'again-row' },
        h('div', { class: 'item-main static' },
          h('span', { class: 'item-title normal', text: a.quantity ? `${a.name} (${a.quantity})` : a.name }),
          h('span', { class: 'item-sub', text: `About every ${a.everyDays} days · last ${a.daysSince} days ago${a.store ? ` · ${a.store}` : ''}` })),
        button(`Add ${a.name}`, { icon: 'add', iconOnly: true, kind: 'soft', onclick: () => again(a.key, a.name) }),
        button(`Not now: ${a.name}`, { icon: 'close', iconOnly: true, kind: 'ghost', onclick: () => dismiss(a) }))))));
  }
  if (data.recent.length) {
    side.push(h('div', { class: 'card' },
      h('h2', { text: 'Bought lately' }),
      h('div', { class: 'list' }, ...data.recent.map(r => h('div', { class: 'again-row' },
        h('div', { class: 'item-main static' },
          h('span', { class: 'item-title normal', text: r.text }),
          h('span', { class: 'item-sub', text: `${age(r.doneAt)}${r.store ? ` · ${r.store}` : ''}` })),
        button(`Add ${r.name} again`, { icon: 'add', iconOnly: true, kind: 'ghost', onclick: () => again(r.key, r.name) }))))));
  }
  els.side.replaceChildren(...side);
  els.side.hidden = side.length === 0;
}

function group(g) {
  return h('div', { class: 'shopping-group' },
    h('h2', { class: 'section-title' }, icon(KIND_ICON[g.kind] ?? 'shopping', 16), h('span', { text: g.title })),
    h('div', { class: 'list' }, ...g.items.map(i => row(i, data.in))));
}

const gidOf = (i, place) => `${place}:shopping:${i.id}`;

function row(i, place) {
  const open = editing === gidOf(i, place);
  const sub = [i.quantity, i.note, until[gidOf(i, place)], i.hidden ? whereIs(place, 'shopping', i.hidden) : null].filter(Boolean).join(' · ');
  return h('div', { class: `item${open ? ' open' : ''}` },
    h('div', { class: 'item-row' },
      h('button', { class: 'check', type: 'button', attrs: { 'aria-label': `Got ${i.name}`, title: 'Got it' }, onclick: () => setStatus(i, 'bought', place) }, icon('check', 16)),
      h('button', { class: 'item-main', type: 'button', attrs: { 'aria-expanded': String(open) }, onclick: () => { editing = open ? null : gidOf(i, place); render(); } },
        h('span', { class: 'item-title', text: i.name }),
        sub ? h('span', { class: 'item-sub', text: sub }) : null),
      i.store ? h('span', { class: 'chip', text: i.store }) : null),
    open ? editor(i, place) : null);
}

function editor(i, place) {
  const item = { gid: gidOf(i, place), name: i.name };
  const others = sharedWith(data.in, 'shopping');
  const moved = () => { editing = null; return load(); };
  const input = (value, label, extra = {}) => h('input', { value, attrs: { 'aria-label': label, maxlength: '200', ...extra } });
  const name = input(i.name, 'Name');
  const quantity = input(i.quantity, 'How much', { placeholder: '2 lbs, a dozen…' });
  const note = input(i.note, 'Note', { placeholder: 'the oat kind, for the party…' });
  const store = input(i.store, 'Store', { placeholder: 'Anywhere', list: 'shopping-stores' });
  const labelled = (text, control) => h('label', { class: 'field' }, h('span', { class: 'hint', text }), control);
  return h('form', { class: 'editor', onsubmit: async e => {
    e.preventDefault();
    if (!name.value.trim()) { toast('It needs a name.'); return; }
    if (await attempt("Couldn't save it", () => engineApi('PUT', `/shopping/${i.id}`, {
      name: name.value.trim(), quantity: quantity.value.trim(), note: note.value.trim(), store: store.value.trim(),
    }, place))) { editing = null; load(); }
  } },
  h('div', { class: 'shopping-fields' }, labelled('Name', name), labelled('How much', quantity), labelled('Note', note), labelled('Only from', store)),
  h('div', { class: 'editor-foot' },
    button('Save', { icon: 'check', kind: 'primary', type: 'submit' }),
    chosenWorkspace(true) ? historyButton({ kind: 'shopping', item: i.id, name: i.name, place, onchange: load }) : null,
    !others.length ? null : place === data.in
      ? button(i.hidden ? 'Change who sees it…' : hideFrom(others), { icon: i.hidden ? 'people' : 'close', kind: 'ghost', onclick: async () => {
        const state = await hideState(item.gid);
        if (!state) toast('You can’t hide this one.');
        else if (state.text && !state.mine) toast(`${state.text}. Only whoever hid it can change that.`);
        else hideItem(state, item, moved);
      } })
      : button('Put it on the shared list', { icon: 'people', kind: 'ghost', onclick: async () => {
        if (await attempt("Couldn't share it", () => api('POST', `/hidden/${encodeURIComponent(item.gid)}`, { show: true }))) { toast('Everyone at home sees it now.'); await moved(); }
      } }),
    button('Take it off', { icon: 'delete', kind: 'ghost', onclick: () => setStatus(i, 'removed', place) })));
}

async function add(input) {
  const name = input.value.trim();
  if (!name) return;
  let r;
  if (await attempt("Couldn't add it", async () => { r = await engineApi('POST', '/shopping', { name }); })) {
    input.value = '';
    toast(r.merged ? `${r.item.name} was on the list already: updated.` : `Added ${r.item.text}.`);
    load();
  }
}

async function setStatus(i, status, place) {
  if (await attempt("Couldn't save that", () => engineApi('POST', `/shopping/${i.id}/status`, { status }, place))) {
    editing = null;
    toast(status === 'bought' ? `Got ${i.name}.` : `Took ${i.name} off.`, {
      action: 'Undo', onAction: async () => { if (await attempt("Couldn't undo", () => engineApi('POST', `/shopping/${i.id}/status`, { status: 'open' }, place))) load(); },
    });
    load();
  }
}

async function again(key, name) {
  if (await attempt("Couldn't add it", () => engineApi('POST', '/shopping/again', { key }))) {
    toast(`Added ${name}.`);
    load();
  }
}

async function dismiss(a) {
  if (await attempt("Couldn't save that", () => engineApi('POST', '/shopping/dismiss', { key: a.key, days: a.everyDays }))) load();
}
