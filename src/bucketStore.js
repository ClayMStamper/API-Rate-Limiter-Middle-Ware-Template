const MINUTE_MS = 60_000;
const EPSILON = 1e-9; // Absorbs float error so waiting exactly Retry-After works.

/**
 * In-memory token buckets.
 *
 * consume() is the seam for a shared store: it takes every limit a request must
 * satisfy and decides once, atomically. Here that is free, because the function
 * is synchronous and Node runs it to completion. In Redis it is one Lua script.
 */
export class MemoryBucketStore {
  #buckets = new Map(); // key -> { tokens, updatedAt, perMinute, burst }

  /**
   * @param {{key: string, limit: {perMinute: number, burst: number}}[]} checks
   * @param {number} now monotonic milliseconds
   * @returns {{allowed: boolean, results: {remaining: number, retryAfterMs: number}[]}}
   */
  consume(checks, now) {
    const levels = checks.map(({ key, limit }) => this.#level(key, limit, now));
    const allowed = levels.every((tokens) => tokens >= 1 - EPSILON);

    // All or nothing: a request rejected by one limit must not spend the others.
    if (allowed) {
      checks.forEach(({ key, limit }, i) => {
        levels[i] = Math.max(0, levels[i] - 1);
        this.#buckets.set(key, { tokens: levels[i], updatedAt: now, ...limit });
      });
    }

    return {
      allowed,
      results: checks.map(({ limit }, i) => ({
        remaining: Math.floor(levels[i] + EPSILON),
        retryAfterMs: allowed || levels[i] >= 1 - EPSILON ? 0 : ((1 - levels[i]) * MINUTE_MS) / limit.perMinute,
      })),
    };
  }

  /** A full bucket is identical to an absent one, so dropping it loses nothing. */
  sweep(now) {
    for (const [key, bucket] of this.#buckets) {
      if (this.#level(key, bucket, now) >= bucket.burst) this.#buckets.delete(key);
    }
  }

  get size() {
    return this.#buckets.size;
  }

  #level(key, { perMinute, burst }, now) {
    const bucket = this.#buckets.get(key);
    if (!bucket) return burst;
    return Math.min(burst, bucket.tokens + ((now - bucket.updatedAt) * perMinute) / MINUTE_MS);
  }
}
