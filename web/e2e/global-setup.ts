import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { auditorEmail, generateOrg } from '../seed/generate.ts';
import { loadOrg } from '../seed/load.ts';
import { authDir, statePath, type E2EState } from './state.ts';

/** The setup link from CI's smoke step, or a fresh one from bootstrap-admin on a local stack. */
function setupLink(): string {
  if (process.env.E2E_SETUP_LINK) {
    return process.env.E2E_SETUP_LINK;
  }
  const output = execFileSync('docker', ['compose', 'run', '--rm', 'web', 'bootstrap-admin', '--email', 'admin@example.test'], {
    cwd: join(import.meta.dirname, '..', '..'),
    encoding: 'utf8',
  });
  const link = /https:\/\/\S+accept#token=\S+/.exec(output)?.[0];
  if (!link) {
    throw new Error(`bootstrap-admin gave no setup link. Is the stack fresh? It said:\n${output}`);
  }
  return link;
}

export default async function globalSetup() {
  const today = new Date();
  const org = generateOrg({ today });
  // A new password each run; it only exists in this run's gitignored state file.
  const password = `e2e-${randomBytes(16).toString('hex')}`;
  const loaded = await loadOrg({
    baseUrl: process.env.E2E_BASE_URL ?? 'https://localhost:8443',
    setupLink: setupLink(),
    password,
    org,
    campaign: { name: 'Quarterly access review (synthetic)', dueOn: new Date(today.getTime() + 30 * 86_400_000).toISOString().slice(0, 10) },
    log: (message) => console.log(`[seed] ${message}`),
  });

  const reviewer = org.people.find((p) => p.email === org.reviewer);
  const state: E2EState = {
    password,
    adminEmail: loaded.adminEmail,
    adminTotpSecret: loaded.adminTotpSecret,
    adminTotpStep: loaded.adminTotpStep,
    auditorEmail,
    reviewer: org.reviewer,
    reviewerTeam: org.people.filter((p) => p.managerId === reviewer?.employeeId).map((p) => p.name),
    campaignId: loaded.campaignId ?? '',
    systemIds: loaded.systemIds,
  };
  mkdirSync(authDir, { recursive: true });
  writeFileSync(statePath, JSON.stringify(state, null, 2));
}
