// What changed between two texts, word by word: what's gone struck out, what's new marked.
import { h } from './ui.js';

const AROUND = 12;     // words kept on each side of a change
const MOST = 3000;     // words compared; past that the new text is shown whole

/** Text whose lines were wrapped by hand, as it reads: a line's end stays only before a new paragraph or a point in a list. */
export const flowing = text => String(text ?? '').replace(/\r\n/g, '\n').trim().replace(/([^\n])\n(?!\s*(?:\n|[-*•]\s|\d+[.)]\s))[ \t]*/g, '$1 ');

function split(text) {
  return flowing(text).match(/\n+|[^\s]+/g)?.map(w => w[0] === '\n' ? (w.length > 1 ? '\n\n' : '\n') : w) ?? [];
}

/** The two as runs: [same | gone | added, words]. */
export function compare(before, after) {
  const a = split(before), b = split(after);
  if (a.length > MOST || b.length > MOST) return [['added', b]];
  const wide = b.length + 1, longest = new Uint16Array((a.length + 1) * wide);
  for (let i = a.length - 1; i >= 0; i--) {
    for (let j = b.length - 1; j >= 0; j--) {
      longest[i * wide + j] = a[i] === b[j] ? longest[(i + 1) * wide + j + 1] + 1 : Math.max(longest[(i + 1) * wide + j], longest[i * wide + j + 1]);
    }
  }
  const runs = [];
  const put = (how, word) => { if (runs.at(-1)?.[0] === how) runs.at(-1)[1].push(word); else runs.push([how, [word]]); };
  let i = 0, j = 0;
  while (i < a.length || j < b.length) {
    if (i < a.length && j < b.length && a[i] === b[j]) { put('same', a[i]); i++; j++; }
    else if (j >= b.length || (i < a.length && longest[(i + 1) * wide + j] >= longest[i * wide + j + 1])) put('gone', a[i++]);
    else put('added', b[j++]);
  }
  return runs;
}

const joined = list => list.reduce((s, w) => w[0] === '\n' || !s || s.endsWith('\n') ? s + w : `${s} ${w}`, '');

/** The change as a block to read: long stretches that stay the same are left out, unless "Show all of it" is chosen. */
export function changes(before, after) {
  const runs = compare(before, after);
  const text = h('div', { class: 'diff-text', attrs: { tabindex: '0', role: 'region', 'aria-label': 'What would change' } });
  const draw = whole => text.replaceChildren(...runs.flatMap(([how, list], n) => {
    if (how === 'gone') return [h('del', { text: joined(list) }), ' '];
    if (how === 'added') return [h('ins', { text: joined(list) }), ' '];
    const first = n === 0 ? 0 : AROUND, last = n === runs.length - 1 ? 0 : AROUND;
    if (whole || list.length <= first + last + 6) return [`${joined(list)} `];
    return [first ? `${joined(list.slice(0, first))} ` : '', h('span', { class: 'diff-skip', text: '… ' }), last ? `${joined(list.slice(-last))} ` : ''];
  }));
  draw(false);
  const all = h('label', { class: 'hint diff-all' }, h('input', { type: 'checkbox', onchange: e => draw(e.target.checked) }), 'Show all of it');
  return h('div', { class: 'diff' }, text, all);
}
