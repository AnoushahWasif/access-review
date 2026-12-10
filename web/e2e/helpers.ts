import AxeBuilder from '@axe-core/playwright';
import { expect, type Page } from '@playwright/test';
import { totp } from '../seed/totp.ts';

/**
 * Signs in through the real form. Seeding uses most of the 10-a-minute sign-in allowance, so a
 * "too many attempts" answer is waited out rather than failed.
 */
export async function signIn(page: Page, email: string, password: string, totpSecret?: string) {
  for (let attempt = 1; ; attempt++) {
    await page.goto('/sign-in');
    await page.getByLabel('Email').fill(email);
    await page.getByLabel('Password').fill(password);
    await page.getByRole('button', { name: 'Sign in' }).click();
    // The two waits that lose the race time out later; catching them keeps that from failing the test.
    const settle = <T>(promise: Promise<T>) => promise.catch(() => new Promise<never>(() => undefined));
    const outcome = await Promise.race([
      settle(page.getByRole('button', { name: 'Sign out' }).waitFor().then(() => 'in' as const)),
      settle(page.getByLabel('6-digit code from your authenticator app').waitFor().then(() => 'totp' as const)),
      settle(page.getByText('Too many attempts').waitFor().then(() => 'limited' as const)),
    ]);
    if (outcome === 'limited' && attempt < 5) {
      await page.waitForTimeout(20_000);
      continue;
    }
    if (outcome === 'totp') {
      if (!totpSecret) {
        throw new Error(`${email} asked for a TOTP code.`);
      }
      // Seeding used the codes for the minute it ran in; #31 means reuse is accepted anyway.
      await page.getByLabel('6-digit code from your authenticator app').fill(totp(totpSecret));
      await page.getByRole('button', { name: 'Continue' }).click();
    }
    // Every signed-in page has this; where it lands depends on the role.
    await expect(page.getByRole('button', { name: 'Sign out' })).toBeVisible();
    return;
  }
}

/** WCAG 2.1 A and AA rules; serious and critical findings fail the test (TESTING.md). */
export async function expectNoSeriousA11yIssues(page: Page) {
  const results = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
  const serious = results.violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id} (${v.impact ?? ''}): ${v.help} at ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
  expect(serious, `axe found serious issues on ${page.url()}`).toEqual([]);
}
