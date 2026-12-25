import { fileURLToPath } from 'node:url';
import { createApp } from './app.js';
import { watchConfig } from './config.js';

const file = process.env.RATE_LIMIT_CONFIG ?? fileURLToPath(new URL('../config/rate-limits.json', import.meta.url));
const port = Number(process.env.PORT ?? 3000);

const config = watchConfig(file);
createApp({ getConfig: config.get }).listen(port, (err) => {
  if (err) throw err;
  console.info(`API listening on http://localhost:${port}`);
});
