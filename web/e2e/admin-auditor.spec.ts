import { expect, test } from '@playwright/test';
import { readState, storageFor } from './state.ts';

test.describe('admin', () => {
  test.use({ storageState: storageFor('admin') });

  test('sees the seeded systems, people and the active campaign with progress', async ({ page }) => {
    const { campaignId } = readState();
    await page.goto('/systems');
    await expect(page.getByRole('list', { name: 'Systems' }).getByRole('listitem')).toHaveCount(5);

    await page.goto('/people');
    await expect(page.getByText(/^120 in total\.$/)).toBeVisible();

    await page.goto(`/campaigns/${campaignId}`);
    await expect(page.getByRole('heading', { name: 'Quarterly access review (synthetic)' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'By reviewer' }).getByRole('listitem').first()).toBeVisible();
    await expect(page.getByRole('button', { name: 'Close the campaign…' })).toBeVisible();
  });
});

test.describe('auditor', () => {
  test.use({ storageState: storageFor('auditor') });

  test('can read campaigns but has nothing that changes them', async ({ page }) => {
    const { campaignId } = readState();
    await page.goto('/campaigns');
    await expect(page.getByRole('link', { name: 'Quarterly access review (synthetic)' })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'New campaign' })).toHaveCount(0);

    await page.goto(`/campaigns/${campaignId}`);
    await expect(page.getByRole('list', { name: 'Items' })).toBeVisible();
    await expect(page.getByRole('button', { name: /Close the campaign|Reassign|Move open items|Activate/ })).toHaveCount(0);
  });

  test('checks the audit chain and finds it intact', async ({ page }) => {
    await page.goto('/audit');
    await page.getByRole('button', { name: 'Check the chain' }).click();
    await expect(page.getByText(/^Intact\. \d+ events checked/)).toBeVisible();
    // The worker saved this one, and the web app read it back from the shared folder.
    await expect(page.getByText(/^Matches (the 1 copy|all \d+ copies) of the hash kept outside the database/)).toBeVisible();
  });
});
