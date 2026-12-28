import { expect, test } from '@playwright/test';
import { readState } from './state.ts';

const mailpit = process.env.E2E_MAIL_URL ?? 'http://localhost:8025';

interface Message {
  ID: string;
  Subject: string;
  To: { Address: string }[];
  Text: string;
}

test.setTimeout(120_000);

test('the reviewer got one email with a link to their reviews and nothing about them', async ({ request }) => {
  const { reviewer, reviewerTeam } = readState();
  const search = `${mailpit}/api/v1/search?query=${encodeURIComponent(`to:"${reviewer}"`)}`;
  const inbox = async () => ((await (await request.get(search)).json()) as { messages: Message[] }).messages;

  // The worker looks once a minute.
  await expect.poll(async () => (await inbox()).length, { timeout: 90_000, intervals: [2_000] }).toBe(1);
  const [summary] = await inbox();
  const message = (await (await request.get(`${mailpit}/api/v1/message/${summary?.ID ?? ''}`)).json()) as Message;

  expect(message.Subject).toBe('You have access to review');
  expect(message.Text).toContain('https://localhost:8443/reviews');
  expect(message.Text).not.toContain('Quarterly access review');
  for (const name of reviewerTeam) {
    expect(message.Text).not.toContain(name);
  }
});
