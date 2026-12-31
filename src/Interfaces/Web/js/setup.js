// The setup guide (docs/orchestrator.md, "First-time setup"): opened after the account is made, and from Settings. Each
// step is read from what's really there (/setup/progress), so it shows what's left in any order, and checks again while open.
import { api, h, icon, button, toast, attempt, field, workspaceTitle, SignedOut } from './ui.js';
import * as seal from './seal.js';

let section, list, intro, poll;

/** Shown inside Settings (its sidebar and heading are Settings'). */
export function mount(s) {
  section = s;
  list = h('div', { class: 'guide' });
  intro = h('p', { class: 'hint' });
  section.append(h('div', { class: 'stack' }, intro, list));
}

export function show() {
  clearInterval(poll);
  refresh();
  poll = setInterval(() => { if (!document.hidden) refresh(); }, 5000);  // Settings calls hide() when it's left
}

export function hide() { clearInterval(poll); poll = 0; }

let busy = false;
async function refresh() {
  if (busy || document.activeElement?.closest?.('.guide input')) return;  // not while the key is being typed
  busy = true;
  try {
    const [p, st] = await Promise.all([api('GET', '/setup/progress'), seal.status().catch(() => null)]);
    draw(p, !!st?.approved);
  } catch (e) {
    if (!(e instanceof SignedOut)) list.replaceChildren(h('p', { class: 'empty bad', text: `Couldn't ask Delta: ${e.message}` }));
  } finally {
    busy = false;
  }
}

function draw(p, browserApproved) {
  intro.textContent = p.runsInstall ? 'Delta itself keeps no data: it asks your workspaces. Personal is the first, on this server. Each step below checks itself.'
    : 'This Delta is yours: nobody else on this server sees your chats or what it learns. Each step below checks itself.';
  const steps = p.runsInstall ? installSteps(p, browserApproved) : personSteps(p, browserApproved);
  const left = steps.filter(s => !s.done && !s.optional).length;
  list.replaceChildren(h('div', { class: 'card' }, h('div', { class: 'rows' }, steps.map(s => s.node))),
    h('div', { class: 'guide-end' },
      h('p', { class: 'hint', text: left ? `${left} step${left === 1 ? '' : 's'} left. You can leave and come back: Settings → Set up guide.` : 'Done.' }),
      h('a', { class: `btn ${left ? 'soft' : 'primary'}`, href: '#today', text: left ? 'Later: go to Today' : 'Go to Today' })));
}

const phoneStep = p => step(p.phone && p.phoneApproved, 'Your phone',
  p.phone ? 'In the app: Settings → Devices and encryption → Set up. Write down the recovery key it shows; it’s the only way back if you lose every device.'
    : 'Pair the Delta app: make a code under Devices, and type it in the app.',
  link('Devices', '#settings/devices'));

/** Someone else's on this server: the server and its model key are whoever runs it's to set up. A workspace of their own is for what's only theirs. */
const personSteps = (p, browserApproved) => [
  step(p.nameKnown, 'About you', 'Your name and the others you go by, your time zone and addresses, so Delta knows who it’s talking to.', link('About you', '#settings/you')),
  phoneStep(p),
  step(browserApproved, 'This browser', 'Under Devices → Encryption, add this browser, then approve it on the phone.', link('Devices', '#settings/devices')),
  ...(p.deltaKey ? [] : [step(false, 'Delta’s model key', 'Whoever runs this server adds it: Delta can’t think without one. Ask them.', null)]),
  ...ownWorkspace(p, browserApproved),
];

/** For their own mail and calendars. What the house shares needs none of it. */
function ownWorkspace(p, browserApproved) {
  const ws = p.personal, title = workspaceTitle(ws.name), page = `#settings/workspace/${encodeURIComponent(ws.name)}`;
  const steps = [step(ws.exists && ws.approved, `${title}, for your own mail and calendars (optional)`,
    !ws.exists ? (p.host ? `A private place on this server that only your Delta reads. What the house shares works without it.` : 'It needs Delta Host, which isn’t running here. Ask whoever runs this server.')
      : !ws.approved ? 'It’s here. Open it, check its fingerprint matches, and approve it.' : 'Here and approved.',
    !ws.exists && p.host ? createButton(ws.name, browserApproved) : ws.exists && !ws.approved ? link('Open it', page) : null, true)];
  if (ws.exists && ws.approved) {
    steps.push(step(ws.open, `Open ${title} to Delta`, ws.open ? 'Open: your Delta sees it in full.'
      : 'On its Privacy tab, Open or Sealed: “Open: Delta sees everything”, then Save. Until then your Delta gets only cleaned answers from it.', link('Open it', `${page}/privacy`), true));
    steps.push(step(ws.running, 'Your mail and calendars', ws.running ? 'It’s reading.' : 'On its page, Add a connector: your mailbox, your Google Calendar or a calendar’s address.', link('Open it', page), true));
  }
  return steps;
}

function installSteps(p, browserApproved) {
  const ws = p.personal, title = workspaceTitle(ws.name);
  return [
    phoneStep(p),
    step(browserApproved, 'This browser',
      'Under Devices → Encryption, add this browser, then approve it on the phone. Then it can approve workspaces and ask Delta Host.',
      link('Devices', '#settings/devices')),
    step(p.deltaKey, "Delta's model key", "What Delta thinks with: an Anthropic API key (console.anthropic.com → API keys). Each workspace has its own.",
      p.deltaKey ? null : keyForm()),
    step(ws.exists && ws.approved, `${title}, on this server`,
      !ws.exists ? (p.host ? `Delta Host installs and pairs it. Then compare its fingerprint and approve it.` : 'Delta Host isn’t running here: install-service.ps1 installs it.')
        : !ws.approved ? 'It’s here. Open it, check its fingerprint matches, and approve it.' : 'Here and approved.',
      !ws.exists && p.host ? createButton(ws.name, browserApproved)
        : ws.exists && !ws.approved ? link('Open it', `#settings/workspace/${encodeURIComponent(ws.name)}`) : null),
    step(ws.running, `${title}'s model key and connectors`,
        ws.running ? 'It’s reading.' : 'On its page: its own model key (Model and desks tab), then Add a connector (Home Assistant, mail, Monarch, the bridges). It starts once one is connected.',
        ws.exists && !ws.running ? link('Open it', `#settings/workspace/${encodeURIComponent(ws.name)}/model`) : null),
    step(ws.open, `Open ${title} to Delta`,
      ws.open ? 'Open: Delta sees it in full.'
        : `On its Privacy tab, Open or Sealed: “Open: Delta sees everything”, then Save. Until then Delta gets only cleaned answers from it, and its text stays on this machine, so it can’t use the GPU’s local model.`,
      ws.exists && ws.approved && !ws.open ? link('Open it', `#settings/workspace/${encodeURIComponent(ws.name)}/privacy`) : null),
    step(p.workspaces > 1, 'More workspaces (optional)', 'Work, a club or board: each its own program with its own connectors and model account, Sealed until you open it up.',
      link('Workspaces', '#settings'), true),
  ];
}

function step(done, title, text, action, optional = false) {
  const node = h('div', { class: `row guide-step${done ? ' done' : ''}` },
    h('span', { class: 'row-icon' }, icon(done ? 'check' : optional ? 'add' : 'hourglass', 20)),
    h('div', { class: 'text' }, h('div', { class: 'title', text: title }), h('div', { class: 'sub', text })),
    done ? null : action);
  return { node, done, optional };
}

const link = (text, href) => h('a', { class: 'btn soft small', href, text });

function keyForm() {
  const input = h('input', { type: 'password', placeholder: 'sk-ant-…', attrs: { autocomplete: 'off', spellcheck: 'false' } });
  const save = button('Save', { kind: 'primary small', onclick: async () => {
    if (await attempt("Couldn't save it", () => api('PUT', '/delta/key', { key: input.value.trim() }))) {
      input.value = '';
      input.blur();
      toast('Saved.');
      refresh();
    }
  } });
  return h('div', { class: 'guide-key' }, field('Key', input), save);
}

function createButton(name, can) {
  if (!can) return h('span', { class: 'hint', text: 'Approve this browser first.' });
  return button(`Create ${workspaceTitle(name)}`, { kind: 'primary small', onclick: async () => {
    toast(`Creating ${workspaceTitle(name)}…`);
    if (await attempt("Delta Host couldn't create it", () => seal.askHost('create', name))) {
      toast(`${workspaceTitle(name)} is running. Approve it once its fingerprint matches.`);
      location.hash = `#settings/workspace/${encodeURIComponent(name)}`;
    }
  } });
}
