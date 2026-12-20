import { useRouter } from 'expo-router';
import * as SecureStore from 'expo-secure-store';
import { useEffect, useState } from 'react';
import { Text, View } from 'react-native';
import { useSession } from '../auth/session';
import { Field } from '../ui/AuthForm';
import { useLegacy } from '../workspace/legacy-styles';
import { Action } from '../workspace/ui';
import { deviceInfo } from './device';
import { guidance, parseTime } from './models';

export function AfterLog({ id, date }: { id: string; date: string }) {
  const { client, session } = useSession();
  const { styles, ws } = useLegacy();
  const router = useRouter();
  const [offer, setOffer] = useState<'off' | 'adaptive' | null>(null);
  const [time, setTime] = useState('');
  const [earlier, setEarlier] = useState(false);
  const [error, setError] = useState('');
  const key = 'spndrr.reminders.offer.' + session?.user.id;
  useEffect(() => {
    let alive = true;
    if (!process.env.EXPO_PUBLIC_EAS_PROJECT_ID) return;
    void deviceInfo().then(device => guidance(client, 'settings', { device })).then(async ({ reminder: r }) => {
      if (!r.available || r.blocked || (r.pausedUntil && Date.parse(r.pausedUntil) > Date.now())) return;
      if (r.options.mode === 'Adaptive' && r.selected && alive) setOffer('adaptive');
      if (r.options.mode === 'Off' && !await SecureStore.getItemAsync(key) && alive) setOffer('off');
    }).catch(() => undefined);
    return () => { alive = false; };
  }, [client, key]);
  async function confirm(action: string) {
    try {
      await guidance(client, action, { device: await deviceInfo(), transactionId: id, minute: action === 'earlier' ? parseTime(time) : null });
      setOffer(null);
    } catch (e) { setError(e instanceof Error ? e.message : 'Could not confirm that time.'); }
  }
  if (!offer) return null;
  if (offer === 'off') return <View>
    <Text style={ws.small}>Want a private reminder to log? Choose a fixed time or let Spndrr learn your routine.</Text>
    <View style={ws.row}><Action title="Set up" onPress={() => router.navigate('/(tabs)/settings')} />
      <Action title="No thanks" onPress={() => { setOffer(null); void SecureStore.setItemAsync(key, 'dismissed').catch(() => undefined); }} /></View>
  </View>;
  return <View>
    <Text style={ws.small}>When did you buy it? Optional, for reminder timing.</Text>
    {earlier && <Field label={'Time on ' + date} placeholder="13:05" value={time} maxLength={5} onChangeText={setTime} />}
    <View style={ws.row}>
      {!earlier && <Action title="Just now" onPress={() => void confirm('now')} />}
      <Action title={earlier ? 'Confirm time' : 'Earlier'} onPress={() => earlier ? void confirm('earlier') : setEarlier(true)} />
      <Action title="Skip" onPress={() => setOffer(null)} />
    </View>
    {!!error && <Text style={styles.error}>{error}</Text>}
  </View>;
}
