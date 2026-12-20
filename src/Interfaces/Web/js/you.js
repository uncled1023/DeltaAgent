// About you (docs/data.md, "Facts: typed models"): your names, time zone, email and postal addresses and post office, as
// Delta keeps them in its database and sends to your workspaces. What you set here is yours: confirmed, and nothing Delta
// learns overwrites it.
import { api, h, button, attempt, dialog, field, day, placeholder } from './ui.js';

let root;
const card = (title, ...children) => h('section', { class: 'card' }, h('h2', { text: title }), ...children);
const ROLES = [['home', 'Home', 'Where you live.'], ['mailing', 'Mailing', 'Where your mail goes (your PO box, if you have one).'],
  ['shipping', 'Shipping', 'Where packages should be sent.']];
const KINDS = [['street', 'A street address'], ['poBox', 'A PO box'], ['streetAddressedBox', "Your box, at the post office's street"]];

export function mount(section) { root = section; }

export async function show() {
  placeholder(root, 'Loading…');
  try { draw(await api('GET', '/you')); } catch (e) { placeholder(root, e.message, 'bad'); }
}

/** One line of an address, as Delta writes it (PostalAddress.ToString). */
export function line(a) {
  if (!a) return '';
  const first = a.kind === 'poBox' ? `PO Box ${a.box}` : [a.street, a.unit].filter(Boolean).join(' ');
  return [first, a.city, [a.state, a.zip].filter(Boolean).join(' '), a.country && a.country !== 'US' ? a.country : ''].filter(Boolean).join(', ');
}

/** Where a fact came from, in words. */
function from(src) {
  if (!src) return 'Not known yet.';
  const when = src.learned ? ` ${day(src.learned)}` : '';
  const said = src.source === 'you' ? `Set by you${when}` : src.source === 'setup' ? 'From your setup'
    : src.source.startsWith('suggested:') ? `You said yes${when}` : `Learned from ${src.source}${when}`;
  return src.confirmed ? `${said}.` : `${said}. Not confirmed yet.`;
}
const yours = (src, field) => !!src?.yourFields?.includes(field) && src.source !== 'setup';

function draw({ you, sources, asking = [] }) {
  root.replaceChildren(...[asking.length ? asks(asking) : null,
    h('div', { class: 'card-grid' }, names(you, sources.you), addresses(you, sources), postOffice(you, sources), emails(you, sources))].filter(Boolean));
}

// ---- asking: details Delta isn't sure of, kept only on your yes (docs/data.md, "Asking") ----

const ADDRESS_KINDS = { home: 'Home', mailing: 'Mailing', shipping: 'Shipping' };
const answer = (q, body) => save(body.answer === 'keep' ? "Couldn't keep it" : "Couldn't turn it down", 'POST', `/you/asking/${q.id}`, body);

function asks(asking) {
  return card('Delta asks',
    h('p', { class: 'hint', text: 'What Delta picked up about you and isn’t sure of. Nothing here is used until you say yes.' }),
    h('div', { class: 'rows' }, ...asking.map(q => h('div', { class: 'row' },
      h('div', { class: 'text' }, h('div', { class: 'title', text: q.text }), q.why ? h('div', { class: 'sub', text: q.why }) : null),
      h('div', { class: 'actions' },
        button('Yes', { icon: 'check', kind: 'primary small', onclick: () => answer(q, { answer: 'keep' }) }),
        button('Edit', { icon: 'edit', kind: 'soft small', onclick: () => editAsked(q) }),
        button('No', { icon: 'close', kind: 'soft small', onclick: () => answer(q, { answer: 'turnDown' }) }))))));
}

/** A question's answer, changed before keeping it: an address in its parts, anything else on one line (its button doesn't wait on the dialog). */
function editAsked(q) {
  const kind = q.detail.kind;
  if (ADDRESS_KINDS[kind]) {
    const fields = addressFields(q.detail.address);
    dialog({
      title: `${ADDRESS_KINDS[kind]} address`, body: [fields.node],
      actions: [{ label: 'Cancel', kind: 'soft' }, {
        label: 'Keep', kind: 'primary', onclick: async close => {
          const address = fields.value();
          if (address && await answer(q, { answer: 'keep', detail: { kind, address } })) close();
          return false;
        },
      }],
    });
    return;
  }
  const text = h('input', { value: q.line, attrs: { maxlength: 400 } });
  const hint = { nickname: 'The name you go by.', email: 'The email address.', postOffice: 'Its name, then its address: Ridgeview Post Office, 410 Maple Dr, Ridgeview, CO 80000',
    carriersDeliver: 'yes or no' }[kind];
  dialog({
    title: q.text, body: [field('As it should be', text, { hint })],
    actions: [{ label: 'Cancel', kind: 'soft' }, {
      label: 'Keep', kind: 'primary', onclick: async close => {
        if (await answer(q, { answer: 'keep', text: text.value.trim() })) close();
        return false;
      },
    }],
  });
}

const save = (what, method, path, body) => attempt(what, async () => draw(await api(method, path, body)));

function names(you, src) {
  const name = h('input', { value: you.name === 'the user' ? '' : you.name, attrs: { autocomplete: 'given-name', maxlength: 100 } });
  const full = h('input', { value: you.fullName, attrs: { autocomplete: 'name', maxlength: 200 } });
  const nicks = h('input', { value: you.nicknames.join(', '), attrs: { placeholder: 'Jay, J' } });
  const zones = h('datalist', { id: 'you-zones' }, ...(Intl.supportedValuesOf?.('timeZone') ?? []).map(z => h('option', { attrs: { value: z } })));
  const zone = h('input', { value: you.timeZone, attrs: { list: 'you-zones', placeholder: 'America/Denver' } });
  return card('Who you are',
    h('p', { class: 'hint', text: 'How Delta addresses you, and every name that means you in mail, texts and meeting notes.' }),
    field('Name', name, { yours: yours(src, 'Name') }),
    field('Full name', full, { yours: yours(src, 'FullName') }),
    field('Nicknames', nicks, { hint: 'Others you go by, separated by commas.', yours: yours(src, 'Nicknames') }),
    field('Time zone', zone, { yours: yours(src, 'TimeZone') }), zones,
    h('p', { class: 'hint', text: from(src) }),
    h('div', {}, button('Save', { icon: 'check', kind: 'primary', onclick: () => save("Couldn't save", 'PUT', '/you', {
      name: name.value, fullName: full.value, nicknames: nicks.value.split(',').map(s => s.trim()).filter(Boolean), timeZone: zone.value,
    }) })));
}

function addresses(you, sources) {
  return card('Your addresses',
    h('p', { class: 'hint', text: 'Your workspaces get these too: they flag a package sent somewhere it won’t arrive.' }),
    h('div', { class: 'rows' }, ...ROLES.map(([role, title, what]) => {
      const a = you[role];
      return h('div', { class: 'row' },
        h('div', { class: 'text' }, h('div', { class: 'title', text: title }),
          h('div', { class: 'sub', text: a ? line(a) : what }), a ? h('div', { class: 'sub', text: from(sources[role]) }) : null),
        h('div', { class: 'actions' },
          button(a ? 'Edit' : 'Add', { icon: a ? 'edit' : 'add', kind: 'soft small', onclick: () => editAddress(role, title, a) }),
          a ? button('Remove', { icon: 'delete', kind: 'soft small', iconOnly: true, onclick: () => save("Couldn't remove it", 'DELETE', `/you/addresses/${role}`) }) : null));
    })));
}

/** An address's parts, to fill in (or paste on one line); value() is the address, or null with nothing in it. */
function addressFields(a) {
  const input = (value, attrs = {}) => h('input', { value: value ?? '', attrs });
  const f = {
    kind: h('select', {}, ...KINDS.map(([k, label]) => h('option', { attrs: { value: k, selected: (a?.kind ?? 'street') === k ? '' : null }, text: label }))),
    street: input(a?.street, { autocomplete: 'address-line1', placeholder: '410 Maple Dr' }),
    unit: input(a?.unit, { placeholder: '#118, Apt 2' }),
    box: input(a?.box, { placeholder: '118' }),
    city: input(a?.city, { autocomplete: 'address-level2' }),
    state: input(a?.state, { autocomplete: 'address-level1', maxlength: 50 }),
    zip: input(a?.zip, { autocomplete: 'postal-code', maxlength: 20 }),
  };
  const paste = input('', { placeholder: 'Or paste it on one line: PO Box 118, Ridgeview, CO 80000' });
  const fill = button('Fill in', { kind: 'soft small', onclick: () => attempt("Couldn't read it", async () => {
    const got = await api('POST', '/you/addresses/parse', { text: paste.value });
    for (const k of Object.keys(f)) f[k].value = got[k] ?? '';
  }) });
  const shown = () => {
    const kind = f.kind.value;
    f.street.closest('.field').hidden = kind === 'poBox';
    f.unit.closest('.field').hidden = kind !== 'street';
    f.box.closest('.field').hidden = kind === 'street';
  };
  f.kind.addEventListener('change', shown);
  const node = h('div', { class: 'stack' }, h('div', { class: 'field-row paste-line' }, paste, fill), field('Kind', f.kind), field('Street', f.street),
    field('After the street', f.unit), field('Box number', f.box), field('Town or city', f.city), field('State', f.state), field('ZIP code', f.zip));
  queueMicrotask(shown);
  return {
    node,
    value: () => {
      const v = Object.fromEntries(Object.entries(f).map(([k, el]) => [k, el.value.trim()]));
      if (![v.street, v.unit, v.box, v.city, v.zip].some(Boolean)) return null;
      if (v.kind === 'poBox') { v.street = ''; v.unit = ''; }
      if (v.kind === 'streetAddressedBox') v.unit = `#${v.box}`;
      if (v.kind === 'street') v.box = v.unit.startsWith('#') ? v.unit.slice(1).trim() : '';
      return { ...v, state: v.state.toUpperCase(), country: 'US' };
    },
  };
}

function editAddress(role, title, a) {
  const fields = addressFields(a);
  dialog({
    title: `${title} address`, body: [fields.node],
    actions: [{ label: 'Cancel', kind: 'soft' }, {
      label: 'Save', kind: 'primary', onclick: async close => {
        const value = fields.value();
        const ok = await (value ? save("Couldn't save", 'PUT', `/you/addresses/${role}`, value) : save("Couldn't remove it", 'DELETE', `/you/addresses/${role}`));
        if (ok) close();
        return false;
      },
    }],
  });
}

function postOffice(you, sources) {
  const po = you.postOffice;
  const name = h('input', { value: po?.name ?? '', attrs: { placeholder: 'Ridgeview Post Office' } });
  const at = addressFields(po?.address ?? { kind: 'street' });
  const carriers = h('input', { attrs: { type: 'checkbox', checked: you.carriersDeliverToBox ? '' : null } });
  return card('Your post office',
    h('p', { class: 'hint', text: 'Where your PO box is: for directions, and packages waiting to be picked up.' }),
    field('Name', name), h('details', { class: 'disclosure', attrs: { open: po?.address ? null : '' } }, h('summary', { text: po?.address ? line(po.address) : 'Its address' }), at.node),
    h('label', { class: 'written-down' }, carriers, ' UPS and FedEx deliver to my box (street addressing)'),
    h('p', { class: 'hint', text: from(sources.postOffice) }),
    h('div', {}, button('Save', { icon: 'check', kind: 'primary', onclick: () =>
      save("Couldn't save", 'PUT', '/you/post-office', { name: name.value, address: at.value(), carriersDeliver: carriers.checked }) })));
}

function emails(you, sources) {
  const add = h('input', { attrs: { type: 'email', placeholder: 'you@example.com', autocomplete: 'email' } });
  return card('Your email addresses',
    h('p', { class: 'hint', text: 'Besides the mailboxes your workspaces read: mail from these is yours, and mail to them isn’t waiting on someone else.' }),
    h('div', { class: 'rows' }, ...you.emails.map(e => h('div', { class: 'row' },
      h('div', { class: 'text' }, h('div', { class: 'title', text: e }), h('div', { class: 'sub', text: from(sources[e]) })),
      button('Remove', { icon: 'delete', kind: 'soft small', iconOnly: true, onclick: () => save("Couldn't remove it", 'DELETE', `/you/emails/${encodeURIComponent(e)}`) })))),
    h('div', { class: 'field-row paste-line' }, add, button('Add', { icon: 'add', kind: 'soft', onclick: () => save("Couldn't add it", 'POST', '/you/emails', { address: add.value }) })));
}
