import { expect, test, type Page } from '@playwright/test';
import { join } from 'node:path';
import { readState, storageFor } from './state.ts';

// Pictures of the seeded app for the README. They run last (file order), after the other tests
// have made some decisions, so progress isn't all zeros. CI uploads web/screenshots/.

const shot = (page: Page, name: string) => page.screenshot({ path: join(import.meta.dirname, '..', 'screenshots', `${name}.png`) });

test.describe('reviewer', () => {
  test.use({ storageState: storageFor('reviewer'), viewport: { width: 1280, height: 860 } });

  test('review queue', async ({ page }) => {
    await page.goto('/reviews');
    await expect(page.locator('main article').first()).toBeVisible();
    await shot(page, 'review-queue');
  });

  test('a flagged item asking for a reason', async ({ page }) => {
    await page.goto('/reviews');
    const card = page.locator('main article').filter({ has: page.getByRole('list', { name: 'Risk hints' }) }).first();
    await card.getByRole('button', { name: 'Keep', exact: true }).click();
    await expect(card.getByText('Write why this access should stay.')).toBeVisible();
    await card.scrollIntoViewIfNeeded();
    await card.screenshot({ path: join(import.meta.dirname, '..', 'screenshots', 'reason-required.png') });
  });
});

test.describe('reviewer on a phone', () => {
  test.use({ storageState: storageFor('reviewer'), viewport: { width: 375, height: 812 }, deviceScaleFactor: 2 });

  test('review queue at 375 px', async ({ page }) => {
    await page.goto('/reviews');
    await expect(page.locator('main article').first()).toBeVisible();
    await shot(page, 'review-queue-phone');
  });
});

test.describe('admin', () => {
  test.use({ storageState: storageFor('admin'), viewport: { width: 1280, height: 900 } });

  test('campaign progress', async ({ page }) => {
    await page.goto(`/campaigns/${readState().campaignId}`);
    await expect(page.getByRole('region', { name: 'By reviewer' }).getByRole('listitem').first()).toBeVisible();
    await shot(page, 'campaign-progress');
  });

  test('a system and its sync runs', async ({ page }) => {
    await page.goto(`/systems/${readState().systemIds[0] ?? ''}`);
    await expect(page.getByRole('region', { name: 'Sync runs' }).getByRole('listitem').first()).toBeVisible();
    await shot(page, 'system-sync-runs');
  });
});

test.describe('auditor', () => {
  test.use({ storageState: storageFor('auditor'), viewport: { width: 1280, height: 900 } });

  test('audit log with the chain checked', async ({ page }) => {
    await page.goto('/audit');
    await page.getByRole('button', { name: 'Check the chain' }).click();
    await expect(page.getByText(/^Intact\./)).toBeVisible();
    await shot(page, 'audit-log');
  });
});
