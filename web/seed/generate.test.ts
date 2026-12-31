// @vitest-environment node
import { adminEmail, auditorEmail, generateOrg, grantsCsv, peopleCsv, type Grant, type SyntheticOrg } from './generate.ts';

const today = new Date('2027-01-15T09:00:00Z');
const org = generateOrg({ today });

test('the same seed gives the same company, another seed a different one', () => {
  expect(generateOrg({ today })).toEqual(org);
  expect(generateOrg({ today, seed: 7 }).people.map((p) => p.name)).not.toEqual(org.people.map((p) => p.name));
});

test('the company has exactly the size asked for', () => {
  expect(org.people).toHaveLength(120);
  expect(generateOrg({ today, people: 60 }).people).toHaveLength(60);
  expect(generateOrg({ today, people: 1000 }).people).toHaveLength(1000);
});

test.each([59, 50_001, 120.5, Number.NaN])('a size of %s is refused', (people) => {
  expect(() => generateOrg({ today, people })).toThrow(RangeError);
});

test('the HR file would pass the import: unique ids and emails, real managers, end dates for leavers', () => {
  const ids = new Set(org.people.map((p) => p.employeeId));
  expect(ids.size).toBe(org.people.length);
  expect(new Set(org.people.map((p) => p.email.toLowerCase())).size).toBe(org.people.length);
  for (const p of org.people) {
    expect(p.email.endsWith('@example.test')).toBe(true);
    if (p.managerId !== null) {
      expect(ids.has(p.managerId)).toBe(true);
      expect(p.managerId).not.toBe(p.employeeId);
    }
    if (p.status === 'left') {
      expect(p.endDate).not.toBeNull();
      expect((p.endDate ?? '') < '2027-01-15').toBe(true);
    }
  }
  expect(org.people.filter((p) => p.managerId === null)).toHaveLength(1);
});

test('every login that reviews is the CEO or a department head, and still active', () => {
  expect(org.logins.slice(0, 2)).toEqual([
    { email: adminEmail, role: 'admin' },
    { email: auditorEmail, role: 'auditor' },
  ]);
  const ceo = org.people.find((p) => p.managerId === null);
  expect(org.logins[2]).toEqual({ email: ceo?.email, role: 'member' });
  expect(ceo?.status).toBe('active');
  for (const login of org.logins.slice(3)) {
    const head = org.people.find((p) => p.email === login.email);
    expect(head?.managerId).toBe(ceo?.employeeId);
    expect(head?.status).toBe('active');
  }
  const reviewer = org.people.find((p) => p.email === org.reviewer);
  expect(org.people.filter((p) => p.managerId === reviewer?.employeeId).length).toBeGreaterThan(5);
});

test('each system file would pass the import: one login and email per account, one privilege per entitlement', () => {
  for (const system of org.systems) {
    const accounts = new Map<string, Grant>();
    const entitlements = new Map<string, boolean>();
    const pairs = new Set<string>();
    for (const g of system.grants) {
      const first = accounts.get(g.accountId) ?? g;
      accounts.set(g.accountId, first);
      expect([g.login, g.email]).toEqual([first.login, first.email]);
      expect(entitlements.get(g.entitlement) ?? g.privileged).toBe(g.privileged);
      entitlements.set(g.entitlement, g.privileged);
      expect(pairs.has(`${g.accountId}|${g.entitlement}`)).toBe(false);
      pairs.add(`${g.accountId}|${g.entitlement}`);
    }
    expect(org.logins.some((l) => l.email === system.owner)).toBe(true);
  }
});

/** The hints the server would give, worked out the same way as RiskHints for CSV systems. */
function hintsOf(o: SyntheticOrg) {
  const byEmail = new Map(o.people.map((p) => [p.email.toLowerCase(), p]));
  const now = today.getTime();
  const hints = new Set<string>();
  for (const system of o.systems) {
    const sizes = new Map<string, number>();
    const holders = new Map<string, Set<string>>();
    for (const p of o.people.filter((x) => x.status === 'active')) {
      sizes.set(p.department, (sizes.get(p.department) ?? 0) + 1);
    }
    for (const g of system.grants) {
      const p = g.email ? byEmail.get(g.email.toLowerCase()) : undefined;
      if (p?.status === 'active') {
        const key = `${p.department}|${g.entitlement}`;
        holders.set(key, (holders.get(key) ?? new Set()).add(p.employeeId));
      }
    }
    for (const g of system.grants) {
      const p = g.email ? byEmail.get(g.email.toLowerCase()) : undefined;
      if (!p) hints.add('unlinked');
      else if (p.status === 'left') hints.add('leaver');
      if (g.lastLogin && now - Date.parse(g.lastLogin) > 90 * 86_400_000) hints.add('dormant');
      if (g.privileged) hints.add('privileged');
      const size = p?.status === 'active' ? (sizes.get(p.department) ?? 0) : 0;
      if (p?.status === 'active' && size >= 5 && (holders.get(`${p.department}|${g.entitlement}`)?.size ?? 0) * 5 < size) {
        hints.add('rare_for_team');
      }
    }
  }
  return hints;
}

test('every risk hint a CSV system can give shows up at least once', () => {
  // outside_collaborator comes only from GitHub, so the recorded GitHub fixtures cover it.
  expect([...hintsOf(org)].sort()).toEqual(['dormant', 'leaver', 'privileged', 'rare_for_team', 'unlinked']);
  expect([...hintsOf(generateOrg({ today, people: 60 }))].sort()).toEqual(['dormant', 'leaver', 'privileged', 'rare_for_team', 'unlinked']);
});

test('CSV files quote what needs quoting, so a formula or a comma stays one cell', () => {
  const grants = grantsCsv(org.systems[0]?.grants ?? []);
  expect(grants.startsWith('account_id,login,email,entitlement,privileged,last_login\r\n')).toBe(true);
  expect(grants).toContain('aws-bot-2,"=HYPERLINK(""http://example.test"")",,ReadOnly,false,\r\n');
  expect(grants.endsWith('\r\n')).toBe(true);

  const csv = peopleCsv([
    { employeeId: 'E1', email: 'a@example.test', name: 'Lee, Sam "Sammy"', department: 'Sales', managerId: null, status: 'active', endDate: null },
  ]);
  expect(csv).toBe(
    'employee_id,email,name,department,manager_employee_id,status,end_date\r\nE1,a@example.test,"Lee, Sam ""Sammy""",Sales,,active,\r\n',
  );
});
