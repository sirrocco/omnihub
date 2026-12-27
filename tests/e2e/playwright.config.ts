import { defineConfig, devices } from '@playwright/test';

export default defineConfig({
  testDir: './tests',
  fullyParallel: true,
  retries: 0,
  reporter: 'list',
  use: {
    baseURL: 'http://acme.localhost:4310',
    trace: 'on-first-retry',
  },
  projects: [
    {
      name: 'chromium',
      use: { ...devices['Desktop Chrome'] },
    },
  ],
  webServer: {
    command: 'npm --prefix ../../src/Web/omnihub-web run start -- --port 4310 --host 0.0.0.0 --allowed-hosts .localhost',
    url: 'http://localhost:4310',
    reuseExistingServer: false,
    timeout: 60_000,
  },
});
