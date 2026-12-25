# API rate limiter

ASP.NET Core middleware (.NET 10, C#). A proof of concept: prefer less code over
more features. `README.md` explains the design; `PATTERNS.md` explains the forces
behind it.

## Commands

- Test: `dotnet test` (about a second)
- Run: `dotnet run --project src/ApiRateLimiter` (port 3000)
- Demo, with the API running: `dotnet run scripts/incident-demo.cs`

## Rules that must stay true

- Routes contain no rate-limiting code.
- A refused request spends no tokens from any limit.
- Checking and charging happen as one step, under one lock.
- The org id comes from an authenticated claim, never a header the client sets.
- Order: authentication, then rate limiting, then authorization.
- A concurrency seat is released however the request ends.
- Neither fast writes nor slow writes can stop an org from reading.
- A 429's headers and body describe the same limit.
- `Retry-After` is never too short: waiting exactly that long is
  enough for the next request. The
  concurrency cap is the exception, since nobody knows when a seat will free up.
- A limiter fault lets the request through and logs an error.

## Working here

- Before adding anything the brief does not ask for, say what it costs and ask.
- For a design choice with real trade-offs, give two options and a recommendation
  in a few lines, then wait for the decision.
- A new test must be seen to fail when the code it covers is broken.
- A change to behaviour also changes `PATTERNS.md`: its claims, citations and
  diagrams. If a pattern and the code disagree, one of them is a bug.
- Claims in the docs must come from something that was run.
- One commit per decision, with the reason in the message.

## Traps already hit

- `WebApplicationFactory` starts its server lazily. Concurrent first requests
  start several, each with its own counters. Touch `Server` first.
- `TimeSpan` truncates to 100ns, so round retry times up.
- .NET's built-in chained rate limiter keeps the tokens of refused requests. Its
  `ConcurrencyLimiter` does return seats.
- `Response.RegisterForDispose` runs after the response is sent, so seats
  released that way can wrongly refuse a client's next request.
