import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { createApp } from '../src/app.js';
import { MemoryBucketStore } from '../src/bucketStore.js';
import { parseConfig, watchConfig } from '../src/config.js';

const rawConfig = () => JSON.parse(readFileSync(new URL('../config/rate-limits.json', import.meta.url), 'utf8'));
const silent = { info() {}, warn() {}, error() {} };

/** Starts the sample API on a clock the test controls. */
async function startApi(t, { edit = () => {}, ...options } = {}) {
  const raw = rawConfig();
  edit(raw);
  const clock = { ms: 0 };
  const config = parseConfig(raw);
  const app = createApp({ getConfig: () => config, now: () => clock.ms, log: silent, ...options });
  const server = app.listen(0, '127.0.0.1');
  await new Promise((resolve) => server.once('listening', resolve));
  t.after(() => {
    server.close();
    server.closeAllConnections();
  });
  const send = async (method, path, org = 'acme', headers = {}) => {
    const res = await fetch(`http://127.0.0.1:${server.address().port}${path}`, {
      method,
      headers: { ...(org && { 'X-Api-Key': `demo-key-${org}` }), ...headers },
    });
    const text = await res.text();
    return { status: res.status, headers: res.headers, body: text ? JSON.parse(text) : null };
  };
  const sendMany = async (count, ...args) => {
    const statuses = [];
    while (statuses.length < count) {
      const batch = Array.from({ length: Math.min(50, count - statuses.length) }, () => send(...args));
      statuses.push(...(await Promise.all(batch)).map((res) => res.status));
    }
    return { ok: statuses.filter((s) => s < 300).length, limited: statuses.filter((s) => s === 429).length };
  };
  return { clock, send, sendMany };
}

test('standard org gets 100 requests, then a 429 naming the limit', async (t) => {
  const { send, sendMany } = await startApi(t);
  assert.deepEqual(await sendMany(100, 'GET', '/v1/orders'), { ok: 100, limited: 0 });
  const res = await send('GET', '/v1/orders');
  assert.equal(res.status, 429);
  assert.equal(res.headers.get('retry-after'), '1');
  assert.equal(res.body.error.limit, 'org-total');
  assert.equal(res.body.error.limitPerMinute, 100);
});

test('orgs are isolated and premium gets its own threshold', async (t) => {
  const { sendMany } = await startApi(t);
  await sendMany(101, 'GET', '/v1/orders', 'acme');
  assert.deepEqual(await sendMany(501, 'GET', '/v1/orders', 'globex'), { ok: 500, limited: 1 });
});

test('a per-org override replaces the tier limit', async (t) => {
  const { sendMany } = await startApi(t);
  assert.deepEqual(await sendMany(6, 'POST', '/v1/orders', 'initech'), { ok: 5, limited: 1 });
});

test('writes share one stricter limit, and exhausting it leaves reads working', async (t) => {
  const { send, sendMany } = await startApi(t);
  await sendMany(10, 'POST', '/v1/orders');
  await sendMany(10, 'PUT', '/v1/orders/1');
  assert.deepEqual(await sendMany(11, 'DELETE', '/v1/orders/1'), { ok: 10, limited: 1 });
  assert.equal((await send('POST', '/v1/orders')).body.error.limit, 'org-write');
  // Exactly 70 left: the rejected writes above did not spend the org total.
  assert.deepEqual(await sendMany(71, 'GET', '/v1/orders'), { ok: 70, limited: 1 });
});

test('an endpoint limit cannot be dodged by spelling the path differently', async (t) => {
  const { send, sendMany } = await startApi(t);
  assert.deepEqual(await sendMany(5, 'POST', '/v1/exports'), { ok: 5, limited: 0 });
  for (const path of ['/v1/exports', '/V1/Exports', '/v1/exports/', '/v1/exports?x=1']) {
    const res = await send('POST', path);
    assert.equal(res.status, 429, path);
    assert.equal(res.body.error.limit, 'endpoint:create-export');
  }
});

test('waiting exactly Retry-After is enough, and one second less is not', async (t) => {
  const { clock, send, sendMany } = await startApi(t);
  await sendMany(5, 'POST', '/v1/exports');
  const retryAfter = Number((await send('POST', '/v1/exports')).headers.get('retry-after'));
  assert.equal(retryAfter, 12); // 5 per minute = one every 12s
  clock.ms += (retryAfter - 1) * 1000;
  assert.equal((await send('POST', '/v1/exports')).status, 429);
  clock.ms += 1000;
  assert.equal((await send('POST', '/v1/exports')).status, 202);
});

test('sustained load is held to the configured rate', async (t) => {
  const { clock, sendMany } = await startApi(t);
  await sendMany(100, 'GET', '/v1/orders'); // spend the initial burst
  let ok = 0;
  for (let second = 0; second < 180; second++) {
    clock.ms += 1000;
    ok += (await sendMany(4, 'GET', '/v1/orders')).ok; // offering 240/min
  }
  assert.equal(ok, 300); // 3 minutes at 100/min
});

test('unauthenticated traffic shares one bucket; claiming an org in a header does nothing', async (t) => {
  const { send, sendMany } = await startApi(t);
  await sendMany(30, 'GET', '/v1/orders', null);
  assert.equal((await send('GET', '/v1/orders', null, { 'X-Org-Id': 'org_globex' })).status, 429);
  assert.equal((await send('GET', '/v1/orders', 'acme')).status, 200);
});

test('exempt paths are never limited', async (t) => {
  const { sendMany } = await startApi(t);
  assert.equal((await sendMany(50, 'GET', '/healthz', null)).ok, 50);
});

test('shadow mode logs what it would block but lets it through', async (t) => {
  const lines = [];
  const { sendMany } = await startApi(t, {
    edit: (c) => (c.mode = 'shadow'),
    log: { ...silent, warn: (line) => lines.push(JSON.parse(line)) },
  });
  assert.equal((await sendMany(102, 'GET', '/v1/orders')).ok, 102);
  assert.equal(lines.length, 2);
  assert.equal(lines[0].orgId, 'org_acme');
});

test('a failing store lets requests through', async (t) => {
  const store = { consume: async () => { throw new Error('store down'); }, sweep() {} };
  const { send } = await startApi(t, { store });
  assert.equal((await send('GET', '/v1/orders')).status, 200);
});

test('sweep drops refilled buckets and keeps ones still in use', () => {
  const store = new MemoryBucketStore();
  const limit = { perMinute: 60, burst: 60 };
  for (let i = 0; i < 1000; i++) store.consume([{ key: `org${i}`, limit }], 0);
  store.consume([{ key: 'busy', limit }], 900);
  store.sweep(1000);
  assert.equal(store.size, 1);
});

test('invalid config is rejected with every problem listed', () => {
  const raw = rawConfig();
  raw.tiers.standard.write.perMinute = 100;
  raw.tiers.premium.total.perMinuet = 5;
  raw.orgs.org_x = { tier: 'gold' };
  delete raw.endpoints[0].limits.premium;
  assert.throws(() => parseConfig(raw), (err) => {
    for (const part of ['write.perMinute must be lower', 'perMinuet', '"gold"', 'must define "premium"']) {
      assert.ok(err.message.includes(part), part);
    }
    return true;
  });
});

test('config edits apply live and a broken edit keeps the last good config', async (t) => {
  const dir = mkdtempSync(join(tmpdir(), 'rate-limit-'));
  const file = join(dir, 'limits.json');
  const raw = rawConfig();
  writeFileSync(file, JSON.stringify(raw));
  let failures = 0;
  const watcher = watchConfig(file, { intervalMs: 20, log: { ...silent, error: () => failures++ } });
  t.after(() => {
    watcher.close();
    rmSync(dir, { recursive: true });
  });
  const until = async (condition) => {
    for (let i = 0; i < 200 && !condition(); i++) await new Promise((r) => setTimeout(r, 20));
    assert.ok(condition());
  };
  const standardLimit = () => watcher.get().limitsFor('org_any').total.perMinute;

  raw.tiers.standard.total.perMinute = 250;
  writeFileSync(file, JSON.stringify(raw));
  await until(() => standardLimit() === 250);

  writeFileSync(file, '{ not json');
  await until(() => failures > 0);
  assert.equal(standardLimit(), 250);
});

test('float error never rejects a client that waited the exact retry time', () => {
  for (let perMinute = 1; perMinute <= 600; perMinute++) {
    const store = new MemoryBucketStore();
    const consume = (now) => store.consume([{ key: 'org', limit: { perMinute, burst: 1 } }], now);
    let now = 123.4;
    consume(now);
    for (let i = 0; i < 5; i++) {
      now += consume(now).results[0].retryAfterMs;
      assert.ok(consume(now).allowed, `perMinute=${perMinute}`);
    }
  }
});
