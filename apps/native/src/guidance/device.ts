import * as SecureStore from 'expo-secure-store';
import * as Crypto from 'expo-crypto';
import { Platform } from 'react-native';
import type { FinanceClient } from '../api/client';
import { guidance } from './models';

const key = 'spndrr.reminders.installation.v1';
let installation: Promise<string> | undefined;

async function readInstallation() {
  const existing = await SecureStore.getItemAsync(key);
  if (existing) return existing;
  const id = Crypto.randomUUID();
  await SecureStore.setItemAsync(key, id);
  return id;
}
export async function deviceInfo() {
  if (Platform.OS === 'web') return undefined;
  installation ??= readInstallation().catch(error => { installation = undefined; throw error; });
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  return { installation: await installation, platform: Platform.OS, zone: zone === 'UTC' ? 'Etc/UTC' : zone };
}

export async function registerDevice(ask: boolean) {
  const device = await deviceInfo();
  const projectId = process.env.EXPO_PUBLIC_EAS_PROJECT_ID;
  if (!projectId || !device) throw new Error('Push is unavailable in this build.');
  const notifications = await import('expo-notifications');
  if (Platform.OS === 'android' && ask) await notifications.setNotificationChannelAsync('reminders', {
    name: 'Expense reminders', importance: notifications.AndroidImportance.DEFAULT,
  });
  let permission = await notifications.getPermissionsAsync();
  if (!permission.granted && ask) permission = await notifications.requestPermissionsAsync();
  if (!permission.granted) {
    if (!ask) return { ...device, token: null };
    throw new Error('Notifications are off. You can enable them in device settings.');
  }
  await notifications.setNotificationCategoryAsync('spndrr_log', [
    ['log', 'Log now'], ['later', 'Later'], ['nothing', 'Nothing to log'], ['bad', 'Bad time'],
  ].map(([identifier, buttonTitle]) => ({ identifier, buttonTitle, options: { opensAppToForeground: true, isAuthenticationRequired: true } })));
  const token = (await notifications.getExpoPushTokenAsync({ projectId })).data;
  return { ...device, token };
}

export async function unregister(client: FinanceClient) {
  if (Platform.OS === 'web' || !await SecureStore.getItemAsync(key)) return;
  await guidance(client, 'unregister', { device: await deviceInfo() });
}
