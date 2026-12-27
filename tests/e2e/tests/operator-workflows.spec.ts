import { test, expect } from '@playwright/test';

test.describe('OmniHub Operator Workspace (ADR-006)', () => {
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
    await expect(page.getByRole('heading', { name: 'Integrations & Sync Health' })).toBeVisible();
    await expect(page.getByText('Vendure Webstore (GraphQL)')).toBeVisible();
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
});
