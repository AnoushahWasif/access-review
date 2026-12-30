import { act, screen, waitFor, within } from '@testing-library/react';
import { csrf, fakeApi } from '../test/fakeApi';
import { renderApp } from '../test/render';
import { groupedSecret, tokenFromHash } from './api';

const memberPreview = {
  email: 'new.person@example.test',
  role: 'member',
  totpRequired: false,
  totpSecret: 'JBSWY3DPEHPK3PXP',
  totpUri: 'otpauth://totp/Access%20Review%3Anew.person%40example.test?secret=JBSWY3DPEHPK3PXP&issuer=Access%20Review&digits=6&period=30',
  enrolment: 'sealed-1',
  reset: false,
  setsPassword: true,
};
const adminPreview = { ...memberPreview, email: 'new.admin@example.test', role: 'admin', totpRequired: true };
const resetPreview = { ...memberPreview, email: 'reviewer@example.test', totpRequired: true, reset: true, setsPassword: false };
const password = 'nine moons sing';

function acceptApi(preview: object, accept: { status: number; body?: unknown } = { status: 201, body: { status: 'account_created' } }) {
  let previews = 0;
  return fakeApi({
    'GET /auth/csrf': csrf,
    'POST /invitations/preview': () => {
      previews++;
      return { status: 200, body: { ...preview, totpSecret: previews === 1 ? 'JBSWY3DPEHPK3PXP' : 'KRSXG5CTMVRXEZLU', enrolment: `sealed-${String(previews)}` } };
    },
    'POST /invitations/accept': accept,
  });
}

async function choosePassword(user: ReturnType<typeof renderApp>['user'], again = password) {
  await user.type(await screen.findByLabelText('Password'), password);
  await user.type(screen.getByLabelText('Password again'), again);
}

test('a member sets a password and the token leaves the address bar', async () => {
  const api = acceptApi(memberPreview);
  const { user, location } = renderApp('/accept#token=tok-123');

  expect(await screen.findByText('new.person@example.test')).toBeInTheDocument();
  expect(screen.getByText(/invited as a Member/)).toBeInTheDocument();
  expect(location()).toBe('/accept');
  expect(api.calls.find((c) => c.path === '/invitations/preview')?.body).toEqual({ token: 'tok-123' });
  expect(screen.queryByRole('img', { name: /QR code/ })).not.toBeInTheDocument();

  await choosePassword(user);
  await user.click(screen.getByRole('button', { name: 'Create account' }));

  expect(await screen.findByText('Your account is ready.')).toBeInTheDocument();
  expect(screen.getByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/sign-in');
  const accept = api.calls.find((c) => c.path === '/invitations/accept');
  expect(accept?.body).toEqual({ token: 'tok-123', password });
  expect(accept?.headers['x-xsrf-token']).toBe('csrf-anonymous');
  // No authenticator app, so nothing for a recovery code to stand in for.
  expect(screen.queryByRole('list', { name: 'Your recovery codes' })).not.toBeInTheDocument();
});

test('setting up an authenticator app ends with the recovery codes, shown once', async () => {
  const recoveryCodes = ['BCDFG-HJKMN', 'PQRTV-WXY23'];
  acceptApi(adminPreview, { status: 201, body: { status: 'account_created', recoveryCodes } });
  const { user } = renderApp('/accept#token=tok-123');

  await choosePassword(user);
  await user.type(screen.getByLabelText('6-digit code from the app'), '123456');
  await user.click(screen.getByRole('button', { name: 'Create account' }));

  const list = await screen.findByRole('list', { name: 'Your recovery codes' });
  expect(within(list).getAllByRole('listitem').map((li) => li.textContent)).toEqual(recoveryCodes);
  expect(screen.getByText(/They won’t be shown again/)).toBeInTheDocument();
  expect(screen.getByRole('link', { name: 'Sign in' })).toBeInTheDocument();
});

test('an admin must scan the QR code and enter a code before the account is made', async () => {
  const api = acceptApi(adminPreview);
  const { user } = renderApp('/accept#token=tok-123');

  expect(await screen.findByRole('img', { name: 'QR code to add this account to an authenticator app' })).toBeInTheDocument();
  expect(screen.getByText('JBSW Y3DP EHPK 3PXP')).toBeInTheDocument();
  expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
  await choosePassword(user);
  await user.click(screen.getByRole('button', { name: 'Create account' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('Enter the 6 digits your authenticator app shows.');
  expect(screen.getByLabelText('6-digit code from the app')).toHaveAttribute('aria-invalid', 'true');
  expect(api.calls.some((c) => c.path === '/invitations/accept')).toBe(false);

  await user.type(screen.getByLabelText('6-digit code from the app'), '123 456');
  await user.click(screen.getByRole('button', { name: 'Create account' }));

  await screen.findByText('Your account is ready.');
  expect(api.calls.find((c) => c.path === '/invitations/accept')?.body).toEqual({
    token: 'tok-123',
    password,
    enrolment: 'sealed-1',
    code: '123456',
  });
});

test('a member can choose to add an authenticator app', async () => {
  const api = acceptApi(memberPreview);
  const { user } = renderApp('/accept#token=tok-123');

  await user.click(await screen.findByRole('checkbox', { name: /authenticator app/ }));
  expect(screen.getByRole('img', { name: /QR code/ })).toBeInTheDocument();
  await choosePassword(user);
  await user.type(screen.getByLabelText('6-digit code from the app'), '654321');
  await user.click(screen.getByRole('button', { name: 'Create account' }));

  await screen.findByText('Your account is ready.');
  expect(api.calls.find((c) => c.path === '/invitations/accept')?.body).toMatchObject({ enrolment: 'sealed-1', code: '654321' });
});

test('a wrong code offers a new QR code, which is what gets sent next', async () => {
  let accepts = 0;
  let previews = 0;
  const api = fakeApi({
    'GET /auth/csrf': csrf,
    'POST /invitations/preview': () => ({ status: 200, body: { ...adminPreview, enrolment: `sealed-${String(++previews)}` } }),
    'POST /invitations/accept': () =>
      ++accepts === 1
        ? { status: 400, body: { title: 'One or more validation errors occurred.', errors: { code: ['Scan the code again and enter the 6 digits your app shows.'] } } }
        : { status: 201, body: { status: 'account_created' } },
  });
  const { user } = renderApp('/accept#token=tok-123');

  await choosePassword(user);
  await user.type(screen.getByLabelText('6-digit code from the app'), '111111');
  await user.click(screen.getByRole('button', { name: 'Create account' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Scan the code again');

  await user.click(screen.getByRole('button', { name: 'Show a new QR code' }));
  await waitFor(() => expect(screen.getByRole('button', { name: 'Create account' })).toBeEnabled());
  expect(screen.getByLabelText('6-digit code from the app')).toHaveValue('');
  expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  await user.type(screen.getByLabelText('6-digit code from the app'), '222222');
  await user.click(screen.getByRole('button', { name: 'Create account' }));

  await screen.findByText('Your account is ready.');
  const sent = api.calls.filter((c) => c.path === '/invitations/accept').map((c) => (c.body as { enrolment: string }).enrolment);
  expect(sent).toEqual(['sealed-1', 'sealed-2']);
});

test('passwords are checked before anything is sent', async () => {
  const api = acceptApi(memberPreview);
  const { user } = renderApp('/accept#token=tok-123');

  await user.type(await screen.findByLabelText('Password'), 'too short');
  await user.click(screen.getByRole('button', { name: 'Create account' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Choose a password of 12 to 128 characters.');
  expect(screen.getByLabelText('Password')).toHaveAttribute('aria-invalid', 'true');

  await user.clear(screen.getByLabelText('Password'));
  await choosePassword(user, 'something else entirely');
  await user.click(screen.getByRole('button', { name: 'Create account' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('The two passwords don’t match.');

  expect(api.calls.some((c) => c.path === '/invitations/accept')).toBe(false);
});

test('the server’s password rules are shown in its words', async () => {
  acceptApi(memberPreview, {
    status: 400,
    body: { title: 'The account wasn’t created', errors: { PasswordTooCommon: ['That password is too common. Choose another.'] } },
  });
  const { user } = renderApp('/accept#token=tok-123');

  await choosePassword(user);
  await user.click(screen.getByRole('button', { name: 'Create account' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('That password is too common. Choose another.');
  expect(screen.getByLabelText('Password')).toHaveAttribute('aria-invalid', 'true');
});

test('a reset link asks for the current password and a new app, then sends them to sign in', async () => {
  const api = acceptApi(resetPreview, { status: 200, body: { status: 'totp_enrolled' } });
  const { user } = renderApp('/accept#token=reset-1');

  expect(await screen.findByText(/An admin reset the authenticator app for/)).toHaveTextContent('Your old app and recovery codes no longer work.');
  expect(screen.queryByText(/invited as/)).not.toBeInTheDocument();
  expect(screen.getByLabelText('Current password')).toHaveAttribute('autocomplete', 'current-password');
  expect(screen.queryByLabelText('Password again')).not.toBeInTheDocument();
  expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
  expect(screen.getByRole('img', { name: /QR code/ })).toBeInTheDocument();

  // A short current password is still sent: the length rules are for choosing one.
  await user.type(screen.getByLabelText('Current password'), 'old pw');
  await user.type(screen.getByLabelText('6-digit code from the app'), '123456');
  await user.click(screen.getByRole('button', { name: 'Save the new app' }));

  expect(await screen.findByText('Your new authenticator app is set up.')).toBeInTheDocument();
  expect(screen.getByRole('link', { name: 'Sign in with your new code' })).toHaveAttribute('href', '/sign-in');
  expect(api.calls.find((c) => c.path === '/invitations/accept')?.body).toEqual({
    token: 'reset-1',
    password: 'old pw',
    enrolment: 'sealed-1',
    code: '123456',
  });
});

test('a reset link needs the password and a code before anything is sent', async () => {
  const api = acceptApi(resetPreview);
  const { user } = renderApp('/accept#token=reset-1');

  await user.click(await screen.findByRole('button', { name: 'Save the new app' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Enter your current password.');
  expect(screen.getByLabelText('Current password')).toHaveAttribute('aria-invalid', 'true');

  await user.type(screen.getByLabelText('Current password'), password);
  await user.click(screen.getByRole('button', { name: 'Save the new app' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Enter the 6 digits your authenticator app shows.');

  expect(api.calls.some((c) => c.path === '/invitations/accept')).toBe(false);
});

test('a wrong current password is marked on the password field', async () => {
  acceptApi(resetPreview, {
    status: 400,
    body: { title: 'One or more validation errors occurred.', errors: { password: ['That isn’t this account’s password, or the account is locked for now.'] } },
  });
  const { user } = renderApp('/accept#token=reset-1');

  await user.type(await screen.findByLabelText('Current password'), 'not it');
  await user.type(screen.getByLabelText('6-digit code from the app'), '123456');
  await user.click(screen.getByRole('button', { name: 'Save the new app' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('That isn’t this account’s password, or the account is locked for now.');
  expect(screen.getByLabelText('Current password')).toHaveAttribute('aria-invalid', 'true');
  expect(screen.getByLabelText('6-digit code from the app')).toHaveAttribute('aria-invalid', 'false');
});

test('a used or expired link says so', async () => {
  const unusable = { status: 404, body: { title: 'This link can’t be used', detail: 'It may have expired or been used already. Ask an admin for a new one.' } };
  fakeApi({ 'GET /auth/csrf': csrf, 'POST /invitations/preview': unusable });
  renderApp('/accept#token=old');
  expect(await screen.findByRole('alert')).toHaveTextContent('This link can’t be used. It may have expired or been used already.');
});

test('a link used in another tab while the form was open says so', async () => {
  acceptApi(memberPreview, { status: 404, body: { title: 'This link can’t be used', detail: 'Ask an admin for a new one.' } });
  const { user } = renderApp('/accept#token=tok-123');

  await choosePassword(user);
  await user.click(screen.getByRole('button', { name: 'Create account' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('This link can’t be used. Ask an admin for a new one.');
  expect(screen.queryByLabelText('Password')).not.toBeInTheDocument();
});

test('without a token nothing is asked of the server', async () => {
  const api = fakeApi({});
  renderApp('/accept');

  expect(await screen.findByText(/This page needs the link from your invitation/)).toBeInTheDocument();
  expect(api.calls).toEqual([]);
});

test('the token is read from the fragment only', () => {
  expect(tokenFromHash('#token=abc')).toBe('abc');
  expect(tokenFromHash('#token=a%2Bb')).toBe('a+b');
  expect(tokenFromHash('#other=1&token=abc')).toBe('abc');
  expect(tokenFromHash('')).toBeNull();
  expect(tokenFromHash('#token=')).toBeNull();
  expect(tokenFromHash('#token=%20')).toBeNull();
});

test('the key is grouped in fours', () => {
  expect(groupedSecret('JBSWY3DPEHPK3PXP')).toBe('JBSW Y3DP EHPK 3PXP');
  expect(groupedSecret('ABCDEF')).toBe('ABCD EF');
  expect(groupedSecret('ABCD')).toBe('ABCD');
});

async function acceptThenReopen(reopen: (ui: ReturnType<typeof renderApp>) => Promise<void>) {
  let accepted = false;
  const api = fakeApi({
    'GET /auth/csrf': csrf,
    'POST /invitations/preview': () =>
      accepted
        ? { status: 404, body: { title: 'This link can’t be used', detail: 'It may have expired or been used already.' } }
        : { status: 200, body: memberPreview },
    'POST /invitations/accept': () => {
      accepted = true;
      return { status: 201, body: { status: 'account_created' } };
    },
  });
  const ui = renderApp('/accept#token=tok-123');
  await choosePassword(ui.user);
  await ui.user.click(screen.getByRole('button', { name: 'Create account' }));
  await screen.findByText('Your account is ready.');

  await reopen(ui);

  expect(await screen.findByRole('alert')).toHaveTextContent('This link can’t be used');
  expect(api.calls.filter((c) => c.path === '/invitations/preview')).toHaveLength(2);
  expect(ui.location()).toBe('/accept');
}

// Opening a link again in the same tab changes only the fragment and doesn't reload the page.
test('a link opened again in the same tab is checked again, when the router sees it', async () => {
  await acceptThenReopen((ui) => ui.navigateTo('/accept#token=tok-123'));
});

test('a link opened again in the same tab is checked again, when only the browser sees it', async () => {
  await acceptThenReopen(() =>
    act(async () => {
      window.location.hash = '#token=tok-123';
      await new Promise((resolve) => window.addEventListener('hashchange', resolve, { once: true }));
    }),
  );
});

test('a set-up link for someone without a password lets them choose one', async () => {
  const api = acceptApi({ ...resetPreview, setsPassword: true }, { status: 200, body: { status: 'totp_enrolled' } });
  const { user } = renderApp('/accept#token=tok-123');

  await choosePassword(user);
  await user.type(screen.getByLabelText('6-digit code from the app'), '123456');
  await user.click(screen.getByRole('button', { name: 'Save' }));

  expect(await screen.findByText('Your password and authenticator app are set up.')).toBeInTheDocument();
  expect(api.calls.find((c) => c.path === '/invitations/accept')?.body).toMatchObject({ password, code: '123456' });
});
