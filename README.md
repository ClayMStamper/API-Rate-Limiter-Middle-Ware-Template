# API rate limiter (proof of concept)

Express middleware that stops one client from consuming the API's capacity. It
checks a per-organization limit, a stricter write limit, and optional
per-endpoint limits before a request reaches any handler.

**Not ready for multiple instances.** State lives in process memory, so each
instance enforces its own copy of every limit. See [What breaks](#what-breaks).

## Run it

Needs Node 20 or later.

```
npm install
npm test
npm run demo    # one org floods, two workloads carry on
npm start       # http://localhost:3000
```

Trigger a 429 by running this six times (the export limit is 5 per minute):

```
curl -i -X POST -H "X-Api-Key: demo-key-acme" http://localhost:3000/v1/exports
```

```
HTTP/1.1 429 Too Many Requests
Retry-After: 12

{"error":{"code":"rate_limit_exceeded",
  "message":"Endpoint \"create-export\" limit of 5 requests per minute exceeded. Retry in 12s.",
  "limit":"endpoint:create-export","limitPerMinute":5,"retryAfterSeconds":12}}
```

Demo keys: `demo-key-acme` (standard), `demo-key-globex` (premium),
`demo-key-initech` (standard with a custom write limit).

## How it works

```
request -> identify org -> rate limiter -> routes
                             |-- org-total         every request
                             |-- org-write         anything but GET, HEAD, OPTIONS
                             `-- endpoint:<name>   if a configured endpoint matches
```

A request must pass every limit that applies. If any one fails, none are
charged, so rejected writes do not use up the org's read allowance.

| File | Job |
| --- | --- |
| `src/rateLimiter.js` | The middleware: picks the limits, builds the 429 |
| `src/bucketStore.js` | Token buckets in memory. This is the part Redis replaces |
| `src/config.js` | Validates and live-reloads the config |
| `src/app.js` | Sample API. Routes contain no rate-limiting code |

## Configuration

Edit `config/rate-limits.json`, or point `RATE_LIMIT_CONFIG` at another file. A
running server picks up changes within about two seconds. An invalid file stops
startup; an invalid edit to a running server is logged and ignored.

| Setting | Meaning |
| --- | --- |
| `mode` | `enforce`, or `shadow` to log what would be blocked without blocking |
| `defaultTier` | Tier for any org not listed in `orgs` |
| `tiers.<name>.total` | Limit across all of an org's requests |
| `tiers.<name>.write` | Limit across all of its writes. Must be below `total` |
| `orgs.<id>` | A `tier`, plus optional `total` or `write` overrides |
| `endpoints[]` | `name`, `method`, `path` (`:param` allowed), and a limit for every tier |
| `exemptPaths` | Paths that are never limited, such as health checks |

A limit is `{ "perMinute": 100, "burst": 100 }`. `burst` is how many requests can
arrive at once, and defaults to `perMinute`.

## Decisions and trade-offs

- **Token bucket, not a fixed window.** It needs two numbers per limit, gives an
  exact `Retry-After`, and has no window edge where every client resumes
  together. The cost: a client that has been idle can spend its full burst and
  then the refill, so its first minute can reach **twice** `perMinute`. Sustained
  traffic is held to the configured rate. Lower `burst` to tighten this.
- **Writes share one limit per org.** Separate limits per route would let a
  client multiply its allowance by spreading writes across routes.
- **No separate read limit.** Reads are bounded by `total`. Since `write` is
  always lower, a runaway write job cannot lock an org out of its own reads.
- **Org identity comes from the verified API key**, never from a header the
  client can set. Unauthenticated requests share a single small bucket.
- **Fails open.** If the limiter itself errors, the request goes through and the
  error is logged. A limiter bug should not become an outage, but protection is
  off while it lasts, so production needs an alert on that log line.

## What breaks

| Situation | What happens | What to do |
| --- | --- | --- |
| **Process restart or deploy** | Counters are lost, and every client gets a full burst again. A crash loop means almost no limiting. | Accept for a single instance. Shared store fixes it. |
| **More than one instance** | With N instances a client can get up to N times its limit. Results vary depending on which instance answers. | Stopgap: divide limits by N, which only works if load is balanced evenly. Fix: shared store. |
| **Memory growth** | One small entry per active org per limit. Entries that have fully refilled are removed each minute. Keys use org ids and rule names, never raw URLs, so a client cannot create unlimited entries. | Fine for this design. Adding per-IP or per-user limits would need a size cap. |
| **Expensive requests** | Every request costs 1. A hundred slow reports can hurt more than a thousand cheap reads. | Add endpoint limits for known heavy routes, then per-org concurrency caps or weighted costs. |
| **Many clients busy at once** | Each stays within its limit, but together they can exceed capacity. | Needs a global concurrency limit or load shedding. Not built here. |
| **Unauthenticated floods** | They exhaust the shared anonymous bucket, so valid clients are safe but other anonymous callers are blocked. Requests still reach Node. | Block at the load balancer or WAF. |

The limits in the config are the examples from the brief, not measured values.
We do not yet know that 100 per minute would have prevented last week's incident.
Run in `shadow` mode against real traffic before enforcing.

## Moving to Redis

`store.consume(checks, now)` takes every limit for a request and makes one
all-or-nothing decision. The middleware already awaits it, so routes and config
stay as they are. The new store needs:

1. **One Lua script per decision.** Separate read and write calls would let two
   instances spend the same token.
2. **Redis's clock**, not each instance's.
3. **Keys that expire** once the bucket would be full, replacing the sweep.
4. **An org hash tag in each key**, so Redis Cluster keeps an org's limits together.
5. **A short timeout.** Failing open only helps if a slow Redis counts as a
   failure. Falling back to this in-memory store is better than no limit.

The cost is a network round trip on every request and a new dependency to run.

## Testing

Tests run the real sample API over HTTP on a controlled clock. They cover each
limit, org isolation, exact `Retry-After` timing, path-spelling bypasses, shadow
mode, store failure, and config reload. Not tested: production-level load, or
more than one instance.

## AI usage

> **DRAFT. Clayton: replace this with your own account before submitting.**

- **Asked for:** I gave Claude Code the full brief and asked it to pair with me.
  It wrote the first version of the code, tests, and this README.
- **What checking turned up:** Deliberately breaking the code showed that no test
  covered the float-rounding tolerance. Without it, about half of simulated
  clients that waited exactly `Retry-After` were rejected again. A test was added.
- **Kept:** _TODO_
- **Changed or rejected, and why:** _TODO: a specific decision you made_
