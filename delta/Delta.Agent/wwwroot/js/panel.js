// The desktop app's panel: the website's chat in a window of its own. The app draws Delta beside it, so this page only says
// what Delta is doing, and how loud, and the app's Delta shows it. The app adds this computer's token to the requests; this
// page never has it. Opened in a browser instead, it's the same chat with nobody to tell.
import { onSignedOut, icon, toast, h } from './ui.js';
import * as chat from './chat.js';
import { createMic } from './mic.js';

const host = globalThis.chrome?.webview;
const tell = message => host?.postMessage(message);
const $ = id => document.getElementById(id);

// ---- Delta, beside the panel ------------------------------------------------------------------------------

/** The chat's states, in the shapes Delta has (docs/design/README.md, "Its shapes"). */
const SHAPE = { idle: 'ready', thinking: 'thinking', speaking: 'speaking', happy: 'done', asking: 'needs', error: 'needs', offline: 'offline', listening: 'listening' };
let back = 0;
const delta = {
  asks: true,
  state: 'idle',
  setState(state) {
    clearTimeout(back);
    this.state = state;
    tell({ type: 'state', state: SHAPE[state] ?? 'ready' });
    // Done is a moment; then it's back to looking at you.
    if (state === 'happy') back = setTimeout(() => this.setState('idle'), 3500);
  },
  /** A few more words written: the wave moves with them, since there's no voice to go by. */
  piece() { tell({ type: 'level', value: .45 + Math.random() * .55 }); },
  start() {}, stop() {}, fit() {},
};
onSignedOut(() => tell({ type: 'unpaired' }));

// ---- the page ------------------------------------------------------------------------------------------------

$('settings').append(icon('settings', 18));
$('settings').onclick = () => tell({ type: 'settings' });
$('open-website').append(icon('open', 18));
$('close').append(icon('close', 18));
$('open-website').onclick = () => tell({ type: 'website' });
$('close').onclick = () => tell({ type: 'close' });

const section = h('section', { class: 'view view-chat' });
$('main').append(section);
chat.mount(section, { orb: delta, source: 'pc' });
chat.show();
// This computer's key, so it's on the list to approve (as "Delta on <name>") as soon as it's paired.
(window.requestIdleCallback ?? (f => setTimeout(f, 2000)))(() => import('./seal.js').then(seal => seal.registerNow()).catch(() => {}));

// Delta's other pages (a package, a trip) open on the website: there's only the chat in here.
document.addEventListener('click', e => {
  const link = e.target.closest?.('a[href^="#"]');
  if (link && host) { e.preventDefault(); tell({ type: 'website', page: link.getAttribute('href') }); }
}, true);

// ---- talking --------------------------------------------------------------------------------------------------

const talk = h('button', { class: 'attach talk', type: 'button', attrs: { 'aria-label': 'Talk', title: 'Talk' } }, icon('mic', 22));
const heard = h('div', { class: 'hearing', hidden: true, attrs: { 'aria-live': 'polite' } });
section.querySelector('.composer .send').before(talk);
section.querySelector('.composer').before(heard);

const mic = createMic({
  level: value => tell({ type: 'level', value }),
  change(state) {
    talk.classList.toggle('on', state === 'listening');
    talk.disabled = state === 'reading';
    const label = state === 'listening' ? 'Finish talking' : 'Talk';
    talk.title = label;
    talk.setAttribute('aria-label', label);
    heard.hidden = state === 'off';
    heard.textContent = state === 'listening' ? 'Listening. Esc to cancel.' : 'Writing down what you said…';
    section.querySelector('.composer').classList.toggle('talking', state !== 'off');
    if (state === 'listening') delta.setState('listening');
    else if (state === 'reading') delta.setState('thinking');
  },
  said: text => { if (!chat.ask(text)) toast('Delta is still answering.'); },
  nothing(why) { delta.setState('idle'); if (why) toast(why); },
});
talk.addEventListener('click', () => {
  if (mic.state === 'listening') mic.finish();
  else if (chat.isBusy()) toast('Delta is still answering.');
  else mic.start();
});

// Esc steps back one thing at a time: the microphone, the answer, then the panel.
addEventListener('keydown', e => {
  if (e.key !== 'Escape' || e.defaultPrevented || document.querySelector('dialog[open]')) return;
  e.preventDefault();
  if (mic.state !== 'off') mic.cancel();
  else if (chat.isBusy()) chat.stop();
  else tell({ type: 'close' });
});

// ---- the app calls -----------------------------------------------------------------------------------------------

host?.addEventListener('message', e => {
  const m = e.data;
  if (m.type === 'shown') { if (mic.state === 'off' && !chat.isBusy()) { chat.show(); delta.setState('idle'); } chat.focus(); }
  if (m.type === 'hidden') mic.cancel();
  // The app says what it can do: an older one can't open its settings from here, so the button only shows when it can.
  if (m.type === 'app') $('settings').hidden = !m.settings;
  if (m.type === 'talk' && mic.state === 'off') talk.click();
});
tell({ type: 'loaded' });
