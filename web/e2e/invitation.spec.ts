import { expect, test } from '@playwright/test';
import { totp, totpStep } from '../seed/totp.ts';
import { expectNoSeriousA11yIssues, openLink, signIn } from './helpers.ts';
import { readState, storageFor } from './state.ts';

test.use({ storageState: storageFor('admin') });

// An Admin, so the journey includes the hardest part: enrolling an authenticator app from the QR page.
// Then they lose their phone: another admin resets the app, and they enrol a new one from the reset link.
test('an admin invites an admin, who sets up their account, signs in, and enrols a new app after a reset', async ({ page }) => {
  // The sign-in after the reset waits up to 30 s for a fresh code.
  test.setTimeout(180_000);
  const { password } = readState();
  const email = `invited-${String(Date.now())}@example.test`;
  // The seeded admin's session, put back later to do the reset; clearing cookies doesn't end it.
  const adminCookies = await page.context().cookies();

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
  await page.getByLabel('6-digit code from the app').fill(totp(secret, new Date()));
  await page.getByRole('button', { name: 'Create account' }).click();
  await expect(page.getByText('Your account is ready.')).toBeVisible();
  const recoveryCodes = page.getByRole('list', { name: 'Your recovery codes' }).getByRole('listitem');
  await expect(recoveryCodes).toHaveCount(10);
  const firstCode = await recoveryCodes.first().innerText();
  await expectNoSeriousA11yIssues(page);

  // The link is single-use.
  await page.goto(link);
  await expect(page.getByRole('alert')).toContainText(/This link can.t be used/);

  // The first sign-in is with a recovery code, as if the phone were lost already.
  await signIn(page, email, password, { recoveryCode: firstCode });
  await expect(page.getByRole('link', { name: 'Users' })).toBeVisible();
  await page.getByRole('link', { name: `Your account: ${email}` }).click();
  await expect(page.getByText('You have 9 recovery codes left.')).toBeVisible();

  // Back to the seeded admin, who resets the new admin's app.
  await page.context().clearCookies();
  await page.context().addCookies(adminCookies);
  await page.goto('/users');
  await page.getByRole('button', { name: `Reset authenticator for ${email}` }).click();
  await page.getByRole('button', { name: 'Reset now' }).click();
  const resetLink = await page.getByLabel('Authenticator reset link').inputValue();
  expect(resetLink).toMatch(/\/accept#token=/);
  await expect(page.getByText(/Until then they can.t sign in\./)).toBeVisible();

  // The new admin, with their password and a new app.
  await page.context().clearCookies();
  await openLink(page, resetLink, page.getByText(/An admin reset the authenticator app for/));
  await expectNoSeriousA11yIssues(page);
  const newSecret = (await page.locator('code').innerText()).replace(/\s/g, '');
  expect(newSecret).not.toBe(secret);
  await page.getByLabel('Current password').fill(password);
  // Saving shares the sign-in allowance too; a refused save changes nothing, so wait and send a fresh code.
  const saved = page.getByText('Your new authenticator app is set up.');
  const limited = page.getByRole('alert').filter({ hasText: 'Too many requests' });
  let reEnrolledAt = new Date();
  for (let attempt = 1; ; attempt++) {
    reEnrolledAt = new Date();
    await page.getByLabel('6-digit code from the app').fill(totp(newSecret, reEnrolledAt));
    await page.getByRole('button', { name: 'Save the new app' }).click();
    await expect(saved.or(limited)).toBeVisible();
    if ((await saved.isVisible()) || attempt >= 5) break;
    await page.waitForTimeout(20_000);
  }
  await expect(saved).toBeVisible();

  await signIn(page, email, password, { secret: newSecret, usedStep: totpStep(reEnrolledAt) });
  await expect(page.getByRole('link', { name: 'Users' })).toBeVisible();
});
