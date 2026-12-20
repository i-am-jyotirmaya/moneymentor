// Use calendar days in the phone's local timezone, including across DST changes.
export function dayLabel(sentAt: number, now: Date) {
  const date = new Date(sentAt);
  if (date.toDateString() === now.toDateString()) return 'Today';
  const yesterday = new Date(now);
  yesterday.setDate(now.getDate() - 1);
  if (date.toDateString() === yesterday.toDateString()) return 'Yesterday';
  return date.toLocaleDateString(undefined, {
    day: 'numeric', month: 'short', ...(date.getFullYear() !== now.getFullYear() ? { year: 'numeric' } : {}),
  });
}

export function startsDay(sentAt: number, previous?: number) {
  return previous === undefined || new Date(sentAt).toDateString() !== new Date(previous).toDateString();
}

export function messageTime(sentAt: number) {
  return new Date(sentAt).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });
}

export function nextMidnight(now: Date) {
  return new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1).getTime() - now.getTime();
}
