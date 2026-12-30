// Money: the cash plan, the cards and their promotions, what's coming, what Delta noticed about money, and what recurs.
// From Monarch (synced daily) and the cards' emails; card terms Monarch doesn't have are edited here (or told to Delta in chat).
import { api, engineApi, askSharing, whereIs, workspacePicker, chosenWorkspace, workspaceTitle, h, button, toast, attempt, dialog, correctInsight, talkAbout, reactToInsight, field, day, placeholder, whileSaving, SignedOut } from './ui.js';

let els;

const money = v => v == null ? '—' : Math.abs(v) >= 100 ? `${v < 0 ? '-' : ''}$${Math.round(Math.abs(v)).toLocaleString()}` : `${v < 0 ? '-' : ''}$${Math.abs(v).toFixed(2)}`;
const exact = v => `${v < 0 ? '-' : ''}$${Math.abs(v).toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;
const date = d => d ? day(`${d}T12:00:00`) : '';
const longDate = d => d ? new Date(`${d}T12:00:00`).toLocaleDateString(undefined, { month: 'short', day: 'numeric', year: 'numeric' }) : '';
const daysUntil = d => Math.round((new Date(`${d}T12:00:00`) - new Date(new Date().toDateString())) / 86400000);
const PROMO = { intro: 'Intro rate', balanceTransfer: 'Balance transfer', deferredInterest: 'Deferred interest' };
const SEVERITY = { urgent: 'Today', soon: 'This week', fyi: 'FYI' };

function row(title, sub, trailing) {
  return h('div', { class: 'item fact' }, h('div', { class: 'item-row' },
    h('div', { class: 'item-main' }, h('span', { class: 'item-title normal', text: title }), sub ? h('span', { class: 'item-sub wrap', text: sub }) : null),
    trailing ?? null));
}

export function mount(section) {
  els = {
    overview: h('div', { class: 'cash-plan' }),
    promos: h('div', { class: 'money-section' }),
    cards: h('div', { class: 'money-section' }),
    noticed: h('div', { class: 'money-section' }),
    coming: h('div', { class: 'money-section' }),
    recurring: h('div', { class: 'money-section' }),
    foot: h('p', { class: 'hint' }),
  };
  // The cash plan, cards and spending are a workspace's (its Monarch, its cards' emails); what Delta noticed is everyone's.
  section.append(h('header', { class: 'page-head' }, h('h1', { text: 'Money' }), workspacePicker(load, false, 'money')),
    els.overview, els.promos, els.cards, els.noticed, els.coming, els.recurring, els.foot);
}

export function show() { load(); }

async function load() {
  let plan = null;
  try {
    plan = await engineApi('GET', '/cashplan');
  } catch (e) {
    if (e instanceof SignedOut) return;
  }
  if (!plan) {
    placeholder(els.overview, `Connect Monarch${chosenWorkspace() ? ` to ${workspaceTitle(chosenWorkspace())}` : ''} (Settings) for the cash plan, your cards and their promotions.`);
    for (const k of ['promos', 'cards', 'coming']) els[k].replaceChildren();
  } else {
    renderOverview(plan);
    renderPromos(plan);
    renderCards(plan);
    renderComing(plan);
  }
  loadNoticed();
  loadRecurring();
}

// ---- overview: what's free now, and what's left (or short) each month -----------------------------------------

function renderOverview(p) {
  const accounts = p.spending.map(a => a.name).join(' and ');
  const known = p.cards.filter(c => c.apr != null);
  const interest = known.reduce((s, c) => s + c.owed * c.apr / 1200, 0);
  const tiles = [
    ['Free for the cards now', exact(p.free), 'good'],
    p.monthlyLeft != null ? [p.monthlyLeft < 0 ? 'Short each month' : 'Left each month', exact(Math.abs(p.monthlyLeft)), p.monthlyLeft < 0 ? 'warn' : 'good'] : null,
    ['Owed on the cards', exact(p.cardsOwed), ''],
    ['Interest a month now', `about ${money(interest)}`, ''],
  ].filter(Boolean);
  els.overview.replaceChildren(
    h('div', { class: 'money-tiles' }, ...tiles.map(([label, value, tone]) =>
      h('div', { class: 'money-tile' }, h('span', { class: `money-value${tone ? ` tone-${tone}` : ''}`, text: value }), h('span', { class: 'item-sub', text: label })))),
    h('div', { class: 'cash-summary' },
      h('p', { class: 'item-sub wrap', text: `Keep ${exact(p.reserve)} in ${accounts} (${exact(p.cash)} now) for what’s due through ${date(p.until)}: `
        + `with paychecks, bills and card payments on their days it gets as low as ${exact(p.low)} on ${date(p.lowDay)}, and ${exact(p.cushion)} stays as a cushion.` }),
      p.lately ? h('p', { class: `item-sub wrap${p.monthlyLeft < 0 ? ' tone-warn' : ''}`, text: p.lately }) : null));
}

// ---- promotions: when each ends, what it costs after, what's left on it then --------------------------------------

function renderPromos(p) {
  const promos = p.cards.filter(c => c.promoEnds).sort((a, b) => a.promoEnds.localeCompare(b.promoEnds));
  if (!promos.length) { els.promos.replaceChildren(); return; }
  els.promos.replaceChildren(
    h('h2', { class: 'section-title', text: 'Promotions ending' }),
    h('ol', { class: 'promo-line' }, ...promos.map(c => {
      const days = daysUntil(c.promoEnds);
      const left = c.rateKnown && c.leftAtEnd != null ? c.leftAtEnd : (c.promoBalance ?? c.owed);
      const after = c.aprAfter != null ? left * c.aprAfter / 1200 : null;
      return h('li', { class: `promo-stop${days <= 30 ? ' tone-bad' : days <= 90 ? ' tone-warn' : ''}` },
        h('span', { class: 'promo-date', text: longDate(c.promoEnds) }),
        h('span', { class: 'item-title normal', text: `${c.name}` }),
        h('span', { class: 'item-sub wrap', text: [
          `${PROMO[c.promoKind] ?? 'Promotion'} ${c.apr ?? 0}% → ${c.aprAfter != null ? `${c.aprAfter}%` : 'rate unknown'}`,
          days >= 0 ? `in ${days} day${days === 1 ? '' : 's'}` : 'ended',
          left > 0 ? `${exact(left)} still on it then at this pace${after != null ? `, about ${money(after)} a month in interest after` : ''}` : 'paid off before it ends at this pace',
          c.toClear ? `${exact(c.toClear)} a month clears it in time` : '',
        ].filter(Boolean).join(' · ') }));
    })));
}

// ---- the cards: what to pay, terms, and the editor --------------------------------------------------------------

function renderCards(p) {
  els.cards.replaceChildren(
    h('h2', { class: 'section-title', text: 'Cards · where the money saves the most interest' }),
    h('div', { class: 'list facts' }, ...p.cards.map(c => row(
      `${c.name}: owes ${exact(c.owed)}`,
      [c.institution, c.apr != null ? `${c.apr}% APR` : 'rate unknown', c.dueDay ? `due on the ${dayWords(c.dueDay)}` : '', c.due > 0 ? `${exact(c.due)} already due` : '', c.note || ''].filter(Boolean).join(' · '),
      h('div', { class: 'row-actions' },
        c.pay > 0 ? h('span', { class: 'chip tone-good', text: `pay ${exact(c.pay)}` }) : null,
        button('Terms', { icon: 'edit', kind: 'ghost small', onclick: () => editTerms(c) }))))),
    ...p.unknown.map(u => h('p', { class: 'hint', text: `Also due: ${u.issuer} on ${date(u.due)}, amount not in the email.` })));
  els.foot.textContent = p.setAside.length
    ? `Not counted in the plan: ${p.setAside.filter(a => a.balance !== 0).map(a => `${a.name} ${exact(a.balance)}`).join(', ')}. From Monarch and the cards’ emails. A plan, not financial advice.`
    : 'From Monarch and the cards’ emails. A plan, not financial advice.';
}

/** A due day in words: "14th", "last day of the month" for 31. */
function dayWords(day) {
  if (day >= 31) return 'last day of the month';
  const s = [11, 12, 13].includes(day % 100) ? 'th' : ({ 1: 'st', 2: 'nd', 3: 'rd' })[day % 10] || 'th';
  return `${day}${s}`;
}

/** A card's rate, promotion and due day, as Delta should know them (what Monarch doesn't have), and whether it's paid in full. */
async function editTerms(c) {
  // Saved under the terms it already has, else the card's own name ("Market Juniper Visa": its bank, Harbor, has two cards).
  const name = c.terms ?? c.name.replace(/\s*\(\.\.\.\d+\)\s*$/, '').replace(/[®™]/g, '').trim();
  const num = (v, step = '0.01') => h('input', { type: 'number', step, min: '0', value: v ?? '' });
  const apr = num(c.aprAfter ?? c.apr);
  const promoApr = num(c.promoEnds ? c.apr : null);
  const ends = h('input', { type: 'date', value: c.promoEnds ?? '' });
  const kind = h('select', {}, ...[['', 'No promotion'], ['intro', 'Intro rate'], ['balanceTransfer', 'Balance transfer'], ['deferredInterest', 'Deferred interest']]
    .map(([v, label]) => h('option', { value: v, text: label, selected: (c.promoKind ?? '') === v })));
  const balance = num(c.promoEnds && c.promoBalance != null && Math.abs(c.promoBalance - c.owed) > 0.005 ? c.promoBalance : null);
  const value = el => el.value === '' ? null : Number(el.value);
  const full = h('input', { type: 'checkbox', checked: !!c.payInFull });
  const dueDay = h('input', { type: 'number', step: '1', min: '1', max: '31', value: c.dueDay ?? '' });
  const promoFields = h('div', { class: 'money-form' }, field('Promotion', kind), field('Promotion rate (%)', promoApr), field('Promotion ends', ends),
    field('On how much of the balance', balance, { hint: 'Leave empty for all of it.', wide: true }));
  await dialog({
    title: `${c.name}: terms`,
    body: [
      h('p', { class: 'hint', text: 'What Monarch doesn’t have. The plan weighs each card by its rate month by month: a promotion’s rate until it ends, then the rate after.' }),
      h('label', { class: 'written-down' }, full, ' Paid in full every month'),
      h('p', { class: 'hint', text: 'Its whole balance is a bill on its due date, and the plan puts no extra on it.' }),
      h('div', { class: 'money-form' }, field('Regular rate (APR %)', apr, { hint: 'After any promotion ends.' }),
        field('Due on day', dueDay, { hint: 'Of each month (31: its last day). Learned from its bill emails; change it if it’s wrong.' })),
      promoFields,
    ],
    left: c.terms ? [{ label: 'Forget', kind: 'ghost', icon: 'delete', onclick: async () => {
      if (await attempt("Couldn't remove it", () => engineApi('DELETE', `/cards/${encodeURIComponent(c.accountId || c.terms)}`))) { toast('Forgotten.'); load(); return true; }
      return false;
    } }] : [],
    actions: [
      { label: 'Cancel', kind: 'ghost', onclick: () => true },
      { label: 'Save', kind: 'primary', onclick: async () => {
        const promo = kind.value || null;
        if (promo && !ends.value) { toast('When does the promotion end?'); return false; }
        const day = value(dueDay);
        if (day != null && (!Number.isInteger(day) || day < 1 || day > 31)) { toast('The due day is a day of the month, 1 to 31.'); return false; }
        const body = {
          card: name, accountId: c.accountId || null, apr: value(apr), paidInFull: full.checked, dueDay: day,
          promoApr: promo ? (value(promoApr) ?? 0) : null, promoEnds: promo ? ends.value : null, promoKind: promo, promoBalance: promo ? value(balance) : null,
        };
        if (await attempt("Couldn't save it", () => engineApi('PUT', '/cards', body))) { toast('Saved. The plan is updated.'); load(); return true; }
        return false;
      } },
    ],
  });
}

// ---- what's coming over the next weeks ---------------------------------------------------------------------------

function renderComing(p) {
  els.coming.replaceChildren(
    h('h2', { class: 'section-title', text: `Coming up through ${date(p.until)}` }),
    h('div', { class: 'list facts' }, ...p.flows.map(f => row(`${date(f.day)}: ${f.what}`,
      [f.kind === 'card' ? 'card payment' : f.account, f.day === p.lowDay ? 'the low point' : ''].filter(Boolean).join(' · '),
      h('span', { class: `chip tone-${f.amount > 0 ? 'good' : 'info'}`, text: exact(f.amount) })))));
}

// ---- what Delta noticed about money ------------------------------------------------------------------------------

async function loadNoticed() {
  let items;
  try {
    [items] = await Promise.all([api('GET', '/insights?kinds=finance,money,budget,cashPlan'), askSharing()]);
  } catch {
    els.noticed.replaceChildren();
    return;
  }
  const react = async (i, action, done) => {
    if (await attempt("Couldn't save that", () => reactToInsight(i, action))) { toast(done); loadNoticed(); }
  };
  els.noticed.replaceChildren(...(items.length ? [
    h('h2', { class: 'section-title', text: 'Delta noticed' }),
    ...items.map(i => h('article', { class: `review-item noticed-${i.severity}` },
      h('span', { class: `chip${i.severity === 'urgent' ? ' tone-bad' : i.severity === 'soon' ? ' tone-warn' : ''}`, text: [i.workspace ? whereIs(i.workspace, i.area) : '', SEVERITY[i.severity], i.when, i.pending ? 'saving…' : ''].filter(Boolean).join(' · ') }),
      i.link ? h('a', { class: 'item-title normal', href: i.link, target: '_blank', rel: 'noopener', text: i.title }) : h('span', { class: 'item-title normal', text: i.title }),
      h('span', { class: 'item-sub wrap', text: i.detail }),
      h('div', { class: 'review-actions' },
        button('Done', { icon: 'check', kind: 'primary small', onclick: () => react(i, 'done', 'Marked done.') }),
        button(i.reaction === 'useful' ? 'Useful ✓' : 'Useful', { icon: 'good', kind: 'ghost small', onclick: () => react(i, 'useful', 'Thanks. Delta will keep these coming.') }),
        button(i.reaction === 'notUseful' ? 'Not useful ✓' : 'Not useful', { icon: 'block', kind: 'ghost small', onclick: () => react(i, 'notUseful', 'Got it. Fewer like this.') }),
        button('Dismiss', { icon: 'close', kind: 'ghost small', onclick: () => react(i, 'dismiss', 'Dismissed.') }),
        i.correctable ? button('Correct', { icon: 'edit', kind: 'ghost small', onclick: async () => { if (await correctInsight(i)) setTimeout(() => loadNoticed(), 45000); } }) : null,
        i.id != null || i.gid ? button('Talk about it', { icon: 'chat', kind: 'ghost small', onclick: async () => { if (await talkAbout(i)) loadNoticed(); } }) : null))),
  ] : []));
  whileSaving('money-noticed', items, loadNoticed, els.noticed);
}

// ---- what recurs ---------------------------------------------------------------------------------------------------

async function loadRecurring() {
  let s;
  try {
    s = await engineApi('GET', '/spending');
  } catch (e) {
    if (!(e instanceof SignedOut)) placeholder(els.recurring, `Couldn't load: ${e.message}`, 'bad');
    return;
  }
  const hint = s.source === 'monarch'
    ? 'What you pay regularly, worked out from your accounts’ transactions (synced daily). Delta flags price increases, bills that come in high, possible double charges and budget categories going over.'
    : 'What you pay regularly, worked out from bill, receipt and payment emails over the last six months. Delta flags price increases and gives a month’s notice before bigger renewals.';
  if (s.items.length === 0) { placeholder(els.recurring, 'Nothing yet. This fills in as Delta reads bill, receipt and payment emails.'); return; }
  const groups = [['subscription', 'Subscriptions', s.monthly.subscriptions], ['bill', 'Bills', s.monthly.bills], ['payment', 'Payments (rent, loans, cards)', s.monthly.payments]];
  const every = e => ({ monthly: 'a month', yearly: 'a year', weekly: 'a week' })[e] ?? (e || 'how often isn’t clear yet');
  els.recurring.replaceChildren(h('h2', { class: 'section-title', text: 'What recurs' }), h('p', { class: 'hint', text: hint }), ...groups.flatMap(([key, title, total]) => {
    const items = s.items.filter(i => i.category === key);
    if (!items.length) return [];
    return [
      h('h3', { class: 'money-group', text: `${title} · about ${money(total)} a month` }),
      h('div', { class: 'list facts' }, ...items.map(i => row(`${i.payee}: ${money(i.amount)} ${every(i.every)}`, [
        i.monthly != null && i.every !== 'monthly' ? `about ${money(i.monthly)} a month` : '',
        i.yearly != null ? `${money(i.yearly)} a year` : '',
        i.next ? `next ${date(i.next)}` : '',
        i.change ? `was ${money(i.change.from)} until ${day(i.change.when)}` : '',
      ].filter(Boolean).join(' · ')))),
    ];
  }));
}
