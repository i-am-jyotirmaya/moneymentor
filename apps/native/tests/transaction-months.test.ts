import { monthRange } from '../src/workspace/transaction-months';

test('October through December includes an empty November, with no earlier or future months', () => {
  const range = monthRange('2026-10', '2026-12');
  expect(range.years).toEqual([2026]);
  expect(range.months(2026)).toEqual(['2026-10', '2026-11', '2026-12']);
  expect(range.months(2025)).toEqual([]);
});

test('long histories allow direct year jumps with bounded partial years', () => {
  const range = monthRange('2016-11', '2026-02');
  expect(range.years).toHaveLength(11);
  expect(range.months(2016)).toEqual(['2016-11', '2016-12']);
  expect(range.months(2020)).toHaveLength(12);
  expect(range.months(2026)).toEqual(['2026-01', '2026-02']);
});

test.each([null, undefined, '2027-05'])('no prior transactions (%s) offers the current month', first => {
  expect(monthRange(first, '2026-03').months(2026)).toEqual(['2026-03']);
});
