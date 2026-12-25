# A pattern language for fair API capacity

After Christopher Alexander's *A Pattern Language*. Each pattern has three parts:

- **Context:** the larger patterns it helps complete, and the smaller ones that complete it.
- **Problem:** the forces in conflict.
- **Solution:** an arrangement in which those forces no longer conflict.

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

**Solution.** Give each organization its own allowance and count only its own
requests against it. Capacity stays shared, but one client's excess now falls on
that client. Build this with *One Gate (2)*, *Refilling Allowance (4)*,
*Limited Seats (8)*, and *Limits as Settings (10)*.

*Still unresolved:* allowances are per organization, so many clients busy at once
can still exceed the total. That needs a further pattern, load shedding, which is
not built here.

## 2. One Gate

**Context.** *Fair Share (1)* only holds if no request escapes the count.

**Problem.** Every route needs protection, but route authors are thinking about
their feature, not about capacity. If each route must remember to protect itself,
one eventually forgets. Yet some routes do need their own limit.

**Solution.** Put one middleware in front of all routes, and have it look up any
special limit by the route the router chose. Routes contain no limiting code and
cannot forget it, while a costly route can still be treated differently. Place it
after *Proven Identity (3)*, and decide how it fails with *Open When Broken (9)*.

## 3. Proven Identity

**Context.** *One Gate (2)* must know whose allowance to charge.

**Problem.** The gate needs a name for each caller, and the caller is the easiest
one to ask. But a caller who picks its own name can spend another's allowance or
invent a new one. Refusing to count the nameless would leave them unlimited.

**Solution.** Take the organization only from a verified credential, and charge
everyone without one to a single small shared allowance. Names cannot be forged,
and having no name gains nothing.

## 4. Refilling Allowance

**Context.** *Fair Share (1)* needs a measure of how much each client has used.

**Problem.** Honest traffic comes in bursts, so a strict pace punishes normal
use. Overload comes from sustained traffic, so a loose limit protects nobody.
Remembering every request would settle it, but memory would grow with traffic.

**Solution.** Give each client a bucket of tokens that refills steadily up to a
fixed size. Bucket size permits the burst, refill rate caps the sustained load,
and each bucket needs only a token count and a time. A full bucket is the same as
no bucket, so idle clients can be forgotten. Refine it with *Narrower Door for
Writes (5)* and *Honest Refusal (7)*.

## 5. Narrower Door for Writes

**Context.** *Refilling Allowance (4)* treats all requests alike, but they do not
cost alike.

**Problem.** Writes usually cost more than reads, so they need a lower limit. A
limit on each route lets a client multiply its allowance by spreading writes
around. One low limit on everything would starve its reads.

**Solution.** Charge every write to one smaller allowance for the whole
organization, as well as to its total. Spreading writes gains nothing, and because
the write limit is always below the total, writes alone cannot use up the room for
reads. This depends on *All or Nothing (6)*.

## 6. All or Nothing

**Context.** *Narrower Door for Writes (5)* makes one request answer to several
limits at once.

**Problem.** Each limit must be charged, but a request refused by one may already
have been charged to another. A client retrying blocked writes would then lose
its reads to work that never ran. Checking first and charging later avoids that,
but lets two simultaneous requests spend the same token.

**Solution.** Check every limit and charge every limit as one indivisible step,
and charge none if any refuses. Refused work costs nothing, and no token is spent
twice. In one process the step is a lock; across several it is one Redis script.

## 7. Honest Refusal

**Context.** When *Refilling Allowance (4)* runs out, the client must be told.

**Problem.** The service wants a refused client to go away; the client wants its
work done. Told only "no", it retries at once, and the refusals become load of
their own.

**Solution.** Say which limit was reached and exactly when to return: a 429, the
limit's name, and a `Retry-After` computed from the refill rate and rounded up. A
client that obeys gets its work done at the earliest useful moment, which is also
the least load for the service.

## 8. Limited Seats

**Context.** *Refilling Allowance (4)* counts arrivals. *Fair Share (1)* also
depends on how long each request stays.

**Problem.** A slow request holds threads and connections until it ends. A client
well within its rate can start many slow requests together and take all of them. A
lower rate would stop that, but would also punish clients whose requests are quick.

**Solution.** Give each organization a fixed number of seats. A request takes one
on arrival and gives it back when it ends, however it ends. With none free, it is
refused at once and spends no tokens. Quick requests free their seats fast and
rarely notice; slow ones can fill only their own organization's seats.

## 9. Open When Broken

**Context.** *One Gate (2)* puts every request behind a single piece of code.

**Problem.** The gate exists to keep the service available, but standing in front
of everything, it can also take everything down. Closing on a fault turns a small
bug into an outage. Opening quietly leaves the service exposed with nobody aware.

**Solution.** If the gate itself fails, let the request through and log an error
that someone is alerted to. The service survives the fault, and the loss of
protection is brief because it is seen. The log exists here; the alert is still
to be built.

## 10. Limits as Settings

**Context.** *Fair Share (1)* needs numbers, and the right ones change with
clients and capacity.

**Problem.** During an incident, limits must change faster than a deploy. But a
quick edit is where typos happen, and a mistyped limit can block every client or
protect none.

**Solution.** Keep limits in a file the running service re-reads, and check the
whole file before using any of it. A bad edit is rejected and the last good limits
stay in force, so changing them is both fast and safe. A valid number can still be
the wrong one, so add *Rehearsal (11)*.

## 11. Rehearsal

**Context.** *Limits as Settings (10)* catches malformed limits, not mistaken ones.

**Problem.** Only real traffic shows whether a limit is right, but enforcing a
wrong one on real traffic hurts the clients it was meant to protect.

**Solution.** Run the gate in shadow: make every decision, log the refusals, and
let everything pass. Real traffic tests the limits at no cost to clients. Enforce
once the log names only those you meant to stop.
