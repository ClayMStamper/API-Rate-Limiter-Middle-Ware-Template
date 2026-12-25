import { performance } from 'node:perf_hooks';
import { MemoryBucketStore } from './bucketStore.js';

const READ_METHODS = new Set(['GET', 'HEAD', 'OPTIONS']);

/**
 * Express middleware. Mount once, after authentication and before routes.
 *
 * @param {object} options
 * @param {() => object} options.getConfig returns the current parsed config
 * @param {(req) => string | null | undefined} options.getOrgId the *authenticated* org
 */
export function rateLimiter({
  getConfig,
  getOrgId,
  store = new MemoryBucketStore(),
  now = () => performance.now(), // Monotonic: an NTP step can't refill or freeze buckets.
  sweepIntervalMs = 60_000,
  log = console,
}) {
  setInterval(() => store.sweep(now()), sweepIntervalMs).unref();

  return async function rateLimit(req, res, next) {
    let rejection = null;
    try {
      rejection = await evaluate(req, res);
    } catch (err) {
      // Fail open: a limiter fault should not become a full API outage.
      log.error('[rate-limit] check failed, allowing request', err);
    }
    if (!rejection) return next();
    res.status(429).set('Retry-After', String(rejection.retryAfterSeconds)).json({ error: rejection });
  };

  async function evaluate(req, res) {
    const config = getConfig();
    const path = req.originalUrl.split('?')[0]; // req.path loses its prefix under a mounted router.
    if (config.isExempt(path)) return null;

    const orgId = getOrgId(req) ?? null;
    const checks = checksFor(config, orgId, req.method, path);
    const { allowed, results } = await store.consume(checks, now());

    const outcomes = checks.map((check, i) => ({ ...check, ...results[i] }));
    const tightest = outcomes.reduce((a, b) => (b.remaining < a.remaining ? b : a));
    res.set('X-RateLimit-Limit', String(tightest.limit.perMinute));
    res.set('X-RateLimit-Remaining', String(tightest.remaining));
    if (allowed) return null;

    // Several limits can be exhausted at once; report the one that clears last.
    const blocking = outcomes.reduce((a, b) => (b.retryAfterMs > a.retryAfterMs ? b : a));
    const retryAfterSeconds = Math.max(1, Math.ceil(blocking.retryAfterMs / 1000));
    log.warn(
      JSON.stringify({ event: 'rate_limited', mode: config.mode, orgId, limit: blocking.name, method: req.method, path }),
    );
    if (config.mode === 'shadow') return null;

    return {
      code: 'rate_limit_exceeded',
      message: `${blocking.description} limit of ${blocking.limit.perMinute} requests per minute exceeded. Retry in ${retryAfterSeconds}s.`,
      limit: blocking.name,
      limitPerMinute: blocking.limit.perMinute,
      retryAfterSeconds,
    };
  }
}

/** Every limit that applies to this request. All must pass. */
function checksFor(config, orgId, method, path) {
  const limits = config.limitsFor(orgId);
  // JSON keeps ids from colliding with each other or with the anonymous bucket.
  const check = (name, description, limit) => ({ key: JSON.stringify([orgId, name]), name, description, limit });

  const checks = [check('org-total', 'Organization', limits.total)];
  if (!READ_METHODS.has(method)) checks.push(check('org-write', 'Write', limits.write));
  for (const rule of config.endpoints) {
    if (rule.method === method && rule.matches(path)) {
      checks.push(check(`endpoint:${rule.name}`, `Endpoint "${rule.name}"`, rule.limits.get(limits.tier)));
    }
  }
  return checks;
}
