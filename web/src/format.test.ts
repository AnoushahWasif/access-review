import { countsText, formatTime, words } from './format';

test('times are shown in UTC to the minute, the same on every machine', () => {
  expect(formatTime('2026-12-09T14:03:27.123+05:00')).toBe('2026-12-09 09:03 UTC');
});

test('a missing or broken time doesn’t crash the page', () => {
  expect(formatTime(null)).toBe('');
  expect(formatTime(undefined)).toBe('');
  expect(formatTime('not a date')).toBe('not a date');
});

test('count keys read as words', () => {
  expect(words('grantsAdded')).toBe('grants added');
  expect(words('remediationsVerified')).toBe('remediations verified');
});

test('counts keep zeros and skip anything that isn’t a number', () => {
  expect(countsText({ grantsAdded: 3, grantsRemoved: 0, note: 'x', nested: { a: 1 } })).toBe('grants added 3, grants removed 0');
  expect(countsText(null)).toBe('');
});
