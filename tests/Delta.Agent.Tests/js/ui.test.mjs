// Run by AnswerStreamTests.cs: `node ui.test.mjs <path to js/ui.js>`. Prints "ok" at the end.
import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';

const kept = new Map();
globalThis.localStorage = { getItem: k => kept.get(k) ?? null, setItem: (k, v) => kept.set(k, v), removeItem: k => kept.delete(k) };
globalThis.document ??= { addEventListener() {}, createElement: () => ({ append() {}, setAttribute() {} }) };
let where, asked = [];
globalThis.fetch = async path => {
  asked.push(String(path));
  return { ok: true, status: 200, json: async () => String(path).includes('pages/workspaces') ? where : {} };
};
const u = await import(pathToFileURL(process.argv[2]).href);
const list = ['household', 'personal'].map(name => ({ name, online: true }));
const goes = async path => { await u.engineApi('GET', path); return new URL(asked.at(-1), 'http://x').searchParams.get('in'); };

// With a house of its own, shopping is there and everything else is the user's.
where = { default: 'personal', house: 'household', list };
await u.pageWorkspaces(true);
assert.equal(await goes('/shopping'), 'household');
assert.equal(await goes('/shopping/4/status'), 'household');
assert.equal(await goes('/captures?max=5'), 'personal');
assert.equal(await goes('/shoppinglike'), 'personal');

// Each has a choice of its own: notes read in Household don't take shopping with them, nor the other way round.
kept.set('delta-workspace', 'household');
kept.set('delta-workspace-house', 'personal');
assert.equal(await goes('/captures'), 'household');
assert.equal(await goes('/shopping'), 'personal');

// Without one (or from a Delta that doesn't say), one choice for every page, as before.
for (const house of ['personal', undefined]) {
  where = { default: 'personal', house, list };
  await u.pageWorkspaces(true);
  assert.equal(await goes('/shopping'), 'household');
  kept.delete('delta-workspace');
  assert.equal(await goes('/shopping'), 'personal');
  kept.set('delta-workspace', 'household');
}

// An item says who else sees it: by the part of the workspace it's in; else where it is.
where = { default: 'personal', house: 'household', list, shared: { household: { lists: ['Robin'], home: ['Robin', 'Pat', 'Sam'] } } };
await u.pageWorkspaces(true);
assert.equal(u.whereIs('household', 'lists'), 'Shared with Robin');
assert.equal(u.whereIs('household', 'home'), 'Shared with Robin, Pat and Sam');
assert.equal(u.whereIs('household', 'money'), 'Household');
assert.equal(u.whereIs('household', null), 'Household');
assert.equal(u.whereIs('hgc', 'lists'), 'HGC');
where = { default: 'personal', house: 'household', list };  // a Delta that doesn't say
await u.pageWorkspaces(true);
assert.equal(u.whereIs('household', 'lists'), 'Household');
console.log('ok');
