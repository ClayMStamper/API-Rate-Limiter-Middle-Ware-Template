import { readFileSync, watchFile, unwatchFile } from 'node:fs';

/**
 * Parses and validates raw config. Throws one error listing every problem, so a
 * typo fails at deploy time instead of silently disabling a limit.
 */
export function parseConfig(raw) {
  const errors = [];
  const isObject = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);

  const knownKeys = (value, keys, at) => {
    if (!isObject(value)) {
      errors.push(`${at} must be an object`);
      return {};
    }
    for (const key of Object.keys(value)) {
      if (!keys.includes(key)) errors.push(`${at}.${key} is not a recognised setting`);
    }
    return value;
  };

  const limit = (value, at) => {
    const { perMinute, burst = perMinute } = knownKeys(value, ['perMinute', 'burst'], at);
    if (!(Number.isFinite(perMinute) && perMinute > 0)) errors.push(`${at}.perMinute must be a number > 0`);
    // A burst below 1 could never admit a request.
    if (!(Number.isFinite(burst) && burst >= 1)) errors.push(`${at}.burst must be a number >= 1`);
    return { perMinute, burst };
  };

  const writeStricterThanTotal = ({ total, write }, at) => {
    if (write.perMinute >= total.perMinute) errors.push(`${at}: write.perMinute must be lower than total.perMinute`);
  };

  const top = knownKeys(raw, ['mode', 'defaultTier', 'tiers', 'orgs', 'endpoints', 'exemptPaths'], 'config');
  const { mode = 'enforce', defaultTier, orgs = {}, endpoints = [], exemptPaths = [] } = top;

  if (!['enforce', 'shadow'].includes(mode)) errors.push('config.mode must be "enforce" or "shadow"');

  const tiers = new Map();
  for (const [name, value] of Object.entries(isObject(top.tiers) ? top.tiers : {})) {
    const at = `tiers.${name}`;
    const tier = knownKeys(value, ['total', 'write'], at);
    const parsed = { total: limit(tier.total, `${at}.total`), write: limit(tier.write, `${at}.write`) };
    writeStricterThanTotal(parsed, at);
    tiers.set(name, parsed);
  }
  for (const required of new Set([defaultTier, 'anonymous'])) {
    if (!tiers.has(required)) errors.push(`tiers must define "${required}"`);
  }

  const parsedOrgs = new Map();
  for (const [id, value] of Object.entries(isObject(orgs) ? orgs : knownKeys(orgs, [], 'orgs'))) {
    const at = `orgs.${id}`;
    const org = knownKeys(value, ['tier', 'total', 'write'], at);
    const tierName = org.tier ?? defaultTier;
    const tier = tiers.get(tierName);
    if (!tier) {
      errors.push(`${at}.tier "${tierName}" is not defined in tiers`);
      continue;
    }
    const parsed = {
      tier: tierName,
      total: org.total ? limit(org.total, `${at}.total`) : tier.total,
      write: org.write ? limit(org.write, `${at}.write`) : tier.write,
    };
    writeStricterThanTotal(parsed, at);
    parsedOrgs.set(id, parsed);
  }

  if (!Array.isArray(endpoints)) errors.push('config.endpoints must be an array');
  const names = new Set();
  const parsedEndpoints = (Array.isArray(endpoints) ? endpoints : []).map((value, i) => {
    const at = `endpoints[${i}]`;
    const rule = knownKeys(value, ['name', 'method', 'path', 'limits'], at);
    if (!rule.name || names.has(rule.name)) errors.push(`${at}.name must be present and unique`);
    names.add(rule.name);
    if (!/^[A-Z]+$/.test(rule.method ?? '')) errors.push(`${at}.method must be an upper-case HTTP method`);
    if (!String(rule.path ?? '').startsWith('/')) errors.push(`${at}.path must start with "/"`);
    const limits = new Map();
    // Every tier must be listed: a missing one would mean "unlimited" by accident.
    for (const tierName of Object.keys(knownKeys(rule.limits, [...tiers.keys()], `${at}.limits`))) {
      limits.set(tierName, limit(rule.limits[tierName], `${at}.limits.${tierName}`));
    }
    for (const tierName of tiers.keys()) {
      if (!limits.has(tierName)) errors.push(`${at}.limits must define "${tierName}"`);
    }
    return { name: rule.name, method: rule.method, matches: pathMatcher(String(rule.path)), limits };
  });

  if (!Array.isArray(exemptPaths) || exemptPaths.some((p) => typeof p !== 'string')) {
    errors.push('config.exemptPaths must be an array of strings');
  }
  if (errors.length) throw new Error(`Invalid rate limit config:\n  - ${errors.join('\n  - ')}`);

  const exemptMatchers = exemptPaths.map(pathMatcher);
  return {
    mode,
    endpoints: parsedEndpoints,
    isExempt: (path) => exemptMatchers.some((matches) => matches(path)),
    limitsFor: (orgId) =>
      orgId === null
        ? { tier: 'anonymous', ...tiers.get('anonymous') }
        : (parsedOrgs.get(orgId) ?? { tier: defaultTier, ...tiers.get(defaultTier) }),
  };
}

/**
 * Matches like Express's default router: case-insensitive, trailing slash
 * ignored, ":param" matches one segment. If this were stricter than the router,
 * POST /V1/Exports/ would reach the handler while skipping its limit.
 */
export function pathMatcher(pattern) {
  const body = pattern
    .replace(/\/$/, '')
    .split('/')
    .map((s) => (s.startsWith(':') ? '[^/]+' : s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')))
    .join('/');
  const regex = new RegExp(`^${body}/?$`, 'i');
  return (path) => regex.test(path);
}

/**
 * Loads config from disk and re-reads it when the file changes. A bad edit is
 * logged and the last good config stays live.
 */
export function watchConfig(file, { intervalMs = 2000, log = console } = {}) {
  const load = () => parseConfig(JSON.parse(readFileSync(file, 'utf8')));
  let current = load(); // Startup is allowed to throw: never boot with bad limits.
  const onChange = () => {
    try {
      current = load();
      log.info(`[rate-limit] reloaded ${file}`);
    } catch (err) {
      log.error(`[rate-limit] keeping previous config, reload failed: ${err.message}`);
    }
  };
  watchFile(file, { interval: intervalMs, persistent: false }, onChange);
  return { get: () => current, close: () => unwatchFile(file, onChange) };
}
