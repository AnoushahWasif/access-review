import { readFileSync } from 'node:fs';
import { join } from 'node:path';

/** What global setup made, for the tests. Lives in e2e/.auth/, which is gitignored. */
export interface E2EState {
  password: string;
  adminEmail: string;
  adminTotpSecret: string;
  /** The TOTP step seeding last signed the admin in with; the next sign-in needs a later one (#31). */
  adminTotpStep: number;
  auditorEmail: string;
  reviewer: string;
  /** Names of the reviewer's direct reports: the only people whose items they should see. */
  reviewerTeam: string[];
  campaignId: string;
  systemIds: string[];
}

export const authDir = join(import.meta.dirname, '.auth');
export const statePath = join(authDir, 'state.json');
export const storageFor = (role: 'reviewer' | 'admin' | 'auditor') => join(authDir, `${role}.json`);

export function readState(): E2EState {
  return JSON.parse(readFileSync(statePath, 'utf8')) as E2EState;
}
