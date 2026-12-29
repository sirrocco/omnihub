import { test, expect } from '@playwright/test';

test.describe('OmniHub Operator Workspace (ADR-006)', () => {
  test.beforeEach(async ({ page }) => {
    await page.route('**/bff/me', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          authenticated: true,
          userId: '01950000-0000-7000-8000-000000000009',
          email: 'admin@acme.ro',
          displayName: 'Acme Admin',
          tenantId: '01950000-0000-7000-8000-000000000001',
          tenantSlug: 'acme',
          role: 'Admin',
          permissions: [
            'orders:read',
            'orders:write',
            'orders:pack',
            'inventory:read',
            'inventory:write',
            'catalog:write',
            'integrations:manage',
            'automations:manage',
            'invoicing:issue',
            'users:manage',
          ],
          isPlatformAdmin: false,
          mustChangePassword: false,
        }),
      })
    );
  });

  test('resolves tenant subdomain and navigates across all 6 operational views', async ({ page }) => {
    await page.goto('/orders');

    await expect(page.getByText('acme.localhost')).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Orders Inbox' })).toBeVisible();

    await page.getByRole('link', { name: 'Packing Station (WMS)' }).click();
    await expect(page.getByRole('heading', { name: 'Barcode Packing Station' })).toBeVisible();

    await page.getByRole('link', { name: 'Inventory & Ledger' }).click();
    await expect(page.getByRole('heading', { name: 'Inventory & Ledger' })).toBeVisible();

    await page.getByRole('link', { name: 'Catalog & Listings' }).click();
    await expect(page.getByRole('heading', { name: 'Catalog & Channel Listing Map' })).toBeVisible();

    await page.getByRole('link', { name: 'Automations' }).click();
    await expect(page.getByRole('heading', { name: 'Automations (IF / THEN)' })).toBeVisible();

    await page.getByRole('link', { name: 'Integrations' }).click();
    await expect(page.getByRole('heading', { name: 'Integrations', exact: true })).toBeVisible();
  });

  test('packing station locks label creation during UncertainTimeout until reconciled', async ({ page }) => {
    await page.goto('/packing');

    const barcodeInput = page.getByLabel('Scan SKU Barcode');
    await barcodeInput.fill('5901234567890');
    await barcodeInput.press('Enter');
    await expect(page.getByText('5901234567890')).toBeVisible();

    const createButton = page.getByRole('button', { name: 'Create Shipping Label' });
    await page.getByRole('button', { name: 'Simulate Carrier Timeout' }).click();

    await expect(page.getByRole('status')).toContainText('Reconciling with carrier');
    await expect(createButton).toBeDisabled();

    await page.getByRole('button', { name: 'Mark Reconciled (Label Found)' }).click();
    await expect(page.getByRole('status')).toContainText('Label Ready:');
    await expect(createButton).toBeEnabled();
  });

  test('automations view creates and toggles tenant IF/THEN rules', async ({ page }) => {
    await page.goto('/automations');

    await page.getByLabel('Rule Name').fill('Auto-pack priority orders');
    await page.getByRole('button', { name: 'Add Automation Rule' }).click();

    await expect(page.getByText('Auto-pack priority orders')).toBeVisible();
  });

  test('integrations configures a Shopify store, shows Sync Listings, and maps unmatched listings', async ({ page }) => {
    const accounts: Array<Record<string, unknown>> = [];

    await page.route('**/api/integrations/channels', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify([
          {
            channelId: 'shopify',
            displayName: 'Shopify Admin API (REST + Webhooks)',
            kind: 'Webstore',
            supportsListingSync: true,
            configFields: [
              { key: 'baseUrl', label: 'Store URL', kind: 'url', required: true, placeholder: 'https://your-store.myshopify.com' },
              { key: 'accessToken', label: 'Admin API Access Token', kind: 'secret', required: true, placeholder: 'shpat_...' },
            ],
          },
        ]),
      })
    );

    await page.route('**/api/integrations/accounts', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify(accounts),
      })
    );

    await page.route('**/api/integrations/accounts/shopify', async (route) => {
      const body = route.request().postDataJSON();
      const created = {
        channelId: 'shopify',
        accountId: 'eu-flagship-store',
        displayName: body.displayName,
        baseUrl: body.fields.baseUrl,
        settings: {},
        configuredSecrets: ['accessToken'],
        enabled: true,
        updatedAt: '2026-12-27T19:00:00Z',
      };
      accounts.push(created);
      await route.fulfill({ status: 201, contentType: 'application/json', body: JSON.stringify(created) });
    });

    await page.route('**/api/catalog/skus', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify([{ skuId: 'sku-1', skuCode: 'BEANS-250G', name: 'Espresso Beans 250g', isBundle: false }]),
      })
    );

    await page.route('**/api/integrations/shopify/sync-listings', (route) =>
      route.fulfill({
        status: 202,
        contentType: 'application/json',
        body: JSON.stringify({
          jobId: '01950000-0000-7000-8000-000000000001',
          channelId: 'shopify',
          accountId: 'eu-flagship-store',
          status: 'Running',
          pagesProcessed: 0,
          fetchedCount: 0,
          linkedCount: 0,
          createdSkusCount: 0,
          unmatchedCount: 0,
          retriedOrdersCount: 0,
          allocatedOrdersCount: 0,
          unmatchedListings: [],
          startedAt: '2026-12-28T17:00:00Z',
        }),
      })
    );

    await page.route('**/api/integrations/sync-jobs/01950000-0000-7000-8000-000000000001', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          jobId: '01950000-0000-7000-8000-000000000001',
          channelId: 'shopify',
          accountId: 'eu-flagship-store',
          status: 'Completed',
          pagesProcessed: 1,
          fetchedCount: 1,
          linkedCount: 0,
          createdSkusCount: 0,
          unmatchedCount: 1,
          retriedOrdersCount: 0,
          allocatedOrdersCount: 0,
          unmatchedListings: [
            { externalListingId: '49006', externalSku: 'COFFEE-6PK', title: 'Espresso 6-Pack', price: 64, currency: 'EUR' },
          ],
          startedAt: '2026-12-28T17:00:00Z',
          completedAt: '2026-12-28T17:00:01Z',
        }),
      })
    );

    await page.route('**/api/catalog/listings', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ listingId: 'l-1' }) })
    );

    await page.goto('/integrations');

    await expect(page.getByRole('heading', { name: 'Connected Accounts' })).toHaveCount(0);
    await page.getByRole('button', { name: '+ Connect Store' }).click();

    await page.getByLabel(/Store Name/).fill('EU Flagship Store');
    await expect(page.getByText('Auto-generated unique ID: eu-flagship-store')).toBeVisible();
    await page.getByLabel(/Store URL/).fill('https://eu-flagship.myshopify.com');
    await page.getByLabel(/Admin API Access Token/).fill('shpat_test_123');
    await page.getByRole('button', { name: 'Save Store Configuration' }).click();

    await expect(page.getByRole('heading', { name: 'Connected Accounts' })).toBeVisible();
    await expect(page.getByText('eu-flagship-store', { exact: true })).toBeVisible();
    await expect(page.getByText('1 encrypted')).toBeVisible();

    const syncButton = page.getByRole('button', { name: 'Sync Listings' });
    await expect(syncButton).toBeVisible();
    await syncButton.click();

    await expect(page.getByRole('heading', { name: 'Unmatched shopify Listings (1)' })).toBeVisible();
    await expect(page.getByText('COFFEE-6PK')).toBeVisible();
  });

  test('integrations separates webstores from couriers and polls async Sync Orders without undefined', async ({ page }) => {
    await page.route('**/api/catalog/skus', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: '[]' })
    );

    await page.route('**/api/integrations/channels', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify([
          {
            channelId: 'shopify',
            displayName: 'Shopify Admin API (REST + Webhooks)',
            kind: 'Webstore',
            supportsListingSync: true,
            configFields: [],
          },
          {
            channelId: 'fancourier',
            displayName: 'FAN Courier (Romania)',
            kind: 'Courier',
            supportsListingSync: false,
            configFields: [],
          },
        ]),
      })
    );

    await page.route('**/api/integrations/accounts', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify([
          {
            channelId: 'shopify',
            accountId: 'zola',
            displayName: 'Zola Shop',
            baseUrl: 'https://zola.myshopify.com',
            enabled: true,
            settings: {},
            configuredSecrets: ['clientSecret'],
            updatedAt: '2026-12-29T16:00:00Z',
          },
        ]),
      })
    );

    await page.route('**/api/integrations/shopify/sync-orders', (route) =>
      route.fulfill({
        status: 202,
        contentType: 'application/json',
        body: JSON.stringify({
          jobId: '01950000-0000-7000-8000-000000000099',
          channelId: 'shopify',
          accountId: 'zola',
          status: 'Pending',
          pagesProcessed: 0,
          fetchedCount: 0,
          linkedCount: 0,
          createdSkusCount: 0,
          stockSeededCount: 0,
          unmatchedCount: 0,
          retriedOrdersCount: 0,
          allocatedOrdersCount: 0,
          unmatchedListings: [],
          startedAt: '2026-12-29T16:00:00Z',
        }),
      })
    );

    await page.route('**/api/integrations/sync-jobs/01950000-0000-7000-8000-000000000099', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          jobId: '01950000-0000-7000-8000-000000000099',
          channelId: 'shopify',
          accountId: 'zola',
          status: 'Completed',
          pagesProcessed: 1,
          fetchedCount: 3,
          linkedCount: 3,
          createdSkusCount: 0,
          stockSeededCount: 0,
          unmatchedCount: 0,
          retriedOrdersCount: 0,
          allocatedOrdersCount: 2,
          unmatchedListings: [],
          startedAt: '2026-12-29T16:00:00Z',
          completedAt: '2026-12-29T16:00:01Z',
        }),
      })
    );

    await page.goto('/integrations');

    await expect(page.getByRole('heading', { name: 'Sales Channels & Webstores' })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Shipping Couriers' })).toBeVisible();
    await expect(page.getByRole('button', { name: '+ Connect Store' })).toBeVisible();
    await expect(page.getByRole('button', { name: '+ Connect Courier' })).toBeVisible();

    await page.getByRole('button', { name: 'Sync Orders' }).click();

    const alert = page.locator('.alert');
    await expect(alert).toContainText('Synced orders from shopify/zola: 3 fetched across 1 page(s), 3 processed, 2 reserved.');
    await expect(alert).not.toContainText('undefined');
  });

  test('auth guard redirects unauthenticated users to /login and enforces /change-password', async ({ page }) => {
    await page.route('**/bff/me', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({ authenticated: false }),
      })
    );

    await page.route('**/bff/login', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          authenticated: true,
          userId: '01950000-0000-7000-8000-000000000010',
          email: 'packer@acme.ro',
          displayName: 'Ion Packer',
          tenantId: '01950000-0000-7000-8000-000000000001',
          tenantSlug: 'acme',
          role: 'Packer',
          permissions: ['orders:read', 'orders:pack', 'inventory:read'],
          isPlatformAdmin: false,
          mustChangePassword: true,
        }),
      })
    );

    await page.route('**/bff/change-password', (route) =>
      route.fulfill({ status: 204, body: '' })
    );

    await page.goto('/orders');
    await expect(page).toHaveURL(/\/login$/);
    await expect(page.getByRole('heading', { name: 'Sign in to OmniHub' })).toBeVisible();

    await page.getByLabel('Email').fill('packer@acme.ro');
    await page.getByLabel('Password').fill('TempPass!2026');
    await page.getByRole('button', { name: 'Sign In' }).click();

    await expect(page).toHaveURL(/\/change-password$/);
    await expect(page.getByRole('heading', { name: 'Change Your Password' })).toBeVisible();

    await page.getByLabel('Current / Temporary Password').fill('TempPass!2026');
    await page.getByLabel('New Password (min 10 characters)').fill('NewStrongPass!2026');
    await page.getByRole('button', { name: 'Update Password' }).click();

    await expect(page).toHaveURL(/\/orders$/);
    await expect(page.getByRole('heading', { name: 'Orders Inbox' })).toBeVisible();
  });

  test('team view provisions workspace member with role preset and extra permissions', async ({ page }) => {
    const members: Array<Record<string, unknown>> = [];

    await page.route('**/api/team/members', async (route) => {
      if (route.request().method() === 'POST') {
        const body = route.request().postDataJSON();
        const created = {
          userId: '01950000-0000-7000-8000-000000000022',
          email: body.email,
          displayName: body.displayName,
          role: body.role,
          extraPermissions: body.extraPermissions ?? [],
          effectivePermissions: ['orders:read', ...(body.extraPermissions ?? [])],
          isPlatformAdmin: false,
          mustChangePassword: true,
          isDisabled: false,
        };
        members.push(created);
        await route.fulfill({ status: 201, contentType: 'application/json', body: JSON.stringify(created) });
        return;
      }

      await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(members) });
    });

    await page.goto('/team');
    await expect(page.getByRole('heading', { name: 'Team & Access' })).toBeVisible();

    await page.getByLabel('Email').fill('maria@acme.ro');
    await page.getByLabel('Display Name').fill('Maria Operator');
    await page.getByLabel('Temporary Password (min 10 chars)').fill('TempMaria!2026');
    await page.getByLabel('Role Preset').selectOption('Operator');
    await page.getByLabel('integrations:manage').check();
    await page.getByRole('button', { name: 'Add Member' }).click();

    await expect(page.getByText('Maria Operator')).toBeVisible();
    await expect(page.getByText('integrations:manage').last()).toBeVisible();
  });
});
