import { safeNext } from './session';

test.each([
  ['/reviews', '/reviews'],
  ['/reviews?campaignId=c1', '/reviews?campaignId=c1'],
  [null, '/reviews'],
  ['', '/reviews'],
  ['reviews', '/reviews'],
  ['//evil.test', '/reviews'],
  ['//evil.test/reviews', '/reviews'],
  ['/\\evil.test', '/reviews'],
  ['https://evil.test', '/reviews'],
  ['javascript:alert(1)', '/reviews'],
  ['/sign-in?next=/reviews', '/reviews'],
])('after sign-in, %s goes to %s', (next, expected) => {
  expect(safeNext(next)).toBe(expected);
});
