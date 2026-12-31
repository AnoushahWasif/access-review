import AxeBuilder from '@axe-core/playwright';
import { expect, type Locator, type Page } from '@playwright/test';
import { nextTotp } from '../seed/totp.ts';

/** An authenticator key, and the last 30-second step whose code was used with it. */
export interface Authenticator {
  secret: string;
  usedStep: number;
}

/**
 * Signs in through the real form. Seeding uses most of the 10-a-minute sign-in allowance, so a
 * "too many attempts" answer is waited out rather than failed.
 */
export async function signIn(page: Page, email: string, password: string, secondFactor?: Authenticator | { recoveryCode: string }) {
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
      if (!secondFactor) {
        throw new Error(`${email} asked for a TOTP code.`);
      }
      await enterCode(page, secondFactor);
    }
    // Every signed-in page has this; where it lands depends on the role.
    await expect(page.getByRole('button', { name: 'Sign out' })).toBeVisible();
    return;
  }
}

/** The second step has the same allowance, and a refused try doesn't use the code up. */
async function enterCode(page: Page, secondFactor: Authenticator | { recoveryCode: string }) {
  const recovery = 'recoveryCode' in secondFactor;
  if (recovery) {
    await page.getByRole('button', { name: 'Use a recovery code instead' }).click();
  }
  const signedIn = page.getByRole('button', { name: 'Sign out' });
  const limited = page.getByText('Too many attempts');
  for (let attempt = 1; ; attempt++) {
    if (recovery) {
      await page.getByLabel('Recovery code').fill(secondFactor.recoveryCode);
    } else {
      // A used code is refused (#31), so this can wait up to a minute for a newer one.
      const { code } = await nextTotp(secondFactor.secret, secondFactor.usedStep);
      await page.getByLabel('6-digit code from your authenticator app').fill(code);
    }
    const answered = page.waitForResponse((r) => r.request().method() === 'POST' && r.url().includes('/api/v1/auth/'));
    await page.getByRole('button', { name: 'Continue' }).click();
    await answered;
    await expect(signedIn.or(limited)).toBeVisible();
    if (!(await limited.isVisible()) || attempt >= 5) {
      return;
    }
    await page.waitForTimeout(20_000);
  }
}

/**
 * Opens an invitation or reset link. Its preview shares the sign-in allowance, so a "too many
 * requests" answer is waited out; a refused preview doesn't use the link up.
 */
export async function openLink(page: Page, link: string, expected: Locator) {
  for (let attempt = 1; ; attempt++) {
    await page.goto(link);
    const limited = page.getByRole('alert').filter({ hasText: 'Too many requests' });
    await expect(expected.or(limited)).toBeVisible();
    if (!(await limited.isVisible()) || attempt >= 5) {
      await expect(expected).toBeVisible();
      return;
    }
    await page.waitForTimeout(20_000);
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
