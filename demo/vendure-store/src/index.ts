import { bootstrap } from '@vendure/core';
import { config } from './vendure-config';

bootstrap(config).catch((err) => {
  console.error('Failed to start Vendure demo store:', err);
  process.exit(1);
});
