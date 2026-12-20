import { useCallback, useEffect, useRef, useState } from 'react';
import { AppState } from 'react-native';
import { useFocusEffect } from 'expo-router';
import { useSession } from '../auth/session';
import { useOffline } from './connection';
import { initialAssistantMessages, type AssistantMessage } from './assistant-data';
import { loadHistory, saveMessages, syncHistory, timestamp, type ChatMessage, type ChatScope } from './chat-history';

// The parent keys this screen by authenticated user and authorized household.
export function useChatHistory(scope: ChatScope) {
  const { userId, householdId } = scope;
  const { client } = useSession();
  const offline = useOffline();
  const [syncError, setSyncError] = useState(false);
  const limit = useRef(40);
  const revision = useRef(0);
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  const [ready, setReady] = useState(false);
  const [storageError, setStorageError] = useState(false);
  const cursor = useRef<number | undefined>(undefined);
  const loading = useRef(false);
  const mounted = useRef(false);

  useEffect(() => {
    let active = true;
    mounted.current = true;
    void loadHistory({ userId, householdId }).then(page => {
      if (!active) return;
      cursor.current = page.before;
      setMessages(page.messages);
    }).catch(() => { if (active) setStorageError(true); })
      .finally(() => { if (active) setReady(true); });
    return () => { active = false; mounted.current = false; };
  }, [userId, householdId]);

  const refresh = useCallback(async () => {
    if (client.getOffline() || client.getSnapshot().session?.user.id !== userId) return;
    try {
      const changed = await syncHistory(client, { userId, householdId });
      if (!mounted.current) return;
      setSyncError(false);
      if (!changed) return;
      const version = revision.current;
      const page = await loadHistory({ userId, householdId }, undefined, limit.current);
      if (!mounted.current || version !== revision.current) return;
      cursor.current = page.before;
      setMessages(page.messages);
    } catch {
      if (mounted.current) setSyncError(true);
    }
  }, [client, userId, householdId]);

  useFocusEffect(useCallback(() => {
    if (!ready || offline) return;
    void refresh();
    const subscription = AppState.addEventListener('change', state => { if (state === 'active') void refresh(); });
    const timer = setInterval(() => { if (AppState.currentState === 'active') void refresh(); }, 60000);
    return () => { subscription.remove(); clearInterval(timer); };
  }, [ready, offline, refresh]));

  async function loadOlder() {
    if (loading.current || cursor.current === undefined) return;
    loading.current = true;
    try {
      const page = await loadHistory(scope, cursor.current);
      cursor.current = page.before;
      limit.current += page.messages.length;
      revision.current++;
      if (mounted.current) setMessages(current => [...page.messages, ...current]);
    } catch {
      if (mounted.current) setStorageError(true);
    } finally { loading.current = false; }
  }

  function persist(batch: ChatMessage[]) {
    revision.current++;
    void saveMessages(scope, batch).then(refresh).catch(() => { if (mounted.current) setStorageError(true); });
  }

  function append(batch: AssistantMessage[]) {
    const incoming = batch.map(timestamp);
    if (incoming[0]?.role === 'user' && !messages.length) {
      const sentAt = incoming[0].sentAt;
      incoming.unshift(...initialAssistantMessages().map(message => ({ ...timestamp(message), sentAt })));
    }
    if (mounted.current) setMessages(current => [...current, ...incoming]);
    persist(incoming);
  }

  function update(message: ChatMessage) {
    if (mounted.current) setMessages(current => current.map(m => m.id === message.id ? message : m));
    persist([message]);
  }

  return { messages, ready, storageError, syncError, refresh, append, update, loadOlder };
}
