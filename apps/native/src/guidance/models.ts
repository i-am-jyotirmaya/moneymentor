import type { FinanceClient } from '../api/client';

export type Reminder = {
  mode: 'Off' | 'Adaptive' | 'Fixed'; minute: number | null; days: number[] | null;
  quietStart: number; quietEnd: number; weeklyLimit: number;
};
export type Insights = {
  enabled: boolean; style: 'numbers' | 'tips' | 'quotes'; learn: boolean; reviewDay: number;
  goals: boolean; judgments: boolean; weekly: boolean; paused: boolean;
};
export type Period = {
  from: string; through: string; net: number; count: number; days: number; average: number | null;
  entries: { id: string; date: string; kind: string; amount: number; updatedAt: string }[];
};
export type Comparison = {
  question: { id: string; categoryId: string; currency: string; due: string; repeated: boolean; revised: boolean; zone: string };
  category: string; before: Period; after: Period; version: string; ready: boolean; supported: boolean; difference: number | null;
};
export type Suggestion = {
  id: string; topic: string; title: string; fact: string; why: string;
  version: string; tip: string | null; quote: string | null; before: Period | null; after: Period | null;
};
export type Guidance = {
  revision: number; available: boolean; insights: Insights; followingId: string | null; following: Comparison | null; card: Suggestion | null; message: string | null;
  reminder: {
    options: Reminder; revision: number; device: string | null; zone: string | null; pausedUntil: string | null;
    blocked: string | null; next: { at: string; choice: { reason: string; window: number } } | null; available: boolean; selected: boolean;
  };
};

export function guidance(client: FinanceClient, action: string, fields: Record<string, unknown> = {}) {
  return client.request<Guidance>('/api/guidance', 'POST', { ...fields, action });
}
export function timeLabel(value: number | null) {
  return value === null ? '' : [Math.floor(value / 60), value % 60].map(n => String(n).padStart(2, '0')).join(':');
}
export function parseTime(value: string) {
  if (!/^([01]\d|2[0-3]):[0-5]\d$/.test(value)) throw new Error('Enter a 24-hour time like 20:30.');
  return Number(value.slice(0, 2)) * 60 + Number(value.slice(3));
}
export function reminderReason(next: NonNullable<Guidance['reminder']['next']>) {
  const at = timeLabel(next.choice.window);
  switch (next.choice.reason) {
    case 'purchase': return 'You confirmed purchases around ' + at + '.';
    case 'logging': return 'You often log around ' + at + '.';
    case 'later': return 'You asked to be reminded later.';
    case 'fallback': return 'Using your fallback while learning.';
    default: return 'Using your chosen time.';
  }
}
export function notificationAction(identifier: string) {
  switch (identifier) {
    case 'expo.modules.notifications.actions.DEFAULT':
    case 'log': return 'log';
    case 'later': case 'bad': case 'nothing': return identifier;
    default: return null;
  }
}
