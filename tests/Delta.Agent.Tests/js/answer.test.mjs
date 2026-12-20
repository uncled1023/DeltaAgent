// Run by AnswerStreamTests.cs: `node answer.test.mjs <path to wwwroot/js/answer.js>`. Prints "ok" at the end.
import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';
const { follow, Unanswered } = await import(pathToFileURL(process.argv[2]).href);

const sse = (kind, data, id) => `${id ? `id: ${id}\n` : ''}event: ${kind}\ndata: ${JSON.stringify(data)}\n\n`;
const turn = sse('turn', { id: 7 });
/** A response that sends these pieces, then ends ('end'), breaks ('break') or says nothing more ('hang', until aborted). */
function stream(pieces, then = 'end') {
  return (url, init) => {
    const encoder = new TextEncoder();
    return new Response(new ReadableStream({
      start(c) {
        for (const p of pieces) c.enqueue(encoder.encode(p));
        if (then === 'end') c.close();
        if (then === 'break') setTimeout(() => c.error(new TypeError('network error')), 5);
        if (then === 'hang') init.signal.addEventListener('abort', () => { try { c.error(init.signal.reason); } catch { /* closed */ } });
      },
    }), { status: 200 });
  };
}
/** A server that answers each request with the next of these; records what was asked of it. */
function server(...answers) {
  const calls = [];
  const send = async (url, init) => {
    calls.push({ url, method: init.method ?? 'GET', body: init.body ? JSON.parse(init.body) : null });
    const next = answers.shift();
    if (!next) throw new Error('asked too often');
    if (next instanceof Error) throw next;
    return typeof next === 'function' ? next(url, init) : next;
  };
  return { send, calls };
}
const run = (s, options = {}) => {
  const seen = [];
  const note = kind => v => seen.push(v === undefined ? kind : `${kind}:${v}`);
  const on = Object.fromEntries(['turn', 'text', 'tool', 'reset', 'lost', 'back'].map(k => [k, note(k)]));
  return { seen, answer: follow({ ask: { text: 'Am I free?' }, on, send: s.send, wait: async () => {}, ...options }) };
};
const done = sse('done', { reply: "You're free.", tools: [] }, 4);

{ // A dropped connection: back to where it was, and nothing asked or written twice.
  const s = server(stream([turn, sse('tool', { value: 'calendar' }, 1), sse('reset', { value: '' }, 2), sse('text', { value: "You're " }, 3)], 'break'), stream([turn, done]));
  const r = run(s);
  assert.equal((await r.answer).reply, "You're free.");
  assert.deepEqual(s.calls.map(c => `${c.method} ${c.url}`), ['POST /api/ask/stream', 'GET /api/turns/7/events?after=3']);
  assert.deepEqual(r.seen, ['turn:7', 'tool:calendar', 'reset', "text:You're ", 'lost', 'back', 'turn:7']);
}
{ // Ended without "done" (a proxy cut it) and Delta restarting (502) are the connection too.
  const s = server(stream([turn]), new Response('', { status: 502 }), new TypeError('Failed to fetch'), stream([turn, done]));
  assert.equal((await run(s).answer).reply, "You're free.");
  assert.equal(s.calls.length, 4);
}
{ // Silence: the beat stopped, so the connection is dead though nothing said so.
  const s = server(stream([turn], 'hang'), stream([turn, done]));
  assert.equal((await run(s, { silentMs: 30 }).answer).reply, "You're free.");
}
{ // The beat itself is nothing to show.
  const r = run(server(stream([turn, ': still here\n\n', done])));
  await r.answer;
  assert.deepEqual(r.seen, ['turn:7']);
}
{ // A question that may or may not have arrived is sent again under the same key.
  const s = server(new TypeError('Failed to fetch'), stream([turn, done]));
  await run(s).answer;
  assert.ok(s.calls[0].body.key.length === 32);
  assert.equal(s.calls[0].body.key, s.calls[1].body.key);
}
{ // Delta away altogether: said soon.
  const s = server(new TypeError('x'), new TypeError('x'), new TypeError('x'));
  await assert.rejects(run(s).answer, /Can't reach Delta/);
}
{ // Delta's own endings aren't tried again.
  for (const status of ['failed', 'stopped', 'interrupted']) {
    const s = server(stream([turn, sse('error', { error: 'No.', status }, 1)]));
    await assert.rejects(run(s).answer, e => e instanceof Unanswered && e.status === status && e.message === 'No.');
    assert.equal(s.calls.length, 1);
  }
  await assert.rejects(run(server(new Response('', { status: 401 })), { refused: () => new Error('sign in') }).answer, /sign in/);
  await assert.rejects(run(server(new Response('', { status: 404 })), { turn: 9, ask: undefined }).answer, /doesn't have/);
}
{ // One that's already being answered (opened again, or asked elsewhere): followed from its start, never asked.
  const s = server(stream([turn, done]));
  await run(s, { turn: 7, ask: undefined }).answer;
  assert.deepEqual(s.calls.map(c => `${c.method} ${c.url}`), ['GET /api/turns/7/events?after=0']);
}
{ // Gone for too long: it says where the answer will be.
  let t = 0;
  const s = { send: async url => { if (url.includes('ask')) return stream([turn])(url, {}); throw new TypeError('x'); } };
  await assert.rejects(run(s, { now: () => (t += 60_000) }).answer, /will be here/);
}
console.log('ok');
