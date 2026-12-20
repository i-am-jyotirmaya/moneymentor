import { useRouter } from 'expo-router';
import { useEffect } from 'react';
import { AppState, Platform } from 'react-native';
import type { NotificationResponse } from 'expo-notifications';
import { useSession } from '../auth/session';
import { useToast } from '../ui/Toast';
import { deviceInfo, registerDevice } from './device';
import { guidance, notificationAction } from './models';

// Mounted inside the unlocked, consented workspace. No notification supplies a route or a transaction.
export function ReminderListener() {
  const { client, session } = useSession();
  const router = useRouter();
  const toast = useToast();
  const profile = session?.user.id;
  useEffect(() => {
    if (Platform.OS === 'web' || !profile || !process.env.EXPO_PUBLIC_EAS_PROJECT_ID) return;
    let alive = true;
    let enrolled = false;
    const valid = () => alive && client.getSnapshot().session?.user.id === profile;
    const cleanups: (() => void)[] = [];
    async function sync() {
      const device = await deviceInfo();
      if (!valid()) return;
      const view = await guidance(client, 'settings', { device });
      enrolled = view.reminder.available && view.reminder.options.mode !== 'Off';
      if (!valid() || !enrolled) return;
      const registration = view.reminder.selected ? await registerDevice(false) : undefined;
      if (valid()) await guidance(client, 'active', { device: registration });
    }
    async function listen() {
      const notifications = await import('expo-notifications');
      if (!valid()) return;
      const seen = new Set<string>();
      async function respond(response: NotificationResponse) {
        const invitationId = response.notification.request.content.data?.invitationId;
        const action = response.actionIdentifier === notifications.DEFAULT_ACTION_IDENTIFIER ? 'log' : notificationAction(response.actionIdentifier);
        if (!action || typeof invitationId !== 'string' || seen.has(invitationId)) return;
        seen.add(invitationId);
        notifications.clearLastNotificationResponse();
        const device = await deviceInfo();
        if (!valid()) return;
        const result = await guidance(client, action, { device, invitationId });
        if (!valid()) return;
        if (action === 'log') router.navigate({ pathname: '/(tabs)/assistant', params: { compose: 'log', at: String(Date.now()), invitationId } });
        else if (result.message) toast.show({ message: result.message });
      }
      const handler = (response: NotificationResponse) => { void respond(response).catch(() => undefined); };
      const listener = notifications.addNotificationResponseReceivedListener(handler);
      const tokens = notifications.addPushTokenListener(() => { void sync().catch(() => undefined); });
      cleanups.push(() => listener.remove(), () => tokens.remove());
      const initial = notifications.getLastNotificationResponse();
      if (initial) handler(initial);
    }
    void listen().catch(() => undefined);
    void sync().catch(() => undefined);
    const resume = AppState.addEventListener('change', status => {
      if (status === 'active') void sync().catch(() => undefined);
    });
    const activity = setInterval(() => {
      if (valid() && AppState.currentState === 'active' && enrolled) void guidance(client, 'active').catch(() => undefined);
    }, 240000);
    return () => { alive = false; clearInterval(activity); resume.remove(); cleanups.forEach(fn => fn()); };
  }, [client, profile, router, toast]);
  return null;
}
