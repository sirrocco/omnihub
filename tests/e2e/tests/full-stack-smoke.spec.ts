import { test, expect } from '@playwright/test';

/**
 * Full-stack smoke E2E against a real running EdgeProxy + OmniHub.Api + PostgreSQL stack.
 * Zero page.route() mocks: proves real tenant provisioning, BFF HttpOnly cookie auth,
 * subdomain routing, and PostgreSQL persistence end-to-end.
 *
 * Run with:
 *   OMNIHUB_E2E_API_URL=http://localhost:5001 \
 *   OMNIHUB_E2E_EDGE_PORT=5100 \
 *   OMNIHUB_ADMIN_KEY=... \
 *   npm --prefix tests/e2e run test:fullstack
 */
test.describe('OmniHub Full-Stack Smoke E2E (Real Backend + Postgres)', () => {
  test('provisions fresh tenant, authenticates via EdgeProxy BFF, and persists SKU to Postgres', async ({ page, request }) => {
    const apiUrl = process.env.OMNIHUB_E2E_API_URL ?? 'http://localhost:5001';
    const edgePort = process.env.OMNIHUB_E2E_EDGE_PORT ?? '5100';
    const adminKey = process.env.OMNIHUB_ADMIN_KEY ?? 'dev-control-plane-admin-key';

    const slug = `e2e-${Date.now().toString(36)}`;
    const createTenantResp = await request.post(`${apiUrl}/api/tenants`, {
      headers: { 'X-OmniHub-Admin-Key': adminKey },
      data: { slug, displayName: `E2E Smoke ${slug}` },
    });
    expect(createTenantResp.ok()).toBeTruthy();
    const createdTenant = await createTenantResp.json();
    const tenantId = typeof createdTenant.tenantId === 'string' ? createdTenant.tenantId : createdTenant.tenantId.value;

    const password = 'SmokeAdminPassword!2026';
    const provisionResp = await request.post(`${apiUrl}/api/tenants/${tenantId}/members`, {
      headers: { 'X-OmniHub-Admin-Key': adminKey },
      data: {
        email: 'smoke@omnihub.test',
        displayName: 'Smoke Admin',
        password,
        role: 'Admin',
        mustChangePassword: false,
      },
    });
    expect(provisionResp.ok()).toBeTruthy();

    const tenantOrigin = `http://${slug}.localhost:${edgePort}`;

    // 1. Authenticate through EdgeProxy BFF so the browser context holds the HttpOnly cookie
    const loginResp = await page.request.post(`${tenantOrigin}/bff/login`, {
      data: { email: 'smoke@omnihub.test', password, tenantSlug: slug },
    });
    expect(loginResp.ok()).toBeTruthy();

    // 2. Create a real SKU through EdgeProxy -> Api -> Postgres
    const skuCode = `SMOKE-SKU-${Date.now().toString(36).toUpperCase()}`;
    const skuResp = await page.request.post(`${tenantOrigin}/api/catalog/skus`, {
      data: { skuCode, name: 'Full-Stack Smoke Coffee 250g', barcode: '5941234567890' },
    });
    expect(skuResp.ok()).toBeTruthy();

    // 3. Load the real Angular SPA on the tenant subdomain and verify the persisted SKU renders
    await page.goto(`${tenantOrigin}/catalog`);
    await expect(page.getByText(skuCode)).toBeVisible({ timeout: 15_000 });
  });
});
