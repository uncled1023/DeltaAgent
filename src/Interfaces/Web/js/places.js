// Making a workspace on this server ready to use, with nothing to ask (docs/architecture/household.md, "Setting it up"):
// created, approved, opened to Delta, and given the Claude key. Each part is done only when it's still to do, so stopping
// halfway and trying again carries on from there.
import { api, workspaceTitle, pageWorkspaces, SignedOut } from './ui.js';
import * as seal from './seal.js';

const WAIT = 120000;
const pause = ms => new Promise(r => setTimeout(r, ms));
const find = async name => (await api('GET', '/workspaces')).find(w => w.name === name);

/** Tries until it gives something, or the time is up: a workspace restarts to use what it's given, and is away meanwhile. */
async function until(what, get) {
  const end = Date.now() + WAIT;
  let last = null;
  for (;;) {
    try {
      const got = await get();
      if (got) return got;
    } catch (e) {
      if (e instanceof SignedOut) throw e;
      last = e;
    }
    if (Date.now() > end) throw new Error(`${what} Try again in a moment.${last ? ` (${last.message})` : ''}`);
    await pause(1500);
  }
}

/** Gets it ready. say: told what it's doing, in plain words. */
export async function ready(name, say = () => {}) {
  const title = workspaceTitle(name);
  const hosted = async () => (await api('GET', '/host')).workspaces.find(x => x.name === name);
  let w = await find(name);
  if (!w?.online) {
    const host = await api('GET', '/host');
    if (!host.running) throw new Error('Delta’s helper (Delta Host) isn’t running on the computer Delta is installed on. Restart that computer, or run Delta Setup there again.');
    const here = host.workspaces.find(x => x.name === name);
    // One that runs on another computer is never made again here: that would take its place.
    if (w && !here) throw new Error(`${title} runs on another computer, which isn’t connected. Turn that computer on, then try again.`);
    say(here ? 'Starting it…' : 'Making it. This takes about half a minute…');
    if (!here) await seal.askHost('create', name);
    else if (here.state !== 'running') await seal.askHost('start', name);
    w = await until(`${title} didn’t start.`, async () => { const x = await find(name); return x?.online && x; });
  }
  if (!w.approved) {
    // Delta Host on this server made it because this browser asked, so there's no other machine's window to compare it with.
    // One from anywhere else is still compared by whoever approves it, on its page.
    say('Connecting it…');
    await until(`${title} has to be approved on its own page first (Settings → ${title}).`, hosted);
    await seal.approveWorkspace(w);
  }
  const settings = JSON.parse(w.settings || '{}');
  if (settings.out !== 'full') {
    // Somebody chose what it lets out: that's theirs to change.
    if (w.settingsSignature) throw new Error(`${title} is set to keep things from Delta. To use it here, choose Open on its Privacy page first (Settings → ${title} → Privacy).`);
    say('Starting it…');
    await seal.saveWorkspaceSettings(name, { ...settings, out: 'full', actions: 'act' });
  }
  // It restarts to use its settings, and what it's asked just then goes unanswered: asked again soon, not waited for.
  const state = () => seal.setup(name, { op: 'connectors' }, { wait: 8000 });
  let is = await until(`${title} didn’t answer.`, state);
  if (!is.key) {
    say('Giving it your Claude key…');
    const { apiKey } = await api('GET', '/offline/claude');
    if (!apiKey) throw new Error('Delta has no Claude key yet. Go back a step and add it.');
    const kept = await until(`${title} didn’t take the key.`, () => seal.setup(name, { op: 'set-key', key: apiKey }, { wait: 45000 }));
    if (!kept.ok) throw new Error(kept.error);
  }
  if (is.engine !== 'running') {
    say('Starting it…');
    is = await until(`${title} is taking long to start.`, async () => { const s = await state(); return s.engine === 'running' && s; });
  }
  await pageWorkspaces(true).catch(e => { if (e instanceof SignedOut) throw e; });
}

/** The house's workspace, ready and in use: shopping and home control go there from now on. */
export async function readyHouse(name, say) {
  await ready(name, say);
  await until('Delta couldn’t start using it.', async () => { await api('PUT', '/delta/settings', { houseWorkspace: name }); return true; });
  await pageWorkspaces(true).catch(e => { if (e instanceof SignedOut) throw e; });
}
