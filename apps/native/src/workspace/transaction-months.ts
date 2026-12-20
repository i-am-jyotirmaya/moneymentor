// Keep quiet months between the first visible transaction and the current month.
export function monthRange(first: string | null | undefined, current: string) {
  const start = first && first < current ? first : current;
  const firstYear = Number(start.slice(0, 4));
  const lastYear = Number(current.slice(0, 4));
  return {
    start,
    years: Array.from({ length: lastYear - firstYear + 1 }, (_, index) => lastYear - index),
    months(year: number) {
      return Array.from({ length: 12 }, (_, index) => `${year}-${String(index + 1).padStart(2, '0')}`)
        .filter(key => key >= start && key <= current);
    },
  };
}
