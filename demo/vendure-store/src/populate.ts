import { bootstrap, DefaultLogger, LogLevel } from '@vendure/core';
import { populate } from '@vendure/core/cli';
import { config } from './vendure-config';

const initialData = {
  defaultLanguage: 'en' as const,
  countries: [
    { name: 'Poland', code: 'PL', zone: 'Europe' },
    { name: 'United States', code: 'US', zone: 'Americas' },
  ],
  defaultZone: 'Europe',
  taxRates: [{ name: 'Standard Tax', percentage: 23 }],
  shippingMethods: [{ name: 'Standard Parcel', price: 999 }],
  paymentMethods: [
    {
      name: 'Demo Payment',
      handler: {
        code: 'dummy-payment-handler',
        arguments: [{ name: 'automaticSettle', value: 'true' }],
      },
    },
  ],
  collections: [],
};

populate(
  () =>
    bootstrap({
      ...config,
      logger: new DefaultLogger({ level: LogLevel.Warn }),
    }),
  initialData as never
)
  .then((app) => app.close())
  .then(() => {
    console.log('Vendure demo store populated successfully.');
    process.exit(0);
  })
  .catch((err) => {
    console.error('Failed to populate Vendure demo store:', err);
    process.exit(1);
  });
