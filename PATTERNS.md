# A pattern language for fair API capacity

After Christopher Alexander's *A Pattern Language*. Each pattern has three parts:

- **Context:** the larger patterns it helps complete, and the smaller ones that complete it.
- **Problem:** the forces in conflict.
- **Solution:** an arrangement in which those forces no longer conflict.

Notes marked **In code** show where each force appears and where it is resolved.
If a line number has drifted, search for the name beside it. Diagrams appear only where
order or structure matters; GitHub draws them in the page.

The patterns run from largest to smallest. Read down to build the system, or up
to see why a part exists.

```
1 Fair Share
|-- 2 One Gate
|   |-- 3 Proven Identity
|   `-- 9 Open When Broken
|-- 4 Refilling Allowance
|   |-- 5 Narrower Door for Writes
|   |   `-- 6 All or Nothing
|   `-- 7 Honest Refusal
|-- 8 Limited Seats
`-- 10 Limits as Settings
    `-- 11 Rehearsal
```

---

## 1. Fair Share

**Context.** This is the largest pattern here. It belongs to any service whose
clients draw on the same capacity.

**Problem.** Clients share capacity because that is cheaper than giving each
their own. But no client can see the others, so an automated job takes all it
can, and everyone else pays for it.

> **In code:** the demo recreates this. One org sends 300 writes
> ([incident-demo.cs:8](scripts/incident-demo.cs#L8)), then another works normally
> ([incident-demo.cs:10](scripts/incident-demo.cs#L10)).

**Solution.** Give each organization its own allowance and count only its own
requests against it. Capacity stays shared, but one client's excess now falls on
that client. Build this with *One Gate (2)*, *Refilling Allowance (4)*,
*Limited Seats (8)*, and *Limits as Settings (10)*.

> **In code:** `BucketKey` ([BucketStore.cs:4](src/ApiRateLimiter/RateLimiting/BucketStore.cs#L4)) puts the org id in
> every bucket's key, so no two orgs share a count. `LimitsFor` ([RateLimitConfig.cs:47](src/ApiRateLimiter/RateLimiting/RateLimitConfig.cs#L47))
> finds each org's allowance.

*Still unresolved:* allowances are per organization, so many clients busy at once
can still exceed the total. That needs a further pattern, load shedding, which is
not built here.

## 2. One Gate

**Context.** *Fair Share (1)* only holds if no request escapes the count.

**Problem.** Every route needs protection, but route authors are thinking about
their feature, not about capacity. If each route must remember to protect itself,
one eventually forgets. Yet some routes do need their own limit.

> **In code:** the sample API maps seven `/v1` routes, starting at [Program.cs:21](src/ApiRateLimiter/Program.cs#L21),
> and none mentions limits. Yet `/v1/exports` needs a tighter one ([rate-limits.json:16](src/ApiRateLimiter/rate-limits.json#L16)).

**Solution.** Put one middleware in front of all routes, and have it look up any
special limit by the route the router chose. Routes contain no limiting code and
cannot forget it, while a costly route can still be treated differently. The only
way past is a short list of exempt routes, meant for cheap health checks. Place it
after *Proven Identity (3)*, and decide how it fails with *Open When Broken (9)*.

> **In code:** one line installs the gate: `UseApiRateLimiting` ([Program.cs:14](src/ApiRateLimiter/Program.cs#L14)).
> `CheckAsync` ([RateLimitMiddleware.cs:49](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L49)) asks `ApiRoutes.PatternOf` ([ApiRoutes.cs:7](src/ApiRateLimiter/RateLimiting/ApiRoutes.cs#L7))
> which route was chosen, and `LimitsThatApply` ([RateLimitMiddleware.cs:120](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L120)) adds any limit set for it.

Execution flow: the path of one request through `Program.cs`.

```mermaid
flowchart LR
    Request --> Routing[Routing<br/>picks the route]
    Routing --> Auth[Authentication<br/>finds the org]
    Auth --> Gate{Gate<br/>InvokeAsync}
    Gate -->|allowed| Authz[Authorization]
    Gate -->|refused| R429[429]
    Authz -->|has an org| Handler[Route handler]
    Authz -->|no org| R401[401]
```

Class diagram: what the gate relies on.

```mermaid
classDiagram
    class RateLimitMiddleware {
        -PartitionedRateLimiter _seats
        +InvokeAsync(HttpContext)
        -CheckAsync()
        -TakeSeats()
        -SpendTokensAsync()
    }
    class RateLimitConfigSource {
        +RateLimitConfig Current
        -ReloadIfChanged()
    }
    class IBucketStore {
        <<interface>>
        +ConsumeAsync(checks) Decision
    }
    class MemoryBucketStore {
        -Lock _gate
        -Dictionary _buckets
        -Consume(checks) Decision
        -Sweep()
    }
    RateLimitMiddleware --> RateLimitConfigSource : reads limits
    RateLimitMiddleware --> IBucketStore : spends tokens
    IBucketStore <|.. MemoryBucketStore
```

## 3. Proven Identity

**Context.** *One Gate (2)* must know whose allowance to charge.

**Problem.** The gate needs a name for each caller, and the caller is the easiest
one to ask. But a caller who picks its own name can spend another's allowance or
invent a new one. Refusing to count the nameless would leave them unlimited.

> **In code:** a test sends a forged `X-Org-Id` header to borrow another org's
> allowance ([RateLimitingTests.cs:117](tests/ApiRateLimiter.Tests/RateLimitingTests.cs#L117)).

**Solution.** Take the organization only from a verified credential, and charge
everyone without one to a single small shared allowance. Names cannot be forged,
and having no name gains nothing.

> **In code:** `HandleAuthenticateAsync` ([ApiKeyAuthentication.cs:26](src/ApiRateLimiter/ApiKeyAuthentication.cs#L26)) sets the
> `org_id` claim from the API key, and the gate reads only that claim
> ([RateLimitMiddleware.cs:59](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L59)). No claim means the `anonymous` tier
> ([RateLimitConfig.cs:49](src/ApiRateLimiter/RateLimiting/RateLimitConfig.cs#L49)).

## 4. Refilling Allowance

**Context.** *Fair Share (1)* needs a measure of how much each client has used.

**Problem.** Honest traffic comes in bursts, so a strict pace punishes normal
use. Overload comes from sustained traffic, so a loose limit protects nobody.
Remembering every request would settle it, but memory would grow with traffic.

> **In code:** `Limit` ([RateLimitConfig.cs:10](src/ApiRateLimiter/RateLimiting/RateLimitConfig.cs#L10)) holds the two opposing needs as
> two numbers: `Burst` for honest peaks and `PerMinute` for sustained load.

**Solution.** Give each client a bucket of tokens that refills steadily up to a
fixed size. Bucket size permits the burst, refill rate caps the sustained load,
and each bucket needs only a token count and a time. A full bucket is the same as
no bucket, so idle clients can be forgotten. Refine it with *Narrower Door for
Writes (5)* and *Honest Refusal (7)*.

> **In code:** `TokensAt` ([BucketStore.cs:100](src/ApiRateLimiter/RateLimiting/BucketStore.cs#L100)) works out the refill only when
> asked, from the stored `Bucket` ([BucketStore.cs:26](src/ApiRateLimiter/RateLimiting/BucketStore.cs#L26)). `Sweep`
> ([BucketStore.cs:88](src/ApiRateLimiter/RateLimiting/BucketStore.cs#L88)) forgets full buckets.

## 5. Narrower Door for Writes

**Context.** *Refilling Allowance (4)* treats all requests alike, but they do not
cost alike.

**Problem.** Writes usually cost more than reads, so they need a lower limit. A
limit on each route lets a client multiply its allowance by spreading writes
around. One low limit on everything would starve its reads.

> **In code:** orders can be written through POST, PUT and DELETE, starting at
> [Program.cs:22](src/ApiRateLimiter/Program.cs#L22). A limit on each would triple the allowance.

**Solution.** Charge every write to one smaller allowance for the whole
organization, as well as to its total. Spreading writes gains nothing, and because
the write limit is always below the total, writes alone cannot use up the tokens
for reads. This depends on *All or Nothing (6)*. Slow writes can still take up all
the time, which *Limited Seats (8)* prevents.

> **In code:** `LimitsThatApply` adds the same `org-write` limit to every request
> that is not a read ([RateLimitMiddleware.cs:124](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L124)). `ValidateTier` rejects a write limit that
> is not below the total ([RateLimitConfig.cs:128](src/ApiRateLimiter/RateLimiting/RateLimitConfig.cs#L128)).

## 6. All or Nothing

**Context.** *Narrower Door for Writes (5)* makes one request answer to several
limits at once.

**Problem.** Each limit must be charged, but a request refused by one may already
have been charged to another. A client retrying blocked writes would then lose
its reads to work that never ran. Checking first and charging later avoids that,
but lets two simultaneous requests spend the same token.

> **In code:** a POST to `/v1/exports` must pass three buckets at once: `org-total`,
> `org-write` and `endpoint:create-export`. They are gathered at [RateLimitMiddleware.cs:99](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L99).

**Solution.** Check every token limit and charge every one as one indivisible step,
and charge none if any refuses. Refused work costs nothing, and no token is spent
twice. In one process the step is a lock; across several it is one Redis script.
*Limited Seats (8)* needs no such step, because a seat can be given back.

> **In code:** `Consume` ([BucketStore.cs:49](src/ApiRateLimiter/RateLimiting/BucketStore.cs#L49)) takes the lock, checks every
> bucket ([BucketStore.cs:62](src/ApiRateLimiter/RateLimiting/BucketStore.cs#L62)), and charges them only if all passed
> ([BucketStore.cs:66](src/ApiRateLimiter/RateLimiting/BucketStore.cs#L66)). `IBucketStore` ([BucketStore.cs:16](src/ApiRateLimiter/RateLimiting/BucketStore.cs#L16)) is where
> Redis would take over.

Control flow: `Consume`. Everything inside the box happens under one lock.

```mermaid
flowchart TD
    Checks[All limits for one request] --> Lock
    subgraph Lock["lock (_gate)"]
        Refill[Work out tokens in every bucket] --> All{Does every bucket<br/>have a token?}
        All -->|yes| Charge[Take one from each]
        All -->|no| Leave[Take none]
    end
    Charge --> Allowed[Allowed]
    Leave --> Refused[Refused, with a wait time<br/>for each empty bucket]
```

## 7. Honest Refusal

**Context.** When *Refilling Allowance (4)* runs out, the client must be told.

**Problem.** The service wants a refused client to go away; the client wants its
work done. Told only "no", it retries at once, and the refusals become load of
their own.

> **In code:** several limits can refuse the same request, each with its own wait.
> Reporting the shorter one would send the client back too early, so headers and body
> both describe the one that clears last ([RateLimitMiddleware.cs:105](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L105)).

**Solution.** Say which limit was reached and the earliest moment another token will
exist: a 429, the limit's name, and a `Retry-After` computed from the refill rate and
rounded up. A client with one request waiting succeeds by obeying, and returning any
sooner gains it nothing.

*Still unresolved:* a client with many requests waiting is told the same moment for
all of them, though only the first few will find a token. Such clients should retry one
at a time. When no seat is free (8), the moment cannot be known, so the wait is a
fixed guess of one second.

> **In code:** `TimeUntilToken` ([BucketStore.cs:108](src/ApiRateLimiter/RateLimiting/BucketStore.cs#L108)) computes the
> wait and rounds it up. `Reject` ([RateLimitMiddleware.cs:116](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L116)) names the limit,
> and `Retry-After` is set at [RateLimitMiddleware.cs:36](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L36).

## 8. Limited Seats

**Context.** *Refilling Allowance (4)* counts arrivals. *Fair Share (1)* also
depends on how long each request stays.

**Problem.** A slow request holds threads and connections until it ends. A client
well within its rate can start many slow requests together and take all of them. A
lower rate would stop that, but would also punish clients whose requests are quick.
One shared pool of seats has the same flaw one level down: slow writes could fill it
and shut an organization out of its own reads, undoing *Narrower Door for Writes (5)*.

> **In code:** `/v1/reports` ([Program.cs:25](src/ApiRateLimiter/Program.cs#L25)) and `/v1/imports`
> ([Program.cs:30](src/ApiRateLimiter/Program.cs#L30)) each take three seconds. The demo sends 40 reports at once
> ([incident-demo.cs:13](scripts/incident-demo.cs#L13)), all within the rate limit.

**Solution.** Give each organization a fixed number of seats. A request takes one
on arrival and gives it back when it ends, however it ends. With none free, it is
refused at once and spends no tokens. Quick requests free their seats fast and
rarely notice; slow ones can fill only their own organization's seats. Let writes
use only some of the seats, so reads always have the rest.

*Still unresolved:* seats are counted on each server. Sharing them is harder than
sharing tokens, because a server that crashes never gives its seats back.

> **In code:** `_seats` ([RateLimitMiddleware.cs:20](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L20)) holds the pools.
> `TakeSeats` ([RateLimitMiddleware.cs:80](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L80)) runs before any tokens are spent
> ([RateLimitMiddleware.cs:63](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L63)), and makes writes take a seat from their own smaller pool first
> ([RateLimitMiddleware.cs:84](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L84)). The `finally` in `InvokeAsync` ([RateLimitMiddleware.cs:42](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L42)) returns them.

Execution flow: how long a seat is held. The rate checks are left out.

```mermaid
sequenceDiagram
    participant Client
    participant Gate as Gate (InvokeAsync)
    participant Seats as Seats (_seats)
    participant Handler as Route handler
    Client->>Gate: request
    Gate->>Seats: TakeSeats (a write needs two)
    alt seats free
        Seats-->>Gate: seats
        Gate->>Handler: next(context)
        Note over Seats,Handler: Seat held while the handler runs
        Handler-->>Gate: success, error or disconnect
        Gate->>Seats: seats returned by finally
        Gate-->>Client: response, if still connected
    else no seat free
        Seats-->>Gate: none
        Gate-->>Client: 429, no tokens spent
    end
```

## 9. Open When Broken

**Context.** *One Gate (2)* puts every request behind a single piece of code.

**Problem.** The gate exists to keep the service available, but standing in front
of everything, it can also take everything down. Closing on a fault turns a small
bug into an outage. Opening quietly leaves the service exposed with nobody aware.

> **In code:** every request passes through `InvokeAsync` ([RateLimitMiddleware.cs:24](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L24)), so
> an uncaught error there would fail every route.

**Solution.** If the gate itself fails, let the request through and log an error
that someone is alerted to. The service survives the fault, and the loss of
protection is brief because it is seen. The log exists here; the alert is still
to be built. A gate that hangs is as closed as one that refuses, so a remote store
would also need a short timeout.

> **In code:** the `catch` in `CheckAsync` logs the fault ([RateLimitMiddleware.cs:75](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L75))
> and the request carries on. That `try` covers only the limiter, so errors from the
> routes themselves still surface.

Control flow: `InvokeAsync` and `CheckAsync`. Every path ends in the route or a 429; a fault in the
gate always leads to the route.

```mermaid
flowchart TD
    Start[Request] --> Exempt{Exempt route?}
    Exempt -->|yes| Next[Run the route]
    Exempt -->|no| Check{Seat free and<br/>all rates allow?}
    Check -->|yes| Next
    Check -->|no| Log[Log a warning]
    Log --> Shadow{Shadow mode?}
    Shadow -->|yes| Next
    Shadow -->|no| R429[429]
    Check -. exception .-> Fault[Log an error]
    Fault --> Next
```

## 10. Limits as Settings

**Context.** *Fair Share (1)* needs numbers, and the right ones change with
clients and capacity.

**Problem.** During an incident, limits must change faster than a deploy. But a
quick edit is where typos happen, and a mistyped limit can block every client or
protect none.

> **In code:** the numbers live in `rate-limits.json` ([rate-limits.json:3](src/ApiRateLimiter/rate-limits.json#L3)). A test writes a
> broken file while the API is running ([RateLimitingTests.cs:167](tests/ApiRateLimiter.Tests/RateLimitingTests.cs#L167)).

**Solution.** Keep limits in a file the running service re-reads, and check the
whole file before using any of it. A bad edit is rejected and the last good limits
stay in force, so changing them is both fast and safe. A valid number can still be
the wrong one, so add *Rehearsal (11)*.

> **In code:** `ReloadIfChanged` ([RateLimitConfigSource.cs:34](src/ApiRateLimiter/RateLimiting/RateLimitConfigSource.cs#L34)) re-reads the file every
> two seconds, and replaces `_current` only after `Parse` succeeds
> ([RateLimitConfigSource.cs:41](src/ApiRateLimiter/RateLimiting/RateLimitConfigSource.cs#L41)). `Validate`
> ([RateLimitConfig.cs:74](src/ApiRateLimiter/RateLimiting/RateLimitConfig.cs#L74)) reports every problem at once.

Data flow: how an edit reaches requests.

```mermaid
flowchart LR
    File[(rate-limits.json)] -->|every 2 seconds| Reload[ReloadIfChanged]
    Reload -->|text changed| Parse{Parse:<br/>valid?}
    Parse -->|yes| Current[(_current)]
    Parse -->|no| Log[Log an error,<br/>leave _current alone]
    Current -->|read once per request| Gate[InvokeAsync]
```

Class diagram: the shape of `rate-limits.json`. An org setting left out falls back
to its tier.

```mermaid
classDiagram
    direction LR
    class RateLimitConfig {
        +string DefaultTier
        +string[] ExemptRoutes
        +LimitsFor(orgId)
        +Parse(json, knownRoutes)$
    }
    class TierLimits {
        +Limit Total
        +Limit Write
        +int MaxConcurrent
        +int MaxConcurrentWrites
        +RateLimitMode Mode
    }
    class OrgLimits {
        +string? Tier
        +Limit? Total
        +Limit? Write
        +int? MaxConcurrent
        +int? MaxConcurrentWrites
    }
    class EndpointLimit {
        +string Name
        +string Method
        +string Route
    }
    class Limit {
        +double PerMinute
        +double? Burst
    }
    RateLimitConfig *-- "1..*" TierLimits : Tiers, by name
    RateLimitConfig *-- "0..*" OrgLimits : Orgs, by id
    RateLimitConfig *-- "0..*" EndpointLimit : Endpoints
    TierLimits *-- "2" Limit
    OrgLimits *-- "0..2" Limit
    EndpointLimit *-- "1..*" Limit : Limits, by tier
```

## 11. Rehearsal

**Context.** *Limits as Settings (10)* catches malformed limits, not mistaken ones.

**Problem.** Only real traffic shows whether a limit is right, but enforcing a
wrong one on real traffic hurts the clients it was meant to protect. Lifting
enforcement for everyone while you test would expose those whose limits already work.

> **In code:** `Validate` can tell that a limit of 100 is well formed, but not that a
> client needs 150. The shipped caps of 10 and 50 ([rate-limits.json:6](src/ApiRateLimiter/rate-limits.json#L6)) are guesses too.

**Solution.** Run one tier at a time in shadow: make every decision, log the
refusals, and let that tier pass. Real traffic tests the limits without refusing
anyone, and other tiers stay protected. Enforce once the log names only those you
meant to stop. Until then the rehearsing tier has no protection, so keep it short.

> **In code:** `Mode` belongs to a tier ([RateLimitConfig.cs:21](src/ApiRateLimiter/RateLimiting/RateLimitConfig.cs#L21)). With
> `"mode": "shadow"`, the refusal is still decided and logged ([RateLimitMiddleware.cs:67](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L67)), then
> dropped ([RateLimitMiddleware.cs:70](src/ApiRateLimiter/RateLimiting/RateLimitMiddleware.cs#L70)).
