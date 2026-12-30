// Delta's answer as it's written (POST /api/ask/stream). The answer is Delta's own (Turns.cs): the connection only listens
// to it. When that drops (a tunnel, a phone browser put to sleep), this goes back to where it was, and the question is
// never asked twice: it carries a key Delta knows it by. No page in here, so it's tested on its own (tests/Delta.Agent.Tests/js).

const SILENT_MS = 30_000;          // Delta writes something at least every 10 s: this long without, the connection is dead
const GIVE_UP_MS = 5 * 60_000;     // of not getting through, not of waiting for the answer
const FIRST_TRIES = 3;             // for the question itself, before saying Delta can't be reached

/** Delta ended it without an answer. status: failed, stopped or interrupted (Delta was restarted). */
export class Unanswered extends Error {
  constructor(message, status) { super(message); this.status = status; }
}

/** An id of our own for a question (crypto.randomUUID needs HTTPS; the address at home is plain HTTP). */
function newKey() {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join('');
}

/** Waits before trying again, or less if the browser says it's back online or the page is looked at again. */
function pause(ms) {
  return new Promise(resolve => {
    const done = () => { clearTimeout(timer); globalThis.removeEventListener?.('online', done); globalThis.document?.removeEventListener('visibilitychange', done); resolve(); };
    const timer = setTimeout(done, ms);
    globalThis.addEventListener?.('online', done);
    globalThis.document?.addEventListener('visibilitychange', done);
  });
}

/**
 * Asks (ask: the question's body), or follows a turn that's being answered (turn: its id), and resolves with the finished
 * answer. on: turn(id), text(piece), tool(name), reset() (drop what was written so far), lost() and back() (the connection).
 * Throws Unanswered when Delta ended it without an answer; what refused() returns when the sign-in isn't good any more.
 */
export async function follow({ ask, turn = null, on = {}, refused = () => new Error('Signed out.'), send = fetch, wait = pause,
  now = Date.now, silentMs = SILENT_MS }) {
  const body = ask ? JSON.stringify({ ...ask, key: newKey() }) : null;
  let id = turn, after = 0, tries = 0, lostAt = null;
  for (;;) {
    const listening = new AbortController();
    let silence = 0;
    const heard = () => {
      clearTimeout(silence);
      // Only once Delta said which turn it is: until then there's nowhere to come back to.
      if (id !== null) silence = setTimeout(() => listening.abort(), silentMs);
    };
    try {
      heard();
      const response = id === null
        ? await send('/api/ask/stream', { method: 'POST', headers: { 'X-Delta-Web': '1', 'Content-Type': 'application/json' }, body, credentials: 'same-origin', signal: listening.signal })
        : await send(`/api/turns/${id}/events?after=${after}`, { headers: { 'X-Delta-Web': '1' }, credentials: 'same-origin', signal: listening.signal });
      if (response.status === 401) throw Object.assign(refused(), { final: true });
      if (response.status === 429) throw new Unanswered('Too many tries from here. Wait 15 minutes, then try again.', 'failed');
      const down = [502, 503, 504].includes(response.status);  // the proxy, while Delta restarts
      if (!down && (!response.ok || !response.body)) {
        throw new Unanswered(response.status === 404 ? "Delta doesn't have that question any more." : `Delta couldn't answer (HTTP ${response.status}).`, 'failed');
      }
      if (!down) {
        if (lostAt !== null) { lostAt = null; on.back?.(); }
        tries = 0;
        const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
        let buffer = '';
        for (;;) {
          const { value, done } = await reader.read();
          if (done) break;
          heard();
          buffer += value;
          let end;
          while ((end = buffer.indexOf('\n\n')) >= 0) {
            const block = buffer.slice(0, end);
            buffer = buffer.slice(end + 2);
            const kind = block.match(/^event: (.*)$/m)?.[1];
            const data = block.match(/^data: (.*)$/m)?.[1];
            if (!kind || data === undefined) continue;
            const payload = JSON.parse(data);
            if (kind === 'turn') { id = payload.id; heard(); on.turn?.(id); continue; }
            after = Number(block.match(/^id: (\d+)$/m)?.[1] ?? after);
            if (kind === 'done') return payload;
            if (kind === 'error') throw new Unanswered(payload.error ?? "Delta couldn't answer that.", payload.status ?? 'failed');
            if (kind === 'reset') on.reset?.();
            else on[kind]?.(payload.value);
          }
        }
      }
    } catch (e) {
      if (e instanceof Unanswered || e.final) throw e;
      // Anything else is the connection: gone, silent, or never there.
    } finally {
      clearTimeout(silence);
      listening.abort();
    }
    tries++;
    if (id === null && tries >= FIRST_TRIES) throw new Error("Can't reach Delta. Check the connection and try again.");
    if (lostAt === null) { lostAt = now(); if (id !== null) on.lost?.(); }
    if (now() - lostAt > GIVE_UP_MS) throw new Error("The connection to Delta is gone. It has your question: the answer will be here when you're back.");
    await wait(Math.min(10_000, 500 * 2 ** (tries - 1)));
  }
}
