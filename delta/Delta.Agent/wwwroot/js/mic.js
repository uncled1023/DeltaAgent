// Talking to Delta: records until you stop speaking, and Delta's own server turns it into words (POST /api/hear; nothing is
// kept and no speech service is involved). level: how loud it is, about 30 times a second. change: 'off', 'listening' or
// 'reading'. said: the words. nothing: there were none (with the reason, unless you cancelled).
import { api } from './ui.js';

const START_WITHIN = 8, SILENCE = 1.3, LONGEST = 120;   // seconds
const SPEECH = 2.6, QUIETEST = .006;                    // times the room's own noise; and never less than this

/** Tells speech from the room, so the recording ends by itself. Fed the loudness (RMS) and the time; on its own for the tests. */
export function createEndpointer({ startWithin = START_WITHIN, silence = SILENCE, longest = LONGEST } = {}) {
  let room = null, spoke = false, loudFor = 0, quietSince = 0, began = null, last = 0;
  return {
    /** 'wait', 'talking', 'done' (you stopped) or 'silent' (you never began). */
    feed(rms, at) {
      if (began === null) { began = at; last = at; quietSince = at; }
      const dt = at - last; last = at;
      // The room's own noise: the quieter moments (between words, too) set it at once. It climbs slowly, and hardly at all
      // while it's loud, so speech doesn't become the new normal, and a fan that starts up does in the end.
      const loud = rms > Math.max(QUIETEST, (room ?? Math.min(rms, .02)) * SPEECH);
      room = room === null ? Math.min(rms, .02) : rms < room ? room + (rms - room) * .3 : room * (1 + dt * (loud ? .05 : .4));
      if (loud) { loudFor += dt; quietSince = at; if (loudFor > .12) spoke = true; }
      else if (at - quietSince > .25) loudFor = 0;
      if (at - began > longest) return spoke ? 'done' : 'silent';
      if (spoke) return at - quietSince > silence ? 'done' : 'talking';
      return at - began > startWithin ? 'silent' : 'wait';
    },
  };
}

const WHY = {
  NotAllowedError: 'Windows is keeping the microphone from Delta. Settings > Privacy & security > Microphone: let desktop apps use it.',
  NotFoundError: "There's no microphone on this computer.",
  NotReadableError: 'Another program has the microphone to itself.',
};

export function createMic({ level = () => {}, change = () => {}, said = () => {}, nothing = () => {} }) {
  let state = 'off', stream = null, recorder = null, sound = null, timer = 0, wanted = false, turn = 0;

  const set = next => { if (next !== state) { state = next; change(state); } };
  function release() {
    clearInterval(timer);
    stream?.getTracks().forEach(t => t.stop());
    sound?.close().catch(() => {});
    stream = sound = null;
  }

  async function start() {
    if (state !== 'off') return;
    const mine = ++turn;
    set('listening');
    api('POST', '/hear/ready').catch(() => {});   // loads the model while you talk
    try {
      const got = await navigator.mediaDevices.getUserMedia({ audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: true } });
      if (mine !== turn) { got.getTracks().forEach(t => t.stop()); return; }   // cancelled while Windows was opening it
      stream = got;
      sound = new AudioContext();
      const meter = sound.createAnalyser();
      meter.fftSize = 1024;
      sound.createMediaStreamSource(stream).connect(meter);
      const type = ['audio/webm;codecs=opus', 'audio/webm', ''].find(t => !t || MediaRecorder.isTypeSupported(t));
      const pieces = [];
      const mineRecorder = recorder = new MediaRecorder(stream, type ? { mimeType: type, audioBitsPerSecond: 48_000 } : {});
      recorder.ondataavailable = e => { if (e.data.size) pieces.push(e.data); };
      recorder.onstop = () => { release(); if (wanted && mine === turn) read(new Blob(pieces, { type: mineRecorder.mimeType }), mine); };
      wanted = false;
      recorder.start(250);
      const ends = createEndpointer(), samples = new Float32Array(meter.fftSize);
      timer = setInterval(() => {
        meter.getFloatTimeDomainData(samples);
        let sum = 0; for (const v of samples) sum += v * v;
        const rms = Math.sqrt(sum / samples.length);
        level(Math.min(1, Math.sqrt(rms) * 2.4));
        const verdict = ends.feed(rms, performance.now() / 1000);
        if (verdict === 'done') finish();
        else if (verdict === 'silent') { cancel(false); nothing("I didn't hear anything. Is the right microphone on?"); }
      }, 33);
    } catch (e) {
      if (mine !== turn) return;
      release();
      set('off');
      nothing(WHY[e.name] ?? `The microphone didn't open: ${e.message}`);
    }
  }

  async function read(blob, mine) {
    try {
      const response = await fetch('/api/hear', { method: 'POST', headers: { 'X-Delta-Web': '1', 'Content-Type': blob.type || 'audio/webm' }, body: blob, credentials: 'same-origin' });
      const data = await response.json().catch(() => null);
      if (mine !== turn) return;
      set('off');
      if (!response.ok) nothing(data?.error ?? `Delta couldn't listen (HTTP ${response.status}).`);
      else if (data?.text) said(data.text);
      else nothing("I didn't catch any words.");
    } catch {
      if (mine !== turn) return;
      set('off');
      nothing("Can't reach Delta. Check the connection and try again.");
    }
  }

  /** Enough: turn it into words. */
  function finish() {
    if (state !== 'listening') return;
    if (recorder?.state !== 'recording') { cancel(); return; }
    wanted = true;
    set('reading');
    recorder.stop();
  }

  /** Drop it. tellIt: say so (false when the caller has its own words for it). */
  function cancel(tellIt = true) {
    if (state === 'off') return;
    turn++;
    wanted = false;
    if (recorder?.state === 'recording') recorder.stop();
    release();
    set('off');
    if (tellIt) nothing();
  }

  return { start, finish, cancel, get state() { return state; } };
}
