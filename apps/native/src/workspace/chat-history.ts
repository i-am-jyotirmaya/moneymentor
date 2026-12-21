import * as Crypto from 'expo-crypto';
import * as SecureStore from 'expo-secure-store';
import { openDatabaseAsync, type SQLiteDatabase } from 'expo-sqlite';
import type { AssistantMessage } from './assistant-data';
import { isTransaction, type FinanceClient } from '../api/client';
import type { Transaction } from '../api/models';

export type ChatScope = { userId: string; householdId: string };
export type ChatMessage = AssistantMessage & { id: string; sentAt: number };
type Row = { seq: number; payload: string };
const pageSize = 40;
const keyName = 'spndrr.chat.v1';
let connection: SQLiteDatabase | undefined;
let pending = Promise.resolve();

export function timestamp(message: AssistantMessage): ChatMessage {
  return { ...message, id: Crypto.randomUUID(), sentAt: Date.now() };
}

async function openHistory() {
  let key = await SecureStore.getItemAsync(keyName);
  if (!key) {
    const bytes = await Crypto.getRandomBytesAsync(32);
    key = Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
    await SecureStore.setItemAsync(keyName, key, { keychainAccessible: SecureStore.WHEN_UNLOCKED_THIS_DEVICE_ONLY });
  }
  if (!/^[0-9a-f]{64}$/.test(key)) throw new Error('Invalid chat storage key');
  const db = await openDatabaseAsync('chat-v1.db', { useNewConnection: true });
  try {
    // SQLite silently ignores unknown pragmas. Fail closed on a build without SQLCipher.
    await db.execAsync(`PRAGMA key = "x'${key}'"`);
    const cipher = await db.getFirstAsync<{ cipher_version: string }>('PRAGMA cipher_version');
    if (!cipher?.cipher_version) throw new Error('Encrypted chat storage unavailable');
    await db.execAsync(`CREATE TABLE IF NOT EXISTS messages (
      seq INTEGER PRIMARY KEY, userId TEXT NOT NULL, householdId TEXT NOT NULL,
      id TEXT NOT NULL, payload TEXT NOT NULL, UNIQUE(userId, householdId, id)
    );
    CREATE INDEX IF NOT EXISTS by_chat ON messages(userId, householdId, seq);`);
    await db.withTransactionAsync(async () => {
      const columns = await db.getAllAsync<{ name: string }>('PRAGMA table_info(messages)');
      if (!columns.some(c => c.name === 'dirty')) {
        // Existing device-only messages enter the outbox once, retaining their IDs.
        await db.execAsync('ALTER TABLE messages ADD COLUMN dirty INTEGER NOT NULL DEFAULT 1');
        const legacy = await db.getAllAsync<Row>('SELECT seq, payload FROM messages WHERE length(id) <> 36');
        for (const row of legacy) {
          const id = Crypto.randomUUID();
          await db.runAsync('UPDATE messages SET id = ?, payload = ? WHERE seq = ?',
            id, JSON.stringify({ ...JSON.parse(row.payload), id }), row.seq);
        }
      }
      await db.execAsync(`CREATE TABLE IF NOT EXISTS chat_cursor (
        userId TEXT NOT NULL, householdId TEXT NOT NULL, stamp TEXT, PRIMARY KEY(userId, householdId));
        CREATE INDEX IF NOT EXISTS by_sent ON messages(userId, householdId, json_extract(payload, '$.sentAt'), seq);
        CREATE INDEX IF NOT EXISTS by_outbox ON messages(userId, householdId, dirty, seq);`);
    });
    return db;
  } catch (error) {
    await db.closeAsync();
    throw error;
  }
}

// Order reads, writes and deletion across screen remounts. A failed write must not poison the queue.
function run<T>(work: (db: SQLiteDatabase) => Promise<T>) {
  const task = pending.then(async () => work(connection ??= await openHistory()));
  pending = task.then(() => undefined, () => undefined);
  return task;
}

export function loadHistory(scope: ChatScope, before?: number, limit = pageSize) {
  return run(async db => {
    const rows = await db.getAllAsync<Row>(
      `SELECT seq, payload FROM messages WHERE userId = ? AND householdId = ?
       AND (? IS NULL OR (json_extract(payload, '$.sentAt'), seq) <
         (SELECT json_extract(payload, '$.sentAt'), seq FROM messages WHERE seq = ? AND userId = ? AND householdId = ?))
       ORDER BY json_extract(payload, '$.sentAt') DESC, seq DESC LIMIT ?`,
      scope.userId, scope.householdId, before ?? null, before ?? null, scope.userId, scope.householdId, limit + 1);
    const page = rows.slice(0, limit).reverse();
    return {
      messages: page.map(row => JSON.parse(row.payload) as ChatMessage),
      before: rows.length > limit ? page[0].seq : undefined,
    };
  });
}

export function saveMessages(scope: ChatScope, messages: ChatMessage[]) {
  return run(db => db.withTransactionAsync(async () => {
    for (const message of messages) {
      await db.runAsync(`INSERT INTO messages(userId, householdId, id, payload) VALUES (?, ?, ?, ?)
        ON CONFLICT(userId, householdId, id) DO UPDATE SET payload = excluded.payload, dirty = 1`,
        scope.userId, scope.householdId, message.id, JSON.stringify(message));
    }
  }));
}

export function deleteUserHistory(userId: string) {
  return run(db => db.withTransactionAsync(async () => {
    await db.runAsync('DELETE FROM messages WHERE userId = ?', userId);
    await db.runAsync('DELETE FROM chat_cursor WHERE userId = ?', userId);
  }));
}

type WireMessage = {
  id: string; role: 'assistant' | 'user'; text: string; sentAt: number;
  contextId?: string | null; transactionId?: string | null; undone?: boolean; transactionUpdatedAt?: string | null;
};
type SyncPage = { messages: WireMessage[]; transactions: Transaction[]; cursor: string | null; hasMore: boolean };

function toWire(message: ChatMessage): WireMessage {
  const { id, role, text, sentAt, transaction, undone } = message;
  return { id, role, text, sentAt, undone, transactionId: transaction?.id,
    transactionUpdatedAt: transaction?.updatedAt, contextId: message.financeAnswer?.contextId ?? message.syncedContextId };
}

// Sync is a separate, non-executing API. Keep the server cursor opaque (microsecond precision).
async function exchange(client: FinanceClient, scope: ChatScope) {
  const { userId, householdId } = scope;
  const current = () => client.getSnapshot().session?.user.id === userId;
  let changed = false;
  while (current()) {
    const { after, pendingRows } = await run(async db => {
      const [state] = await db.getAllAsync<{ stamp: string }>(
        'SELECT stamp FROM chat_cursor WHERE userId = ? AND householdId = ?', userId, householdId);
      const pendingRows = await db.getAllAsync<Row>(
        'SELECT seq, payload FROM messages WHERE userId = ? AND householdId = ? AND dirty = 1 ORDER BY seq LIMIT ?',
        userId, householdId, pageSize);
      return { after: state?.stamp ?? null, pendingRows };
    });
    if (!current()) break;
    const result = await client.request<SyncPage>('/api/assistant/history/sync', 'POST',
      { householdId, after, messages: pendingRows.map(row => toWire(JSON.parse(row.payload))) });
    if (!current()) break;
    if (!result || !Array.isArray(result.messages) || result.messages.length > pageSize
      || typeof result.hasMore !== 'boolean' || (result.cursor !== null && !Number.isFinite(Date.parse(result.cursor)))
      || ((result.messages.length || result.hasMore) && (!result.cursor || result.cursor === after))
      || !result.messages.every(m => m && typeof m.id === 'string' && ['user', 'assistant'].includes(m.role)
        && typeof m.text === 'string' && Number.isSafeInteger(m.sentAt) && (m.contextId == null || typeof m.contextId === 'string'))
      || !Array.isArray(result.transactions) || !result.transactions.every(t => isTransaction(t) && t.householdId === householdId)) {
      throw new Error('Invalid chat history response');
    }
    if (!result.messages.length && !pendingRows.length) break;
    const cards = new Map(result.transactions.map(t => [t.id, t]));
    await run(db => db.withTransactionAsync(async () => {
      if (!current()) return;
      // An edit while this request was in flight must stay queued.
      for (const row of pendingRows) {
        await db.runAsync('UPDATE messages SET dirty = 0 WHERE userId = ? AND householdId = ? AND seq = ? AND payload = ?',
          userId, householdId, row.seq, row.payload);
      }
      for (const m of result.messages) {
        const [old] = await db.getAllAsync<Row & { dirty: number }>(
          'SELECT payload, dirty FROM messages WHERE userId = ? AND householdId = ? AND id = ?', userId, householdId, m.id);
        if (old?.dirty) continue;
        const local: ChatMessage | undefined = old && JSON.parse(old.payload);
        const transaction = m.transactionId ? cards.get(m.transactionId) : undefined;
        const message: ChatMessage = {
          id: m.id, role: m.role, text: m.text, sentAt: m.sentAt,
          ...(m.contextId ? { syncedContextId: m.contextId, contextHouseholdId: householdId } : {}),
          ...(local?.financeAnswer ? { financeAnswer: local.financeAnswer, contextHouseholdId: householdId } : {}),
          ...(transaction ? { transaction, addedToTransactions: true } : {}),
          ...(m.undone ? { undone: true, transaction: local?.transaction } : {}),
        };
        await db.runAsync(`INSERT INTO messages(userId, householdId, id, payload, dirty) VALUES (?, ?, ?, ?, 0)
          ON CONFLICT(userId, householdId, id) DO UPDATE SET payload = excluded.payload`,
          userId, householdId, message.id, JSON.stringify(message));
      }
      await db.runAsync('INSERT OR REPLACE INTO chat_cursor(userId, householdId, stamp) VALUES (?, ?, ?)',
        userId, householdId, result.cursor);
    }));
    changed ||= result.messages.length > 0;
    if (!result.hasMore && pendingRows.length < pageSize) break;
  }
  return changed;
}

// Serialize exchanges for the same chat without blocking local writes or another user's sync.
const flights = new Map<string, Promise<boolean>>();
export function syncHistory(client: FinanceClient, scope: ChatScope) {
  const key = scope.userId + ':' + scope.householdId;
  const previous = flights.get(key) ?? Promise.resolve(false);
  const task = previous.catch(() => false).then(() => exchange(client, scope));
  flights.set(key, task);
  const done = () => { if (flights.get(key) === task) flights.delete(key); };
  void task.then(done, done);
  return task;
}
