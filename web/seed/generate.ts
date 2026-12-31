/**
 * A made-up company for demos and end-to-end tests: departments, managers, leavers, contractors,
 * service accounts, rare admin grants and dormant accounts. The same seed always gives the same
 * company, so test runs are repeatable. Everything is synthetic: names come from short lists
 * below and every address is under example.test, which can never be a real domain (RFC 2606).
 */

export interface Person {
  employeeId: string;
  email: string;
  name: string;
  department: string;
  managerId: string | null;
  status: 'active' | 'left';
  endDate: string | null;
}

export interface Grant {
  accountId: string;
  login: string;
  email: string | null;
  entitlement: string;
  privileged: boolean;
  lastLogin: string | null;
}

export interface SystemFile {
  name: string;
  /** Email of the login that owns the system. */
  owner: string;
  grants: Grant[];
}

export interface Login {
  email: string;
  role: 'admin' | 'auditor' | 'member';
}

export interface SyntheticOrg {
  people: Person[];
  systems: SystemFile[];
  /** App accounts to create. Department heads are members, so they review their teams. */
  logins: Login[];
  /** A head with a team, for journeys that need a reviewer with items. */
  reviewer: string;
}

export interface Options {
  /** People in the HR file: 60 to 50,000, so every department has a head and a team. */
  people?: number;
  seed?: number;
  /** "Now" for end dates and last logins; the loader passes the real date. */
  today: Date;
}

export const domain = 'example.test';
export const adminEmail = `admin@${domain}`;
export const auditorEmail = `auditor@${domain}`;

const firstNames = [
  'Amara', 'Bilal', 'Chen', 'Dara', 'Elif', 'Farah', 'Goran', 'Hana', 'Imran', 'Jonas', 'Kavya', 'Leila', 'Mateo', 'Nadia',
  'Omar', 'Priya', 'Quinn', 'Rosa', 'Sami', 'Tariq', 'Uma', 'Viktor', 'Wen', 'Yusuf', 'Zara', 'Aiko', 'Bruno', 'Celia',
];
const lastNames = [
  'Ahmed', 'Baker', 'Costa', 'Dubois', 'Eriksen', 'Fischer', 'Garcia', 'Haddad', 'Ito', 'Jensen', 'Khan', 'Lopez', 'Moreau',
  'Novak', "O'Neill", 'Park', 'Qureshi', 'Rossi', 'Silva', 'Tanaka', 'Usman', 'Varga', 'Weber', 'Yilmaz', 'Zhang',
];

/** Share of everyone outside Leadership, by department. */
const departments: [string, number][] = [
  ['Engineering', 0.36],
  ['Sales', 0.2],
  ['Support', 0.16],
  ['Finance', 0.1],
  ['Security', 0.08],
  ['People', 0.1],
];

/** mulberry32: small, fast and the same in every JavaScript engine. Not for secrets. */
function random(seed: number) {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function isoDate(date: Date): string {
  return date.toISOString().slice(0, 10);
}

function daysBefore(today: Date, days: number): Date {
  return new Date(today.getTime() - days * 86_400_000);
}

export function generateOrg({ people: size = 120, seed = 42, today }: Options): SyntheticOrg {
  if (!Number.isInteger(size) || size < 60 || size > 50_000) {
    throw new RangeError('people must be a whole number from 60 to 50,000');
  }
  const rand = random(seed);
  const pick = <T>(list: readonly T[]): T => list[Math.floor(rand() * list.length)] as T;
  const chance = (p: number) => rand() < p;

  const usedEmails = new Set<string>();
  function emailFor(name: string): string {
    const base = name
      .toLowerCase()
      .replace(/[^a-z ]/g, '')
      .trim()
      .replace(/ +/g, '.');
    let email = `${base}@${domain}`;
    for (let n = 2; usedEmails.has(email); n++) {
      email = `${base}${String(n)}@${domain}`;
    }
    usedEmails.add(email);
    return email;
  }

  let nextId = 1;
  function person(department: string, managerId: string | null, prefix = 'E'): Person {
    const name = `${pick(firstNames)} ${pick(lastNames)}`;
    return {
      employeeId: `${prefix}${String(nextId++).padStart(5, '0')}`,
      email: emailFor(name),
      name,
      department,
      managerId,
      status: 'active',
      endDate: null,
    };
  }

  const ceo = person('Leadership', null);
  const people: Person[] = [ceo];
  const heads = new Map<string, Person>();
  for (const [department] of departments) {
    const head = person(department, ceo.employeeId);
    heads.set(department, head);
    people.push(head);
  }

  const rest = size - people.length;
  const counts = departments.map(([department, share]) => [department, Math.max(4, Math.floor(rest * share))] as const);
  let assigned = counts.reduce((sum, [, n]) => sum + n, 0);
  for (const [department, count] of counts) {
    const head = heads.get(department) as Person;
    // Engineering soaks up rounding, so the total is exactly what was asked for.
    const extra = department === 'Engineering' ? rest - assigned : 0;
    assigned += extra;
    for (let i = 0; i < count + extra; i++) {
      // About 6% contractors: their own id range, same email domain.
      people.push(person(department, head.employeeId, chance(0.06) ? 'C' : 'E'));
    }
  }

  // About 5% left recently, never a head (their teams would have no manager in the file).
  const headIds = new Set([ceo.employeeId, ...[...heads.values()].map((h) => h.employeeId)]);
  for (const p of people) {
    if (!headIds.has(p.employeeId) && chance(0.05)) {
      p.status = 'left';
      p.endDate = isoDate(daysBefore(today, 3 + Math.floor(rand() * 60)));
    }
  }

  function lastLogin(): string | null {
    if (chance(0.04)) {
      return null; // Never signed in.
    }
    // About 12% dormant (over 90 days), the rest recent.
    const days = chance(0.12) ? 100 + Math.floor(rand() * 300) : Math.floor(rand() * 60);
    return daysBefore(today, days).toISOString().slice(0, 19) + 'Z';
  }

  function grantsFor(
    system: string,
    holders: Person[],
    entitlementOf: (p: Person) => [string, boolean][],
    loginOf: (p: Person) => string = (p) => p.email.split('@')[0] as string,
  ): Grant[] {
    const grants: Grant[] = [];
    holders.forEach((p, i) => {
      const accountId = `${system}-${String(i + 1).padStart(5, '0')}`;
      const login = loginOf(p);
      const seen = lastLogin();
      for (const [entitlement, privileged] of entitlementOf(p)) {
        grants.push({ accountId, login, email: p.email, entitlement, privileged, lastLogin: seen });
      }
    });
    return grants;
  }

  const inDept = (d: string) => people.filter((p) => p.department === d);
  const head = (d: string) => heads.get(d) as Person;
  const engineers = inDept('Engineering');
  const sales = inDept('Sales');
  const support = inDept('Support');
  const finance = inDept('Finance');
  const security = inDept('Security');
  const peopleTeam = inDept('People');

  // AWS: engineers read or deploy, a few admins. One salesperson with admin is the classic odd one out.
  const awsAdmins = new Set([engineers[1], engineers[2], security[1], sales[3]].filter(Boolean).map((p) => p?.employeeId));
  const aws = grantsFor(
    'aws',
    [...engineers, ...security, ...finance.slice(0, 3), sales[3] as Person],
    (p) => {
      const list: [string, boolean][] = [];
      if (p.department === 'Engineering' || p.department === 'Security') {
        list.push(chance(0.4) ? ['PowerUser', false] : ['ReadOnly', false]);
      }
      if (p.department === 'Finance') {
        list.push(['Billing', false]);
      }
      if (awsAdmins.has(p.employeeId)) {
        list.push(['AdministratorAccess', true]);
      }
      return list;
    },
    (p) => p.email.split('@')[0]?.replace('.', '-') ?? p.employeeId,
  );
  // A deploy bot with no email, and a login that's a spreadsheet formula, to prove the evidence export defuses it.
  aws.push(
    { accountId: 'aws-bot-1', login: 'ci-deploy', email: null, entitlement: 'PowerUser', privileged: false, lastLogin: lastLogin() },
    { accountId: 'aws-bot-2', login: '=HYPERLINK("http://example.test")', email: null, entitlement: 'ReadOnly', privileged: false, lastLogin: null },
  );

  // Okta: everyone has the base group; security runs it.
  const oktaAdmins = new Set(security.slice(0, 2).map((p) => p.employeeId));
  const okta = grantsFor('okta', people, (p) => {
    const list: [string, boolean][] = [['Everyone', false]];
    if (oktaAdmins.has(p.employeeId)) {
      list.push(['Okta Administrators', true]);
    }
    return list;
  });
  okta.push({ accountId: 'okta-svc-1', login: 'svc-backup', email: `svc-backup@${domain}`, entitlement: 'Everyone', privileged: false, lastLogin: lastLogin() });

  // Salesforce: sales and support, one admin, and a partner integration nobody in HR owns.
  const salesforce = grantsFor('salesforce', [...sales, ...support], (p) => {
    const list: [string, boolean][] = [[p.department === 'Sales' ? 'Standard User' : 'Service Agent', false]];
    if (p === sales[1]) {
      list.push(['System Administrator', true]);
    }
    return list;
  });
  salesforce.push({
    accountId: 'sf-int-1',
    login: 'integration@partner.example.test',
    email: 'integration@partner.example.test',
    entitlement: 'API Only',
    privileged: false,
    lastLogin: lastLogin(),
  });

  // Jira: engineering and support, one admin.
  const jira = grantsFor('jira', [...engineers, ...support], (p) => {
    const list: [string, boolean][] = [['Jira Software User', false]];
    if (p === engineers[3]) {
      list.push(['Jira Administrators', true]);
    }
    return list;
  });

  // Payroll: finance views, the People team edits, and one engineer who can view pay for no clear reason.
  const payroll = grantsFor('payroll', [...finance, ...peopleTeam, engineers[5] as Person], (p) =>
    p.department === 'People' ? [['Payroll Editor', true]] : [['Payroll Viewer', false]],
  );

  const logins: Login[] = [
    { email: adminEmail, role: 'admin' },
    { email: auditorEmail, role: 'auditor' },
    // The heads' manager, so their own access has a reviewer who is in the HR file, which the admin isn't.
    { email: ceo.email, role: 'member' },
    ...[...heads.values()].map((h) => ({ email: h.email, role: 'member' as const })),
  ];

  return {
    people,
    systems: [
      { name: 'AWS', owner: head('Engineering').email, grants: aws },
      { name: 'Okta', owner: head('Security').email, grants: okta },
      { name: 'Salesforce', owner: head('Sales').email, grants: salesforce },
      { name: 'Jira', owner: head('Engineering').email, grants: jira },
      { name: 'Payroll', owner: head('Finance').email, grants: payroll },
    ],
    logins,
    reviewer: head('Support').email,
  };
}

/** RFC 4180: quote a field when it has a comma, quote or line break; double the quotes inside. */
function field(value: string | null): string {
  const text = value ?? '';
  return /[",\r\n]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text;
}

function csv(header: string[], rows: (string | null)[][]): string {
  return [header, ...rows].map((row) => row.map(field).join(',')).join('\r\n') + '\r\n';
}

export function peopleCsv(people: Person[]): string {
  return csv(
    ['employee_id', 'email', 'name', 'department', 'manager_employee_id', 'status', 'end_date'],
    people.map((p) => [p.employeeId, p.email, p.name, p.department, p.managerId, p.status, p.endDate]),
  );
}

export function grantsCsv(grants: Grant[]): string {
  return csv(
    ['account_id', 'login', 'email', 'entitlement', 'privileged', 'last_login'],
    grants.map((g) => [g.accountId, g.login, g.email, g.entitlement, g.privileged ? 'true' : 'false', g.lastLogin]),
  );
}
