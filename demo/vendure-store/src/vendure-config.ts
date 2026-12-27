import { DefaultLogger, LogLevel, VendureConfig, dummyPaymentHandler } from '@vendure/core';

export const config: VendureConfig = {
  apiOptions: {
    port: Number(process.env.PORT ?? 3000),
    adminApiPath: 'admin-api',
    shopApiPath: 'shop-api',
    adminApiPlayground: true,
    shopApiPlayground: true,
  },
  authOptions: {
    // Support Bearer tokens so OmniHub.Connectors.Vendure can authenticate via `vendure-auth-token`.
    tokenMethod: ['bearer', 'cookie'],
    superadminCredentials: {
      identifier: process.env.SUPERADMIN_USERNAME ?? 'superadmin',
      password: process.env.SUPERADMIN_PASSWORD ?? 'superadmin_dev',
    },
    cookieOptions: {
      secret: process.env.COOKIE_SECRET ?? 'omnihub-vendure-demo-cookie-secret',
    },
  },
  dbConnectionOptions: {
    type: 'postgres',
    synchronize: true,
    logging: false,
    host: process.env.DB_HOST ?? 'localhost',
    port: Number(process.env.DB_PORT ?? 5432),
    database: process.env.DB_NAME ?? 'omnihub',
    schema: process.env.DB_SCHEMA ?? 'vendure_demo',
    username: process.env.DB_USERNAME ?? 'omnihub',
    password: process.env.DB_PASSWORD ?? 'omnihub_dev',
  },
  paymentOptions: {
    paymentMethodHandlers: [dummyPaymentHandler],
  },
  logger: new DefaultLogger({ level: LogLevel.Info }),
  plugins: [],
};
