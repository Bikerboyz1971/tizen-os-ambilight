import test from 'node:test';
import assert from 'node:assert/strict';
import { ServiceRecovery, isMissingServicePort } from '../../tv/app/src/data/serviceRecovery.ts';

function polls(r, from, to, pending = false) {
  const attempts = [];
  for (let t = from; t <= to; t += 1000) if (r.missing(t, pending)) attempts.push(t);
  return attempts;
}

test('only a genuine missing-port error qualifies', () => {
  assert.equal(isMissingServicePort({ name: 'NotFoundError' }), true);
  for (const e of [new Error('not found'), {name:'SecurityError'}, {name:'UnknownError'}, null])
    assert.equal(isMissingServicePort(e), false);
});

test('confirmed absence, no immediate restart, at most three automatic attempts', () => {
  const r = new ServiceRecovery();
  assert.deepEqual(polls(r, 0, 100000), [4000, 14000, 34000]);
});

test('short disappearance and present but silent port do not restart', () => {
  const r = new ServiceRecovery();
  assert.deepEqual(polls(r, 0, 3000), []);
  r.portPresent();
  assert.deepEqual(polls(r, 4000, 7000), []);
  r.unavailable();
  assert.deepEqual(polls(r, 8000, 11000), []);
});

test('time spent hidden does not count as consecutive missing observations', () => {
  const r = new ServiceRecovery();
  assert.deepEqual(polls(r, 0, 2000), []);
  assert.deepEqual(polls(r, 30000, 33000), []);
  assert.deepEqual(polls(r, 34000, 34000), [34000]);
});

test('pending launch prevents a competing automatic request', () => {
  const r = new ServiceRecovery();
  assert.deepEqual(polls(r, 0, 10000, true), []);
  assert.deepEqual(polls(r, 11000, 11000), [11000]);
});

test('manual pause suppresses automatic relaunch, Start restores it after grace', () => {
  const r = new ServiceRecovery();
  r.status(0, true);
  assert.deepEqual(polls(r, 1000, 20000), []);
  r.manualStart(21000);
  assert.deepEqual(polls(r, 21000, 30000), []);
  assert.deepEqual(polls(r, 31000, 31000), [31000]);
});

test('a brief recovery cannot reset the crash-loop budget; stable service can', () => {
  const r = new ServiceRecovery();
  assert.deepEqual(polls(r, 0, 34000), [4000, 14000, 34000]);
  r.status(35000, false);
  assert.deepEqual(polls(r, 36000, 45000), []);
  for (let t = 46000; t <= 56000; t += 1000) r.status(t, false);
  assert.deepEqual(polls(r, 57000, 61000), [61000]);
});
