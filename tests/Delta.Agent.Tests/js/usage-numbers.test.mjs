// Run by AnswerStreamTests.cs: `node usage-numbers.test.mjs <path to js/usage-numbers.js>`. Prints "ok" at the end.
import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';
const u = await import(pathToFileURL(process.argv[2]).href);

// Days, across a month, a leap day and a change of the clocks.
assert.equal(u.addDays('2026-12-31', 1), '2027-01-01');
assert.equal(u.addDays('2028-03-01', -1), '2028-02-29');
assert.equal(u.daysIn('2026-10-20', '2026-11-10'), 22);
assert.equal(u.monthStart('2026-12-22', -11), '2026-01-01');

// Every bar of a range, empty or not.
assert.equal(u.slots('2026-12-01', '2026-12-07', 'hour').length, 7 * 24);
assert.deepEqual(u.slots('2026-12-22', '2026-12-22', 'hour').slice(8, 11), ['2026-12-22T08', '2026-12-22T09', '2026-12-22T10']);
assert.deepEqual(u.slots('2026-02-27', '2026-03-01', 'day'), ['2026-02-27', '2026-02-28', '2026-03-01']);
assert.deepEqual(u.slots('2026-11-15', '2027-01-02', 'month'), ['2026-11', '2026-12', '2027-01']);

// How a range may be cut, and how it is unless asked otherwise.
assert.deepEqual(u.stepsFor('2026-12-22', '2026-12-22'), ['hour']);
assert.deepEqual(u.stepsFor('2026-12-16', '2026-12-22'), ['hour', 'day']);
assert.deepEqual(u.stepsFor('2026-01-01', '2026-12-22'), ['day', 'month']);
assert.equal(u.usualStep('2026-12-22', '2026-12-22'), 'hour');
assert.equal(u.usualStep('2026-09-24', '2026-12-22'), 'day');
assert.equal(u.usualStep('2026-01-01', '2026-12-22'), 'month');

// Earlier and later: as many days, or whole months for whole months, and never past today.
const now = '2026-12-22';
assert.deepEqual(u.moved('2026-12-16', now, -1, now), ['2026-12-09', '2026-12-15']);
assert.deepEqual(u.moved('2026-12-09', '2026-12-15', 1, now), ['2026-12-16', now]);
assert.deepEqual(u.moved('2026-11-01', '2026-11-30', -1, now), ['2026-10-01', '2026-10-31']);
assert.deepEqual(u.moved('2026-11-01', '2026-11-30', 1, now), ['2026-12-01', now]);
assert.deepEqual(u.moved('2026-12-01', now, -1, now), ['2026-11-01', '2026-11-30']);
assert.deepEqual(u.moved('2026-01-01', now, -1, now), ['2025-01-01', '2025-12-31']);
assert.deepEqual(u.moved('2026-12-01', '2026-12-01', -1, now), ['2026-11-30', '2026-11-30']);  // the 1st, looked at by itself

// Names.
assert.equal(u.modelName('claude-opus-5-5'), 'Claude Opus 5.5');
assert.equal(u.modelName('claude-haiku-4-5-20251001'), 'Claude Haiku 4.5');
assert.equal(u.modelName('claude-sonnet-5'), 'Claude Sonnet 5');
assert.equal(u.modelName('ministral-3:3b'), 'ministral-3:3b');
assert.equal(u.jobName('specialist:finance'), 'Specialists');
assert.equal(u.jobName('something-new'), 'something-new');

// Sums: a model with no price adds its tokens to what the cost leaves out.
const figures = (input, cost, unpriced = 0) => ({ requests: 1, input, output: 1, cacheRead: 2, cacheWrite: 3, searches: 0, cost, unpriced });
const rows = [{ place: 'delta', figures: figures(10, 0.5) }, { place: 'hgc', figures: figures(20, null, 26) }, { place: 'delta', figures: figures(30, 0.25) }];
const sum = u.total(rows);
assert.deepEqual([sum.requests, sum.input, sum.cost, sum.unpriced, u.tokens(sum)], [3, 60, 0.75, 26, 78]);
assert.deepEqual([...u.groups(rows, r => r.place)].map(([k, r]) => [k, r.length]), [['delta', 2], ['hgc', 1]]);

assert.deepEqual([0, 0.004, 0.126, 1234.5].map(u.money), ['$0.00', '<$0.01', '$0.13', '$1,234.50']);
assert.deepEqual([0, 0.002, 0.5, 20, 1500].map(u.moneyShort), ['$0', '$0.002', '$0.50', '$20', '$1.5K']);
console.log('ok');
