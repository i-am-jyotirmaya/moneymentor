import { dayLabel, messageTime, nextMidnight, startsDay } from '../src/workspace/chat-dates';
import { deleteUserHistory, loadHistory, saveMessages, syncHistory, timestamp } from '../src/workspace/chat-history';
import { financeContextFor, userMessage } from '../src/workspace/assistant-data';
import { openDatabaseAsync } from 'expo-sqlite';
import type { FinanceClient } from '../src/api/client';

jest.mock('expo-crypto', () => ({
  randomUUID: jest.requireActual('node:crypto').randomUUID,
  getRandomBytesAsync: async () => new Uint8Array(32),
}));

// Run the production schema, statements and ordering against a real in-memory SQLite engine.
// Device builds additionally require the native cipher, which this test driver reports separately.
jest.mock('expo-sqlite', () => ({
  openDatabaseAsync: jest.fn(async () => {
    const { DatabaseSync } = jest.requireActual('node:sqlite');
    const db = new DatabaseSync(':memory:');
    return {
      getFirstAsync: async () => ({ cipher_version: 'test' }),
      execAsync: async (sql: string) => db.exec(sql),
      runAsync: async (sql: string, ...args: unknown[]) => db.prepare(sql).run(...args),
      getAllAsync: async (sql: string, ...args: unknown[]) => db.prepare(sql).all(...args),
      withTransactionAsync: async (work: () => Promise<void>) => {
        db.exec('BEGIN');
        try { await work(); db.exec('COMMIT'); } catch (error) { db.exec('ROLLBACK'); throw error; }
      },
    };
  }),
}));

const scope = { userId: 'one', householdId: 'personal' };
test('a build without the encrypted driver cannot create a plaintext history', async () => {
  const execAsync = jest.fn();
  jest.mocked(openDatabaseAsync).mockResolvedValueOnce({
    execAsync, getFirstAsync: async () => null, closeAsync: jest.fn(),
  } as unknown as Awaited<ReturnType<typeof openDatabaseAsync>>);
  await expect(loadHistory(scope)).rejects.toThrow('Encrypted chat storage unavailable');
  expect(execAsync).toHaveBeenCalledTimes(1);
});

test('a restored chat retains its timestamps and scoped follow-up, without replaying requests', async () => {
  const question = timestamp(userMessage('Where did I spend most?'));
  const reply = timestamp({ role: 'assistant', text: 'Travel', contextHouseholdId: scope.householdId,
    financeAnswer: { kind: 'TopSpendingCategory', question: question.text, answer: 'Travel', month: '2026-12',
      periodStart: '2026-12-01', periodEnd: '2026-12-31', currencyCode: 'INR', amount: 8500,
      categoryName: 'Travel', categories: [], contextId: 'opaque' } });
  await saveMessages(scope, [question, reply]);
  const { messages } = await loadHistory(scope);
  expect(messages).toEqual([question, reply]);
  expect(financeContextFor(messages, scope.householdId)).toEqual('opaque');
  expect((await loadHistory({ ...scope, householdId: 'family' })).messages).toEqual([]);
  expect((await loadHistory({ ...scope, userId: 'two' })).messages).toEqual([]);
});

test('paging and edits keep stable order for identical times, even across concurrent saves', async () => {
  const family = { ...scope, householdId: 'shared' };
  const batch = Array.from({ length: 83 }, (_, i) => ({ ...timestamp(userMessage(String(i))), sentAt: 1000 }));
  const edited = { ...batch[32], text: 'corrected' };
  await Promise.all([saveMessages(family, batch), saveMessages(family, [edited])]);
  const recent = await loadHistory(family);
  const middle = await loadHistory(family, recent.before);
  const first = await loadHistory(family, middle.before);
  expect(first.before).toBeUndefined();
  batch[32] = edited;
  expect([...first.messages, ...middle.messages, ...recent.messages]).toEqual(batch);
});

test('deleting an account removes only its own history across households', async () => {
  const account = { userId: 'removed', householdId: 'shared' };
  const other = { ...account, userId: 'retained' };
  const home = { ...account, householdId: 'home' };
  const messages = [timestamp(userMessage('example'))];
  for (const target of [account, other, home]) await saveMessages(target, messages);
  await deleteUserHistory(account.userId);
  for (const target of [account, home]) expect((await loadHistory(target)).messages).toEqual([]);
  expect((await loadHistory(other)).messages).toEqual(messages);
});

test('only the first message of a local day gets a divider, including a midnight reply', () => {
  const before = new Date(2026, 11, 31, 23, 59, 59);
  const after = new Date(2027, 0, 1, 0, 0, 1);
  expect(startsDay(+before)).toBe(true);
  expect(startsDay(+before, +before - 60000)).toBe(false);
  expect(startsDay(+after, +before)).toBe(true);
  expect(dayLabel(+before, after)).toBe('Yesterday');
  expect(dayLabel(+after, after)).toBe('Today');
  expect(dayLabel(+new Date(2026, 11, 20), after)).toContain('2026');
  expect(nextMidnight(before)).toBe(1000);
  expect(messageTime(+before)).toContain('59');
});

test('offline backlog retries once, restores older entries in date order and keeps the original context', async () => {
  const home = { userId: 'sync', householdId: 'me' };
  const late = { ...timestamp(userMessage('A late upload')), sentAt: 1000 };
  const local = { ...timestamp(userMessage('Where did I spend most?')), sentAt: 2000 };
  await saveMessages(home, [local]);
  const response = { id: 'answer', role: 'assistant', text: 'Travel', sentAt: 3000, contextId: 'server-reference' };
  const cursor = '2026-12-20T12:10:22.000001Z';
  const request = jest.fn().mockRejectedValueOnce(new Error('network'))
    .mockResolvedValueOnce({ messages: [late, local], cursor, hasMore: true, transactions: [] })
    .mockResolvedValueOnce({ messages: [response], cursor: '2026-12-20T12:10:22.000002Z', hasMore: false, transactions: [] });
  const client = { getSnapshot: () => ({ session: { user: { id: home.userId } } }), request } as unknown as FinanceClient;
  await expect(syncHistory(client, home)).rejects.toThrow('network');
  await syncHistory(client, home);
  expect(request.mock.calls[0]).toEqual(request.mock.calls[1]);
  expect(request.mock.calls[2]).toEqual(['/api/assistant/history/sync', 'POST',
    { householdId: 'me', after: cursor, messages: [] }]);
  const { messages } = await loadHistory(home);
  expect(messages.map(m => m.id)).toEqual([late.id, local.id, 'answer']);
  expect(financeContextFor(messages, 'me')).toBe('server-reference');
  expect(financeContextFor(messages, 'other')).toBeUndefined();
  await syncHistory(client, { ...home, userId: 'other' });
  expect(request).toHaveBeenCalledTimes(3);
});

test('an edit made in flight stays queued and a new installation restores without resubmitting commands', async () => {
  const home = { userId: 'edit', householdId: 'me' };
  const local = timestamp({ role: 'assistant', text: 'Dinner' });
  await saveMessages(home, [local]);
  const request = jest.fn().mockImplementationOnce(async () => {
    await saveMessages(home, [{ ...local, undone: true }]);
    return { messages: [local], cursor: '2026-12-20T12:10:22Z', hasMore: false, transactions: [] };
  }).mockResolvedValueOnce({ messages: [{ ...local, undone: true }], cursor: '2026-12-20T12:10:23Z', hasMore: false, transactions: [] });
  const client = { getSnapshot: () => ({ session: { user: { id: home.userId } } }), request } as unknown as FinanceClient;
  await syncHistory(client, home);
  expect((await loadHistory(home)).messages[0].undone).toBe(true);
  await syncHistory(client, home);
  expect(request.mock.calls[1][2].messages[0].undone).toBe(true);
  await deleteUserHistory(home.userId);
  request.mockResolvedValueOnce({ messages: [local], cursor: '2026-12-20T12:10:23Z', hasMore: false, transactions: [] });
  await syncHistory(client, home);
  expect(request.mock.calls[2][2]).toEqual({ householdId: 'me', after: null, messages: [] });
  expect((await loadHistory(home)).messages).toEqual([local]);
});
