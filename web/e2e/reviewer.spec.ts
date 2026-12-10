import { expect, test } from '@playwright/test';
import { readState, storageFor } from './state.ts';

test.use({ storageState: storageFor('reviewer') });

const cards = (page: import('@playwright/test').Page) => page.locator('main article');
const flagged = (page: import('@playwright/test').Page) => cards(page).filter({ has: page.getByRole('list', { name: 'Risk hints' }) });
const unflagged = (page: import('@playwright/test').Page) => cards(page).filter({ hasNot: page.getByRole('list', { name: 'Risk hints' }) });

test('a reviewer sees only the people on their own team', async ({ page }) => {
  const { reviewerTeam } = readState();
  await page.goto('/reviews');
  await expect(cards(page).first()).toBeVisible();

  const people = await page.locator('main section h2').allTextContents();
  expect(people.length).toBeGreaterThan(0);
  for (const name of people) {
    expect(reviewerTeam, `${name} isn't on the reviewer's team`).toContain(name);
  }
});

test('keeping a flagged item asks for a reason, and the reason is saved', async ({ page }) => {
  await page.goto('/reviews');
  const card = flagged(page).first();
  const title = (await card.getByRole('heading').textContent()) ?? '';

  await card.getByRole('button', { name: 'Keep', exact: true }).click();
  await expect(card.getByText('Write why this access should stay.')).toBeVisible();
  await card.getByLabel(/Reason/).fill('Covers the on-call rota until March; checked with the team lead.');
  await card.getByRole('button', { name: 'Keep with this reason' }).click();

  await expect(page.getByRole('status').filter({ hasText: `Kept ${title}` })).toBeVisible();
  await page.getByRole('button', { name: 'Decided', exact: true }).click();
  const decided = cards(page).filter({ hasText: title });
  await expect(decided.getByText('Reason: Covers the on-call rota until March; checked with the team lead.')).toBeVisible();
});

test('revoking needs no reason and moves the item out of the open list', async ({ page }) => {
  await page.goto('/reviews');
  const card = cards(page).first();
  const title = (await card.getByRole('heading').textContent()) ?? '';

  await card.getByRole('button', { name: 'Revoke' }).click();

  await expect(page.getByRole('status').filter({ hasText: `Revoked ${title}` })).toBeVisible();
  await expect(cards(page).filter({ has: page.getByRole('heading', { name: title, exact: true }) })).toHaveCount(0);
});

test('bulk keep is offered only for items with no risk hints', async ({ page }) => {
  await page.goto('/reviews');
  await expect(cards(page).first()).toBeVisible();

  const flaggedCount = await flagged(page).count();
  const plainCount = await unflagged(page).count();
  expect(flaggedCount).toBeGreaterThan(0);
  await expect(flagged(page).getByLabel('Select for bulk keep')).toHaveCount(0);
  await expect(unflagged(page).getByLabel('Select for bulk keep')).toHaveCount(plainCount);
  if (plainCount > 0) {
    await expect(page.getByRole('button', { name: `Select all without risk hints (${String(plainCount)})` })).toBeVisible();
  }
});
