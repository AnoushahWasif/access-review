import { expect, test } from '@playwright/test';
import { expectNoSeriousA11yIssues } from './helpers.ts';
import { readState, storageFor } from './state.ts';

// Every page, as a role that can see it, after its content has loaded.

test('sign-in page', async ({ page }) => {
  await page.goto('/sign-in');
  await expect(page.getByRole('heading', { name: 'Sign in to Access review' })).toBeVisible();
  await expectNoSeriousA11yIssues(page);
});

test.describe('as a reviewer', () => {
  test.use({ storageState: storageFor('reviewer') });

  test('my reviews', async ({ page }) => {
    await page.goto('/reviews');
    await expect(page.locator('main article').first()).toBeVisible();
    await expectNoSeriousA11yIssues(page);
  });

  test('page not found', async ({ page }) => {
    await page.goto('/no/such/page');
    await expect(page.getByRole('heading', { name: 'Page not found' })).toBeVisible();
    await expectNoSeriousA11yIssues(page);
  });
});

test.describe('as an admin', () => {
  test.use({ storageState: storageFor('admin') });

  const pages: [string, (s: ReturnType<typeof readState>) => string, string | RegExp][] = [
    ['systems', () => '/systems', 'Add a system'],
    ['a system with its upload', (s) => `/systems/${s.systemIds[0] ?? ''}`, 'Upload grants'],
    ['people with the upload', () => '/people', 'Upload people'],
    ['campaigns with the new-campaign form', () => '/campaigns', 'New campaign'],
    ['an active campaign', (s) => `/campaigns/${s.campaignId}`, 'Items'],
    ['approvals', () => '/approvals', 'Approvals'],
    ['the audit log', () => '/audit', 'Audit log'],
    ['users with the invitation form', () => '/users', 'Invite someone'],
    ['remediations', () => '/remediations', 'Remediations'],
    ['your account with recovery codes', () => '/account', 'Your account'],
  ];
  for (const [name, path, heading] of pages) {
    test(name, async ({ page }) => {
      await page.goto(path(readState()));
      await expect(page.getByRole('heading', { name: heading })).toBeVisible();
      await expect(page.getByRole('status').filter({ hasText: /^Loading/ })).toHaveCount(0);
      await expectNoSeriousA11yIssues(page);
    });
  }
});

test.describe('as an auditor', () => {
  test.use({ storageState: storageFor('auditor') });

  test('campaigns', async ({ page }) => {
    await page.goto('/campaigns');
    await expect(page.getByRole('link', { name: 'Quarterly access review (synthetic)' })).toBeVisible();
    await expectNoSeriousA11yIssues(page);
  });
});
