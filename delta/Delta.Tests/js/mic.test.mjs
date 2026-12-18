// Run by AnswerStreamTests.cs: `node mic.test.mjs <path to wwwroot/js/mic.js>`. Prints "ok" at the end. Only the part that decides
// when you've stopped talking: the rest needs a microphone.
import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';
const { createEndpointer } = await import(pathToFileURL(process.argv[2]).href);

/** Plays [loudness, seconds] pairs, about 30 readings a second, and says how it ended and when. */
function play(...parts) {
  const ends = createEndpointer();
  let at = 100;
  for (const [loud, seconds] of parts) {
    for (const until = at + seconds; at < until; at += 1 / 30) {
      const verdict = ends.feed(loud * (.85 + .3 * Math.abs(Math.sin(at * 40))), at);
      if (verdict === 'done' || verdict === 'silent') return [verdict, at - 100];
    }
  }
  return ['still going', at - 100];
}
const ends = (result, verdict, from, to) => {
  assert.equal(result[0], verdict);
  assert.ok(result[1] >= from && result[1] <= to, `${verdict} at ${result[1]}`);
};

// A question in a quiet room ends a moment after the last word.
ends(play([.002, 1], [.08, 2], [.002, 5]), 'done', 4, 4.8);
// A breath in the middle doesn't end it.
ends(play([.002, 1], [.08, 1.5], [.002, .8], [.08, 1.5], [.002, 5]), 'done', 5.8, 6.6);
// A fan running: louder than a quiet room's speech would need to be, and still told apart.
ends(play([.012, 1.5], [.1, 2], [.012, 5]), 'done', 4.5, 5.3);
// Talking at once, before there was any silence to compare with.
ends(play([.08, 2.5], [.002, 5]), 'done', 3.5, 4.4);
// Nobody said anything, in a quiet room and beside the fan.
ends(play([.002, 20]), 'silent', 7.9, 8.2);
ends(play([.012, 20]), 'silent', 7.9, 8.2);
// A door, once, isn't a question.
ends(play([.002, 1], [.2, .08], [.002, 20]), 'silent', 7.9, 8.2);
// A long explanation, with the small gaps speech has, isn't cut off.
ends(play([.002, 1], ...Array.from({ length: 20 }, () => [[.08, 2], [.004, .12]]).flat(), [.002, 5]), 'done', 44.3, 46);
console.log('ok');
