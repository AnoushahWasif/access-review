import { safeNext } from './session';

test.each([
  ['/reviews', '/reviews'],
  ['/reviews?campaignId=c1', '/reviews?campaignId=c1'],
  [null, '/'],
  ['', '/'],
  ['reviews', '/'],
  ['//evil.test', '/'],
  ['//evil.test/reviews', '/'],
  ['/\\evil.test', '/'],
  ['https://evil.test', '/'],
  ['javascript:alert(1)', '/'],
  ['/sign-in?next=/reviews', '/'],
])('after sign-in, %s goes to %s', (next, expected) => {
  expect(safeNext(next)).toBe(expected);
});
