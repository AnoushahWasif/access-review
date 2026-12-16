import { grantsCsv, peopleCsv, type SyntheticOrg } from './generate.ts';
import { Session } from './session.ts';
import { totp, totpStep } from './totp.ts';

export interface LoadOptions {
  baseUrl: string;
  /** From `bootstrap-admin`: the only way in on an empty install. */
  setupLink: string;
  /** For every account created. Never logged. */
  password: string;
  org: SyntheticOrg;
  /** Also create a campaign over every system and activate it. */
  campaign?: { name: string; dueOn: string };
  log?: (message: string) => void;
  retryDelayMs?: number;
  pollMs?: number;
}

export interface Loaded {
  adminEmail: string;
  /** The admin's authenticator key: without it nobody can sign in as the admin. */
  adminTotpSecret: string;
  /** The last TOTP step the admin signed in with; the server refuses that step's code and older ones. */
  adminTotpStep: number;
  systemIds: string[];
  campaignId: string | null;
}

interface Job {
  status: 'queued' | 'running' | 'succeeded' | 'failed';
  lastError: string | null;
  outcome: { status: string; problems: unknown[]; counts: Record<string, number>; message: string | null } | null;
}

/** The token is after "#", where the setup and invitation links keep it. */
export function tokenOf(link: string): string {
  let url: URL;
  try {
    url = new URL(link);
  } catch {
    throw new Error('That isn’t a link. Pass the whole setup link that bootstrap-admin printed.');
  }
  const token = new URLSearchParams(url.hash.slice(1)).get('token');
  if (!token) {
    throw new Error('The link has no #token=… part. Pass the whole setup link that bootstrap-admin printed.');
  }
  return token;
}

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

async function until<T>(what: string, pollMs: number, check: () => Promise<T | undefined>): Promise<T> {
  const deadline = Date.now() + 180_000;
  while (Date.now() < deadline) {
    const result = await check();
    if (result !== undefined) {
      return result;
    }
    await sleep(pollMs);
  }
  throw new Error(`Gave up waiting for ${what} after 3 minutes. Is the worker running?`);
}

async function importFile(admin: Session, path: string, fileName: string, content: string, pollMs: number) {
  const { jobId } = await admin.upload<{ jobId: string }>(path, fileName, content);
  const job = await until(`the import of ${fileName}`, pollMs, async () => {
    const current = await admin.get<Job>(`/jobs/${jobId}`);
    return current.status === 'succeeded' || current.status === 'failed' ? current : undefined;
  });
  if (job.status === 'failed' || job.outcome?.status !== 'applied') {
    throw new Error(`${fileName} wasn't imported: ${JSON.stringify(job.outcome ?? job.lastError)}`);
  }
  return job.outcome.counts;
}

export async function loadOrg(options: LoadOptions): Promise<Loaded> {
  const { baseUrl, password, org } = options;
  const log = options.log ?? (() => undefined);
  const pollMs = options.pollMs ?? 1000;
  const sessionOptions = { retryDelayMs: options.retryDelayMs, log };
  const anonymous = new Session(baseUrl, sessionOptions);

  // 1. The first admin, through the setup link, with the authenticator app admins must have.
  const setupToken = tokenOf(options.setupLink);
  const preview = await anonymous.post<{ email: string; role: string; totpSecret: string; enrolment: string }>('/invitations/preview', {
    token: setupToken,
  });
  await anonymous.post('/invitations/accept', { token: setupToken, password, enrolment: preview.enrolment, code: totp(preview.totpSecret) });
  const admin = new Session(baseUrl, sessionOptions);
  // The next 30-second step's code: the server accepts it, and it isn't the code just used to enrol, which the
  // server won't take twice (#31). The step is kept so whoever signs in next waits for a newer one.
  let adminTotpStep = 0;
  await admin.signIn(preview.email, password, () => {
    const at = new Date(Date.now() + 30_000);
    adminTotpStep = totpStep(at);
    return totp(preview.totpSecret, at);
  });
  log(`Admin ${preview.email} created and signed in.`);

  // 2. Everyone else gets an invitation and accepts it, as a person would.
  for (const login of org.logins.filter((l) => l.role !== 'admin')) {
    const { link } = await admin.post<{ link: string }>('/invitations', { email: login.email, role: login.role });
    await anonymous.post('/invitations/accept', { token: tokenOf(link), password });
    log(`${login.role} ${login.email} created.`);
  }

  // 3. The HR file. It also links people to the logins just made, by email.
  const peopleCounts = await importFile(admin, '/people/import', 'people.csv', peopleCsv(org.people), pollMs);
  log(`People imported: ${JSON.stringify(peopleCounts)}`);

  // 4. Systems, each with its owner and its grants file.
  const users = await admin.get<{ id: string; email: string }[]>('/users');
  const userId = new Map(users.map((u) => [u.email.toLowerCase(), u.id]));
  const systemIds: string[] = [];
  for (const system of org.systems) {
    const created = await admin.post<{ id: string }>('/systems', {
      name: system.name,
      kind: 'csv',
      ownerUserId: userId.get(system.owner.toLowerCase()) ?? null,
    });
    systemIds.push(created.id);
    const counts = await importFile(admin, `/systems/${created.id}/import`, `${system.name.toLowerCase()}.csv`, grantsCsv(system.grants), pollMs);
    log(`${system.name}: ${JSON.stringify(counts)}`);
  }

  // 5. Optionally a campaign over everything, active so reviewers see their items.
  let campaignId: string | null = null;
  if (options.campaign) {
    const queued = await admin.post<{ campaignId: string }>('/campaigns', { ...options.campaign, systemIds });
    campaignId = queued.campaignId;
    await until('the campaign snapshot', pollMs, async () => {
      const { campaign } = await admin.get<{ campaign: { snapshotStatus: string } }>(`/campaigns/${queued.campaignId}`);
      if (campaign.snapshotStatus === 'failed') {
        throw new Error('The campaign snapshot failed; see the campaign page for why.');
      }
      return campaign.snapshotStatus === 'ready' ? true : undefined;
    });
    await admin.post(`/campaigns/${campaignId}/activate`);
    log(`Campaign "${options.campaign.name}" is active.`);
  }

  return { adminEmail: preview.email, adminTotpSecret: preview.totpSecret, adminTotpStep, systemIds, campaignId };
}
