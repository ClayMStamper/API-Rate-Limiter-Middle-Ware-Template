// Replays the incident in miniature: one org floods, another works normally.
import { readFileSync } from 'node:fs';
import { createApp } from '../src/app.js';
import { parseConfig } from '../src/config.js';

const raw = JSON.parse(readFileSync(new URL('../config/rate-limits.json', import.meta.url), 'utf8'));
const config = parseConfig(raw);
const silent = { info() {}, warn() {}, error: console.error };
const server = createApp({ getConfig: () => config, log: silent }).listen(0, '127.0.0.1');
await new Promise((resolve) => server.once('listening', resolve));
const base = `http://127.0.0.1:${server.address().port}`;

async function send(key, method, path, count) {
  const tally = {};
  let rejected;
  for (let i = 0; i < count; i++) {
    const res = await fetch(base + path, { method, headers: { 'X-Api-Key': key } });
    const body = await res.text();
    tally[res.status] = (tally[res.status] ?? 0) + 1;
    if (res.status === 429) rejected = { retryAfter: res.headers.get('retry-after'), body };
  }
  console.log(`${key.padEnd(17)} ${method.padEnd(4)} ${path.padEnd(11)} x${count}`, tally);
  return rejected;
}

const rejected = await send('demo-key-acme', 'POST', '/v1/orders', 300);
await send('demo-key-acme', 'GET', '/v1/orders', 50);
await send('demo-key-globex', 'GET', '/v1/orders', 200);
console.log('\nLast 429 seen by the noisy client (Retry-After: %s)\n%s', rejected.retryAfter, rejected.body);
server.close();
server.closeAllConnections();
