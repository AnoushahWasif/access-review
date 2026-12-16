import { expect, test as setup } from '@playwright/test';
import { signIn } from './helpers.ts';
import { readState, storageFor } from './state.ts';

// One real sign-in per role, saved and reused by every test, as a person stays signed in.
// Long enough to wait out the sign-in rate limit that seeding leaves behind.
setup.describe.configure({ timeout: 180_000 });

setup('a reviewer signs in with a password', async ({ page }) => {
  const state = readState();
  await signIn(page, state.reviewer, state.password);
  await page.context().storageState({ path: storageFor('reviewer') });
});

setup('an admin must give a TOTP code after the password', async ({ page }) => {
  const state = readState();
  await signIn(page, state.adminEmail, state.password, { secret: state.adminTotpSecret, usedStep: state.adminTotpStep });
  await expect(page.getByRole('link', { name: 'Systems' })).toBeVisible();
  await page.context().storageState({ path: storageFor('admin') });
});

setup('an auditor signs in and starts on Campaigns', async ({ page }) => {
  const state = readState();
  await signIn(page, state.auditorEmail, state.password);
  await expect(page.getByRole('heading', { name: 'Campaigns' })).toBeVisible();
  await page.context().storageState({ path: storageFor('auditor') });
});
