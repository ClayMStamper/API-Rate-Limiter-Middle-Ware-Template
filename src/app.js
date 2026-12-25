import express from 'express';
import { rateLimiter } from './rateLimiter.js';

// Stand-in for real authentication. The limiter must only ever see an org id
// that was derived from a verified credential, never a client-supplied header.
const API_KEYS = new Map([
  ['demo-key-acme', 'org_acme'], // not in config: gets the default (standard) tier
  ['demo-key-globex', 'org_globex'], // premium
  ['demo-key-initech', 'org_initech'], // standard with a custom write limit
]);

function identify(req, _res, next) {
  req.orgId = API_KEYS.get(req.get('X-Api-Key')) ?? null;
  next();
}

function requireOrg(req, res, next) {
  if (req.orgId) return next();
  res.status(401).json({ error: { code: 'unauthenticated', message: 'Missing or unknown X-Api-Key.' } });
}

export function createApp({ getConfig, ...limiterOptions }) {
  const app = express();

  app.use(identify);
  app.use(rateLimiter({ getConfig, getOrgId: (req) => req.orgId, ...limiterOptions }));

  app.get('/healthz', (_req, res) => res.json({ ok: true }));

  // The routes below know nothing about rate limiting.
  const v1 = express.Router();
  v1.use(requireOrg);
  v1.get('/orders', (req, res) => res.json({ org: req.orgId, orders: [] }));
  v1.post('/orders', (_req, res) => res.status(201).json({ id: 'order_1' }));
  v1.put('/orders/:id', (req, res) => res.json({ id: req.params.id }));
  v1.delete('/orders/:id', (_req, res) => res.status(204).end());
  v1.post('/exports', (_req, res) => res.status(202).json({ id: 'export_1' }));
  app.use('/v1', v1);

  return app;
}
