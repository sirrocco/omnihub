import { defineConfig, devices } from '@playwright/test';

export default defineConfig({
  testDir: './tests',
  testIgnore: ['**/full-stack-smoke.spec.ts'],
  fullyParallel: true,
  retries: 0,
  reporter: 'list',
  use: {
    baseURL: 'http://acme.localhost:4311',
    trace: 'on-first-retry',
  },
  projects: [
    {
      name: 'chromium',
      use: { ...devices['Desktop Chrome'] },
    },
  ],
  webServer: {
    command: 'npm --prefix ../../src/Web/omnihub-web run start -- --port 4311 --host 0.0.0.0 --allowed-hosts .localhost',
    url: 'http://localhost:4311',
    reuseExistingServer: false,
    timeout: 60_000,
  },
});
