import { expect, test } from '@playwright/test';
import { totp, totpStep } from '../seed/totp.ts';
import { expectNoSeriousA11yIssues, signIn } from './helpers.ts';
import { readState, storageFor } from './state.ts';

test.use({ storageState: storageFor('admin') });

// An Admin, so the journey includes the hardest part: enrolling an authenticator app from the QR page.
test('an admin invites an admin, who sets up their account and signs in', async ({ page }) => {
  // Signing in after enrolling waits up to 30 s for a fresh code.
  test.setTimeout(120_000);
  const { password } = readState();
  const email = `invited-${String(Date.now())}@example.test`;

  await page.goto('/users');
  await page.getByLabel('Email').fill(email);
  await page.locator('form').getByLabel('Role').selectOption('Admin');
  await page.getByRole('button', { name: 'Make an invitation link' }).click();
  const link = await page.getByLabel('Invitation link').inputValue();
  expect(link).toMatch(/\/accept#token=/);

  // Now the invitee, in a browser with nobody signed in.
  await page.context().clearCookies();
  await page.goto(link);
  await expect(page.getByText(email)).toBeVisible();
  await expect(page).toHaveURL(/\/accept$/);
  await expect(page.getByRole('img', { name: /QR code/ })).toBeVisible();
  await expectNoSeriousA11yIssues(page);

  const secret = (await page.locator('code').innerText()).replace(/\s/g, '');
  await page.getByLabel('Password', { exact: true }).fill(password);
  await page.getByLabel('Password again').fill(password);
  const enrolledAt = new Date();
  await page.getByLabel('6-digit code from the app').fill(totp(secret, enrolledAt));
  await page.getByRole('button', { name: 'Create account' }).click();
  await expect(page.getByText('Your account is ready.')).toBeVisible();

  // The link is single-use.
  await page.goto(link);
  await expect(page.getByRole('alert')).toContainText(/This link can.t be used/);

  // The enrolment code is used up, so this waits for the app's next one.
  await signIn(page, email, password, { secret, usedStep: totpStep(enrolledAt) });
  await expect(page.getByRole('link', { name: 'Users' })).toBeVisible();
});
