import { FinanceClient } from '../src/api/client';
import { guidance, notificationAction, parseTime, reminderReason, timeLabel } from '../src/guidance/models';

test('all local minutes round-trip, including the quiet-hours boundary', () => {
  for (let minute = 0; minute < 1440; minute++) expect(parseTime(timeLabel(minute))).toBe(minute);
  expect(timeLabel(null)).toBe('');
  for (const invalid of ['24:00', '12:60', '7:15', '']) expect(() => parseTime(invalid)).toThrow();
});

test('only known identifiers map to actions, never arbitrary deep links', () => {
  expect(notificationAction('expo.modules.notifications.actions.DEFAULT')).toBe('log');
  for (const id of ['log', 'later', 'bad', 'nothing']) expect(notificationAction(id)).toBe(id);
  expect(notificationAction('/api/transactions')).toBeNull();
  expect(notificationAction('saved')).toBeNull();
});

test('the logging explanation never implies that a purchase was detected', () => {
  expect(reminderReason({ at: '', choice: { reason: 'logging', window: 1230 } })).toBe('You often log around 20:30.');
});

test('an unavailable selector cannot mark the assistant offline', async () => {
  const client = new FinanceClient(async request => {
    if (request.path === '/api/guidance') throw new Error('timeout');
    if (request.path === '/api/auth/login') return { status: 200, data: { accessToken: 'test', accessTokenExpiresAt: '2099-01-01', requiresPrivacyConsent: false, user: { id: 'a', displayName: 'a' } } };
    return { status: 200, data: { status: 'Responded', errors: [], transaction: null, assistantMessage: 'OK' } };
  }, async () => {});
  await client.login('a@example.test', 'password');
  await expect(guidance(client, 'dashboard')).rejects.toThrow();
  expect(client.getOffline()).toBe(false);
  expect((await client.sendAssistant({ text: 'Lunch 100', inputMode: 'Voice' })).status).toBe('Responded');
});
