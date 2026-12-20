// The app's own pages in the panel: pairing, settings, and why there's no chat. The app does the work; these ask for it.
const tell = message => chrome.webview.postMessage(message);
const page = document.getElementById('page'), title = document.getElementById('title'), back = document.getElementById('back');
// Which page ("settings"), and whether it's in Delta's window ("&window": the window has its own close button).
const [which, where] = location.search.slice(1).split('&');
const inWindow = where === 'window';

function h(tag, props = {}, ...children) {
  const node = Object.assign(document.createElement(tag), props);
  node.append(...children.filter(c => c !== null));
  return node;
}

document.getElementById('close').onclick = () => tell({ type: 'close' });
document.getElementById('close').hidden = inWindow;
if (inWindow) document.body.classList.add('in-window');
back.onclick = () => tell({ type: 'back' });

// ---- pairing --------------------------------------------------------------------------------------------------------

let showProblem = () => {};

function pairPage() {
  title.textContent = 'Delta';
  const address = h('input', { id: 'address', type: 'text', spellcheck: false, autocomplete: 'off', placeholder: 'delta.example.com', required: true });
  const code = h('input', { id: 'code', type: 'text', inputMode: 'numeric', autocomplete: 'off', maxLength: 7, placeholder: '123 456', required: true });
  const problem = h('p', { className: 'problem', hidden: true });
  problem.setAttribute('role', 'alert');
  const go = h('button', { className: 'main', type: 'submit' }, 'Pair this computer');
  const form = h('form', { className: 'pair' },
    h('h1', {}, 'Pair this computer'),
    h('p', { className: 'quiet' }, "On Delta's website, open Settings, then Pair a new device. It shows a code for 10 minutes."),
    h('label', { htmlFor: 'address' }, "Delta's address"), address,
    h('label', { htmlFor: 'code' }, 'Code'), code,
    problem, go);
  form.onsubmit = e => {
    e.preventDefault();
    problem.hidden = true;
    go.disabled = true;
    go.textContent = 'Pairing…';
    tell({ type: 'pair', address: address.value, code: code.value });
  };
  showProblem = text => {
    problem.textContent = text;
    problem.hidden = false;
    go.disabled = false;
    go.textContent = 'Pair this computer';
    code.select();
  };
  page.append(form);
  onSettings = s => { address.value ||= s.address; (address.value ? code : address).focus(); };
}

// ---- no chat ------------------------------------------------------------------------------------------------------------

function saying(heading, text, label, message) {
  title.textContent = 'Delta';
  const go = h('button', { className: 'main', type: 'button', onclick: () => tell(message) }, label);
  page.append(h('div', { className: 'saying' }, h('h1', {}, heading), h('p', { className: 'quiet' }, text), go));
  go.focus();
}

// ---- settings --------------------------------------------------------------------------------------------------------------

function toggle(name, label, text) {
  const box = h('input', { type: 'checkbox', id: name, onchange: () => tell({ type: 'change', name, on: box.checked }) });
  box.setAttribute('role', 'switch');
  return { box, row: h('label', { className: 'row', htmlFor: name }, h('span', { className: 'words' }, label, text ? h('small', {}, text) : null), box) };
}

const KEYS = { ' ': 'Space', Enter: 'Enter', Tab: 'Tab', Insert: 'Insert', Home: 'Home', End: 'End', PageUp: 'PageUp', PageDown: 'PageDown', '`': '`' };

function settingsPage() {
  title.textContent = inWindow ? 'This computer' : 'Settings';
  back.hidden = false;
  const corner = toggle('corner', 'Stay on the screen', "Off: Delta is only there while you're using it");
  const background = toggle('background', 'Dark background behind Delta');
  const move = toggle('move', 'Always move', 'Even when animations are off in Windows');
  const sharing = toggle('sharing', 'Hide from screen sharing', 'You see Delta; recordings and shared screens don\'t');
  const startup = toggle('startup', 'Start with Windows');
  const problem = h('small', { className: 'problem', hidden: true });
  const keys = h('button', { className: 'keys', type: 'button', id: 'keys' });
  let current = '', asking = false;
  const stopAsking = () => { asking = false; keys.textContent = current; keys.classList.remove('on'); };
  keys.onclick = () => { asking = true; keys.textContent = 'Press the keys'; keys.classList.add('on'); };
  keys.onblur = stopAsking;
  keys.onkeydown = e => {
    if (!asking) return;
    e.preventDefault();
    if (e.key === 'Escape') { e.stopPropagation(); stopAsking(); return; }
    if (['Control', 'Alt', 'Shift', 'Meta', 'AltGraph'].includes(e.key)) return;
    // The key itself, not what it types with Alt or Shift held.
    const key = /^Key[A-Z]$/.test(e.code) ? e.code[3] : /^Digit\d$/.test(e.code) ? e.code[5] : e.code === 'Space' ? 'Space' : /^F\d+$/.test(e.key) ? e.key : KEYS[e.key];
    if (!key) return;
    stopAsking();
    tell({ type: 'change', name: 'shortcut', value: [e.ctrlKey && 'Ctrl', e.altKey && 'Alt', e.shiftKey && 'Shift', e.metaKey && 'Win', key].filter(Boolean).join('+') });
  };
  const name = h('span', {}), address = h('small', {}), version = h('p', { className: 'quiet version' });
  // Updates from Delta: by itself while it isn't in use, when you say, or never.
  const updates = h('select', { id: 'updates', onchange: () => tell({ type: 'change', name: 'updates', value: updates.value }) },
    h('option', { value: 'auto' }, 'By itself'), h('option', { value: 'ask' }, 'When I say'), h('option', { value: 'off' }, 'Never'));
  const updateNote = h('small', {});
  const updateNow = h('button', { type: 'button', id: 'update-now', hidden: true, onclick: () => tell({ type: 'change', name: 'update-now' }) });
  const updateCheck = h('button', { type: 'button', id: 'update-check', onclick: () => {
    updateCheck.disabled = true;
    updateNote.textContent = 'Checking with Delta…';
    tell({ type: 'change', name: 'update-check' });
  } }, 'Check now');
  const updateRow = h('div', { className: 'row' }, h('span', { className: 'words' }, 'Updates', updateNote), updateNow, updateCheck, updates);
  const unpair = h('button', { type: 'button', className: 'risky', id: 'unpair' }, 'Unpair');
  let sure = false;
  unpair.onclick = () => {
    if (sure) { tell({ type: 'unpair' }); return; }
    sure = true;
    unpair.textContent = 'Unpair this computer?';
  };
  unpair.onblur = () => { sure = false; unpair.textContent = 'Unpair'; };
  const paired = h('div', { className: 'row' }, h('span', { className: 'words' }, name, address), unpair);
  page.append(h('div', { className: 'settings' },
    h('div', { className: 'row' }, h('span', { className: 'words' }, 'Shortcut', h('small', {}, 'Calls Delta, and sends it away'), problem), keys),
    corner.row, background.row, move.row, sharing.row, startup.row, updateRow, paired, version));
  onSettings = s => {
    current = s.shortcut;
    if (!asking) keys.textContent = current;
    problem.textContent = s.shortcutProblem ?? '';
    problem.hidden = !s.shortcutProblem;
    for (const [t, on] of [[corner, s.corner], [background, s.background], [move, s.move], [sharing, s.sharing], [startup, s.startup]]) t.box.checked = on;
    name.textContent = s.name;
    address.textContent = s.paired ? `Paired with ${new URL(s.address).host}` : 'Not paired';
    unpair.hidden = !s.paired;
    version.textContent = `Version ${s.version}`;
    updates.value = s.updates;
    updateNow.hidden = !s.updateReady;
    updateNow.textContent = `Update to ${s.updateReady}`;
    updateCheck.disabled = false;
    updateCheck.hidden = !!s.updateReady;
    updateNote.textContent = s.updateProblem ? s.updateProblem
      : s.updateReady ? `Version ${s.updateReady} is ready${s.updates === 'auto' ? ': it goes in once Delta isn’t in use' : ''}.`
      : s.updateChecked ? `Up to date (checked ${s.updateChecked}). From Delta, signed with its own key.`
      : 'From Delta, signed with its own key; the one before comes back if a new one can’t reach it.';
  };
}

// ---- the app says -------------------------------------------------------------------------------------------------------------

let onSettings = () => {};
chrome.webview.addEventListener('message', ({ data: m }) => {
  if (m.type === 'settings') onSettings(m);
  if (m.type === 'pairing') showProblem(m.problem);
});

addEventListener('keydown', e => {
  if (e.key === 'Escape' && (which === 'settings' || !inWindow)) tell({ type: which === 'settings' ? 'back' : 'close' });
});

if (which === 'settings') settingsPage();
else if (which === 'offline') saying("Can't reach Delta", "It may be restarting, or this computer is offline. The chat comes back by itself when Delta does.", 'Try again', { type: 'retry' });
else if (which === 'refused') saying("This computer isn't paired any more", "It was removed on Delta's website. Pair it again to keep using it here.", 'Pair again', { type: 'repair' });
else pairPage();
tell({ type: 'loaded' });
