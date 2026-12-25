# API rate limiter (proof of concept)

ASP.NET Core middleware that stops one client from consuming the API's capacity. It
checks a per-organization limit, a stricter write limit, and optional
per-endpoint limits before a request reaches any handler. It also caps how many
of an org's requests, and how many of its writes, can run at once.

**Not ready for multiple instances.** State lives in process memory, so each
instance enforces its own copy of every limit. See [What breaks](#what-breaks).

**Reviewing the design or contributing?** Start with [Architecture](#architecture).

## Run it

Needs the .NET 10 SDK. Run these from the repository root.

```
dotnet test
dotnet run --project src/ApiRateLimiter    # http://localhost:3000
dotnet run scripts/incident-demo.cs        # in a second terminal
```

The demo floods the API from one org while other traffic carries on:

```
acme    POST /v1/orders  x300   30 ok  270 limited
acme    GET  /v1/orders  x50    50 ok    0 limited
globex  GET  /v1/orders  x200  200 ok    0 limited

Under the rate limit, but slow (3s each) and all at once:
initech GET  /v1/reports x40    10 ok   30 limited
```

To see a 429 yourself, run this six times (the export limit is 5 per minute):

```
curl -i -X POST -H "X-Api-Key: demo-key-acme" http://localhost:3000/v1/exports
```

```
HTTP/1.1 429 Too Many Requests
Retry-After: 12

{"error":{"code":"rate_limit_exceeded",
  "message":"Endpoint create-export limit of 5 requests per minute exceeded. Retry in 12s.",
  "limit":"endpoint:create-export","retryAfterSeconds":12}}
```

Demo keys: `demo-key-acme` (standard), `demo-key-globex` (premium),
`demo-key-initech` (standard with a custom write limit).

## How it works

```
routing -> authentication -> rate limiter -> authorization -> handler
                               |-- org-concurrency        requests running right now
                               |-- org-write-concurrency  writes running right now
                               |-- org-total              every request
                               |-- org-write              all but GET, HEAD, OPTIONS
                               `-- endpoint:<name>        if a configured endpoint matches
```

A request must pass every limit that applies. If any one fails, none are
charged, so rejected writes do not use up the org's read allowance.

The limiter runs before authorization so that requests about to get a 401 are
limited too.

| File in `src/ApiRateLimiter` | Job |
| --- | --- |
| `Program.cs` | Sample API. Routes contain no rate-limiting code |
| `RateLimiting/RateLimitMiddleware.cs` | Picks the limits, builds the 429 |
| `RateLimiting/BucketStore.cs` | Token buckets in memory. This is the part Redis replaces |
| `RateLimiting/RateLimitConfig.cs` | Config schema and validation |
| `RateLimiting/RateLimitConfigSource.cs` | Live reload |
| `ApiKeyAuthentication.cs` | Stand-in for real authentication |

## Architecture

[PATTERNS.md](PATTERNS.md) is the architectural analysis. It describes the design
as 11 linked patterns, from the largest idea to the smallest. Each one gives the
conflict it settles, how it settles it, and the code that does so. Diagrams show
the request flow and the main types.

| To understand | Read |
| --- | --- |
| How a request moves through the system | [One Gate](PATTERNS.md#2-one-gate) |
| Why a refused request costs nothing | [All or Nothing](PATTERNS.md#6-all-or-nothing) |
| How slow requests are contained | [Limited Seats](PATTERNS.md#8-limited-seats) |
| What happens when the limiter fails | [Open When Broken](PATTERNS.md#9-open-when-broken) |
| How to change limits safely | [Limits as Settings](PATTERNS.md#10-limits-as-settings), [Rehearsal](PATTERNS.md#11-rehearsal) |

**Before changing behaviour,** read the pattern it belongs to and the ones it links
to, because a fix for one can break another. Update the pattern in the same commit.
If a pattern and the code disagree, one of them is a bug.

## Configuration

Edit `src/ApiRateLimiter/rate-limits.json`, or set the environment variable
`RateLimiting__ConfigFile` to another file. A
running server picks up changes within about two seconds. An invalid file stops
startup; an invalid edit to a running server is logged and ignored. Unknown
settings and routes the API does not serve count as invalid.

| Setting | Meaning |
| --- | --- |
| `defaultTier` | Tier for any org not listed in `orgs` |
| `tiers.<name>.total` | Limit across all of an org's requests |
| `tiers.<name>.write` | Limit across all of its writes. Must be below `total` |
| `tiers.<name>.maxConcurrent` | How many of an org's requests may run at once |
| `tiers.<name>.maxConcurrentWrites` | How many of those may be writes. Must be below `maxConcurrent` |
| `tiers.<name>.mode` | `enforce` (default), or `shadow` to log what would be blocked without blocking |
| `orgs.<id>` | A `tier`, plus optional overrides for any tier limit except `mode` |
| `endpoints[]` | `name`, `method`, `route` as written in code (`/v1/orders/{id}`), and a limit for every tier |
| `exemptRoutes` | Routes that are never limited, such as health checks |

A limit is `{ "perMinute": 100, "burst": 100 }`. `burst` is how many requests can
arrive at once, and defaults to `perMinute`.

## Decisions and trade-offs

- **Custom store, not .NET's built-in rate limiter.** The built-in chained limiter
  takes from each limit in turn and does not give tokens back. We sent 50 writes
  against a write limit of 5 and a total of 100: it blocked 45, but still charged
  all 50 to the total. A runaway write job would block the org's own reads. The
  cost is that we own and test this code.
- **Concurrency caps, which the brief did not ask for.** A rate limit counts
  arrivals, not work. A client within 100 per minute can still tie up the API if
  each request is slow. This costs about 40 lines, using .NET's built-in
  `ConcurrencyLimiter`, which does fit here: a released seat really is given back.
  Writes get only some of the seats, so slow writes cannot block reads. Requests
  over the cap are refused, not queued, since a queue would hold more memory just
  when the API is struggling. Their `Retry-After` is a fixed 1 second, because we
  cannot know when a seat will free up.
- **Shadow mode is set per tier.** One switch for everybody would turn off all
  protection in order to rehearse one tier. The tier in shadow is unprotected
  until it goes back to `enforce`.
- **One lock for all buckets.** A decision spans several buckets and must be
  atomic. The lock covers only arithmetic, and is simpler to get right than a
  lock per org. Revisit it if profiling shows contention.
- **Endpoint limits match the route, not the URL text.** `/V1/Exports/` reaches
  the same handler as `/v1/exports`, so it gets the same limit.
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
| **Expensive requests** | Slow ones are held back by the concurrency cap. But a request can be fast here and still costly downstream, and each still counts as 1. | Endpoint limits for known heavy routes, then weighted costs. |
| **A client retries many requests together** | All get the same `Retry-After`, but only the first few find a token. | Tell clients to retry one at a time, with some random delay. |
| **A flood of refusals** | Each one writes a log line, so an attack also floods the logs. | Count refusals in a metric and sample the log. |
| **Changing a concurrency cap live** | Requests already running count against the old cap, so an org can briefly hold seats under both. | Clears as they finish. |
| **Many clients busy at once** | Each stays within its limit, but together they can exceed capacity. | Needs a global concurrency limit or load shedding. Not built here. |
| **Unauthenticated floods** | They exhaust the shared anonymous bucket, so valid clients are safe but other anonymous callers are blocked. Requests still reach the API process. | Block at the load balancer or WAF. |

The limits in the config are the examples from the brief, not measured values.
We do not yet know that 100 per minute would have prevented last week's incident.
Run each tier in `shadow` mode against real traffic before enforcing.

## Moving to Redis

`IBucketStore.ConsumeAsync` takes every limit for a request and makes one
all-or-nothing decision. Routes, config and middleware stay as they are. The new
store needs:

1. **One Lua script per decision.** Separate read and write calls would let two
   instances spend the same token.
2. **Redis's clock**, not each instance's.
3. **Keys that expire** once the bucket would be full, replacing the sweep.
4. **An org hash tag in each key**, so Redis Cluster keeps an org's limits together.
5. **A short timeout.** Failing open only helps if a slow Redis counts as a
   failure. Falling back to this in-memory store is better than no limit.

Concurrency caps are harder to share. A server that crashes never gives its seats
back, so shared seats need an expiry that running requests keep renewing. Until
then, a cap per instance still protects that instance.

The cost is a network round trip on every request and a new dependency to run.

## Testing

Tests run the real sample API in memory on a controlled clock. They cover each
limit, org isolation, exact `Retry-After` timing, path-spelling bypasses,
parallel requests, concurrency caps and seat release, shadow mode, store failure, and config validation and reload.

We also broke the code on purpose, for example by removing the lock or charging
rejected requests, and confirmed that tests fail each time. Not tested:
production-level load, or more than one instance.

## AI usage

I worked with Claude Code. It wrote the code, tests and docs; I directed and
reviewed them. I prepared this version before starting the timed challenge.

**What I asked for**

1. I gave Claude the full brief so it had the context, then asked for a first
   solution. I read through that version and its documentation in VS Code.
2. I asked for a pattern language in the style of Christopher Alexander: a
   hierarchy of context, problem and solution, where each larger idea contains
   smaller ones. I also asked for diagrams of the control, execution and data flow.

**What I changed**

I had Claude replace its first implementation, in Node, with C#. I read C# more
fluently and can recognize its structure at a large scale, so I could review the
design properly.

That choice had a cost. Node runs this code on a single thread, so checking and
charging a limit cannot be interrupted. C# handles requests in parallel, so the
same step needs an explicit lock, which became the main point of fragility. I made
sure it was covered in two ways:

- **By structure:** every read and write of the buckets happens under one lock.
- **By tests:** we removed the lock on purpose and confirmed that tests fail.

**What I kept**

- **The overall design,** after reviewing its structure, documentation and tests.
- **The pattern language,** because it gives both the model and the team a compass.
  Anyone can enter at the level of detail they need, from the largest idea down to
  a specific line of code, and see the problem, the solution and where it fits.
