// Whether you're free at your PC, as Delta for Windows says (GET /presence/desktop): a chip at the foot of the sidebar, and
// on Today where there's no sidebar. Only to look at. While you're in a meeting or presenting, Delta holds what can wait,
// and the chip says so. With no PC reporting there's no chip: nothing knows.
import { api, h } from './ui.js';

const STATES = {
  available: ['Available', 'green'], inMeeting: ['In a meeting', 'amber'], presenting: ['Presenting', 'amber'],
  deepFocus: ['Deep focus', 'purple'], away: ['Away', 'gray'],
};
const EVERY = 60 * 1000;  // a PC says every 45 s

const chips = [];
let timer = 0, last = null;

/** A chip that follows your PC (hidden until one reports). */
export function presenceChip(cls) {
  const chip = h('span', { class: `chip presence-chip ${cls}`, hidden: true });
  chips.push(chip);
  draw(last);
  return chip;
}

function draw(says) {
  last = says;
  const [label, tone] = STATES[says?.state] ?? [];
  for (const chip of chips) {
    chip.hidden = !label;
    if (!label) continue;
    for (const c of [...chip.classList]) if (c.startsWith('t-')) chip.classList.remove(c);
    chip.classList.add(`t-${tone}`);
    const text = says.holdingNonUrgent ? `${label} · nudges held` : label;
    if (chip.textContent !== text) chip.textContent = text;
    chip.title = `From ${says.devices.map(d => d.device).join(', ')}`;
  }
}

async function look() {
  if (document.hidden) return;
  // Out of touch (or signed out) says nothing, rather than what was so a while ago.
  draw(await api('GET', '/presence/desktop').catch(() => null));
}

export function startPresence() {
  clearInterval(timer);
  timer = setInterval(look, EVERY);
  look();
}

export function stopPresence() {
  clearInterval(timer);
  timer = 0;
  draw(null);
}

document.addEventListener('visibilitychange', () => { if (timer && !document.hidden) look(); });
