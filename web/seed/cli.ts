/**
 * npm run seed -- --setup-link "<link from bootstrap-admin>" [--campaign] [--people 120] [--seed 42]
 * npm run seed -- --out seed-files    (only write the CSV files, to upload by hand)
 *
 * The password for every seeded account comes from SEED_PASSWORD, never from an argument, so it
 * stays out of shell history and process lists. For the Compose stack's self-signed certificate,
 * set NODE_EXTRA_CA_CERTS=../.certs/localhost.crt.
 */
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { parseArgs } from 'node:util';
import { generateOrg, grantsCsv, peopleCsv, type SyntheticOrg } from './generate.ts';
import { loadOrg } from './load.ts';

function fail(message: string): never {
  console.error(message);
  process.exit(2);
}

const { values } = parseArgs({
  options: {
    'setup-link': { type: 'string' },
    url: { type: 'string', default: 'https://localhost:8443' },
    people: { type: 'string', default: '120' },
    seed: { type: 'string', default: '42' },
    campaign: { type: 'boolean', default: false },
    out: { type: 'string' },
  },
});

const today = new Date();
let org: SyntheticOrg;
try {
  org = generateOrg({ people: Number(values.people), seed: Number(values.seed), today });
} catch (e) {
  fail(e instanceof Error ? e.message : String(e));
}

if (values.out) {
  mkdirSync(values.out, { recursive: true });
  writeFileSync(join(values.out, 'people.csv'), peopleCsv(org.people));
  for (const system of org.systems) {
    writeFileSync(join(values.out, `${system.name.toLowerCase()}.csv`), grantsCsv(system.grants));
  }
  console.log(`Wrote people.csv and ${String(org.systems.length)} system files to ${values.out}.`);
  process.exit(0);
}

const password = process.env.SEED_PASSWORD ?? '';
if (password.length < 12) {
  fail('Set SEED_PASSWORD to the password for the seeded accounts: at least 12 characters, not a common one.');
}
if (!values['setup-link']) {
  fail('Pass --setup-link with the link printed by: docker compose run --rm web bootstrap-admin --email admin@example.test');
}

const dueOn = new Date(today.getTime() + 30 * 86_400_000).toISOString().slice(0, 10);
try {
  const loaded = await loadOrg({
    baseUrl: values.url,
    setupLink: values['setup-link'],
    password,
    org,
    campaign: values.campaign ? { name: 'Quarterly access review (synthetic)', dueOn } : undefined,
    log: (message) => console.log(message),
  });
  console.log('');
  console.log(`Done. Every account below uses the SEED_PASSWORD you set.`);
  console.log(`  admin    ${loaded.adminEmail}  (TOTP key ${loaded.adminTotpSecret}: add it to an authenticator app)`);
  for (const login of org.logins.filter((l) => l.role !== 'admin')) {
    console.log(`  ${login.role.padEnd(8)} ${login.email}${login.email === org.reviewer ? '  (has a team to review)' : ''}`);
  }
} catch (e) {
  const message = e instanceof Error ? e.message : String(e);
  if (/self[- ]signed|certificate/i.test(message) || /certificate/i.test(String((e as { cause?: unknown }).cause))) {
    fail(`TLS failed: ${message}. For the local stack, set NODE_EXTRA_CA_CERTS to .certs/localhost.crt.`);
  }
  fail(`Seeding stopped: ${message}`);
}
