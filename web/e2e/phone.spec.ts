import { expect, test } from '@playwright/test';
import { storageFor } from './state.ts';

test.use({ storageState: storageFor('reviewer'), viewport: { width: 375, height: 812 }, hasTouch: true });

test('the review queue fits a 375 px screen without sideways scrolling', async ({ page }) => {
  await page.goto('/reviews');
  await expect(page.locator('main article').first()).toBeVisible();

  const { scrollWidth, clientWidth } = await page.evaluate(() => ({
    scrollWidth: document.documentElement.scrollWidth,
    clientWidth: document.documentElement.clientWidth,
  }));
  expect(scrollWidth).toBeLessThanOrEqual(clientWidth);
});

test('an item can be found and revoked with the keyboard alone', async ({ page }) => {
  await page.goto('/reviews');
  const first = page.locator('main article').first();
  await expect(first).toBeVisible();
  const title = (await first.getByRole('heading').textContent()) ?? '';

  // Tab from the top of the page until an item card has focus; no clicks anywhere.
  let onCard = false;
  for (let presses = 0; presses < 40 && !onCard; presses++) {
    await page.keyboard.press('Tab');
    onCard = await page.evaluate(() => document.activeElement?.tagName === 'ARTICLE');
  }
  expect(onCard, 'Tab never reached an item').toBe(true);
  const focused = (await page.evaluate(() => document.activeElement?.querySelector('h3')?.textContent)) ?? '';
  expect(focused).toBe(title);

  await page.keyboard.press('n');

  await expect(page.getByRole('status').filter({ hasText: `Revoked ${title}` })).toBeVisible();
});
