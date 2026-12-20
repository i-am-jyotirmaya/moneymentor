import { useFocusEffect } from 'expo-router';
import { useCallback, useState } from 'react';
import { Alert, Switch, Text, View } from 'react-native';
import { useSession } from '../auth/session';
import { Field } from '../ui/AuthForm';
import { useToast } from '../ui/Toast';
import { useLegacy } from '../workspace/legacy-styles';
import { Action, Panel } from '../workspace/ui';
import { Choice } from '../workspace/choice';
import { deviceInfo, registerDevice } from './device';
import { guidance, parseTime, reminderReason, timeLabel, type Guidance, type Insights, type Reminder } from './models';

const days = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
const allDays = days.map((_, i) => i);
function Toggle({ label, value, change }: { label: string; value: boolean; change: (next: boolean) => void }) {
  const { styles } = useLegacy();
  return <View style={{ flexDirection: 'row', gap: 12, alignItems: 'center' }}>
    <Text style={[styles.text, { flex: 1 }]}>{label}</Text>
    <Switch accessibilityLabel={label} value={value} onValueChange={change} />
  </View>;
}

export function GuidanceSettings() {
  const { client } = useSession();
  const [data, setData] = useState<Guidance>();
  useFocusEffect(useCallback(() => {
    let alive = true;
    void deviceInfo().then(device => guidance(client, 'settings', { device }))
      .then(result => { if (alive) setData(result); }).catch(() => undefined);
    return () => { alive = false; };
  }, [client]));
  if (!data) return null;
  return <Preferences key={data.revision + ':' + data.reminder.revision} data={data} update={setData} />;
}

function Preferences({ data, update }: { data: Guidance; update: (value: Guidance) => void }) {
  const { client } = useSession();
  const toast = useToast();
  const { styles, ws } = useLegacy();
  const r = data.reminder;
  const [form, setForm] = useState<Reminder>(r.options);
  const [time, setTime] = useState(timeLabel(form.minute));
  const [start, setStart] = useState(timeLabel(form.quietStart));
  const [end, setEnd] = useState(timeLabel(form.quietEnd));
  const [insights, setInsights] = useState(data.insights);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  async function save(action: string, off = false) {
    if (busy) return;
    setBusy(true); setError('');
    try {
      const isInsight = action.toLowerCase().includes('insight');
      let reminder: Reminder | undefined;
      if (action === 'reminders') {
        reminder = off || form.mode === 'Off' ? { ...r.options, mode: 'Off' }
          : { ...form, days: form.days ?? allDays, minute: !time && form.mode === 'Adaptive' ? null : parseTime(time),
            quietStart: parseTime(start), quietEnd: parseTime(end) };
        if (reminder.mode !== 'Off' && (!reminder.days?.length || reminder.quietStart === reminder.quietEnd))
          throw new Error('Select at least one day and a quiet period.');
      }
      const register = (reminder && reminder.mode !== 'Off') || action === 'resumeReminder';
      const device = register ? await registerDevice(true) : await deviceInfo();
      update(await guidance(client, action, { device, reminder, revision: isInsight ? data.revision : r.revision,
        questionId: action === 'stop' ? data.followingId : undefined,
        insights: isInsight ? { ...insights, enabled: off ? false : insights.enabled } : undefined }));
      toast.show({ message: 'Preferences saved.' });
    } catch (e) { setError(e instanceof Error ? e.message : 'Could not save preferences.'); }
    finally { setBusy(false); }
  }
  const action = (title: string, command: string, filled = false) =>
    <Action title={title} filled={filled} write disabled={busy} onPress={() => void save(command)} />;
  const selectedDays = form.days ?? allDays;
  const [loadedAt] = useState(Date.now);
  const paused = r.pausedUntil && Date.parse(r.pausedUntil) > loadedAt;
  const toggle = (key: 'learn' | 'weekly' | 'goals' | 'judgments' | 'paused', label: string) =>
    <Toggle label={label} value={insights[key]} change={v => setInsights({ ...insights, [key]: v })} />;
  return <>
    {r.available || r.options.mode !== 'Off' ? <Panel title="Expense reminders">
      <Text style={styles.text}>One private check-in on your selected device. Off stops reminders and clears learning. Recent send counts expire in seven days.</Text>
      {r.device && <Text style={ws.small}>{r.selected ? 'This device' : 'Another device'} · {r.device} · {r.zone}</Text>}
      {r.blocked ? <Text style={styles.text}>{r.blocked}</Text> : paused ? <Text style={styles.text}>Paused until {new Date(r.pausedUntil!).toLocaleDateString()}</Text>
        : r.next ? <Text style={styles.text}>Next check-in · {new Date(r.next.at).toLocaleString('en-IN', { timeZone: r.zone ?? undefined })}{'\n'}{reminderReason(r.next)}</Text>
        : r.options.mode !== 'Off' ? <Text style={styles.text}>No check-in planned yet.</Text> : null}
      {r.available && <Choice label="Reminder mode" value={form.mode} options={['Off', 'Fixed', 'Adaptive'].map(value => ({ value, label: value }))}
        onChange={v => {
          if (v === 'Off' && r.options.mode !== 'Off') { void save('reminders', true); return; }
          if (v === form.mode) return;
          setForm({ ...form, mode: v as Reminder['mode'], weeklyLimit: v === 'Fixed' ? 7 : 4 });
          setTime('');
        }} />}
      {form.mode !== 'Off' && r.available && <>
        <Text style={styles.text}>{form.mode === 'Adaptive' ? 'Learn from future logging sessions, purchase times you confirm and reminder responses for up to 56 days. Leave the fallback blank to wait for a routine.' : 'Check in at your chosen time without learning routines.'}</Text>
        <Field label={form.mode === 'Fixed' ? 'Check-in time' : 'Optional fallback time'} value={time} placeholder="20:00" maxLength={5} onChangeText={setTime} />
        <Text style={ws.small}>ALLOWED DAYS</Text>
        <View style={{ flexDirection: 'row', flexWrap: 'wrap', gap: 6 }}>{days.map((d, i) => <Action key={d} label={d} title={d.slice(0, 3)}
          selected={selectedDays.includes(i)} onPress={() => setForm({ ...form, days: selectedDays.includes(i) ? selectedDays.filter(x => x !== i) : [...selectedDays, i] })} />)}</View>
        <Field label="Quiet from" value={start} maxLength={5} onChangeText={setStart} />
        <Field label="Quiet until" value={end} maxLength={5} onChangeText={setEnd} />
        <Choice label="Weekly limit" value={String(form.weeklyLimit)} options={Array.from({ length: form.mode === 'Fixed' ? 7 : 4 }, (_, i) => ({ label: 'Up to ' + (i + 1) + ' per week', value: String(i + 1) }))}
          onChange={value => setForm({ ...form, weeklyLimit: Number(value) })} />
        {action('Save on this device', 'reminders', true)}
      </>}
      {r.options.mode !== 'Off' && <>
        {r.available && (paused || r.blocked ? r.selected && action('Resume on this device', 'resumeReminder') : action('Pause for a week', 'pauseReminder'))}
        {r.options.mode === 'Adaptive' && action('Reset reminder learning', 'resetReminder')}
        <Action title="Turn off reminders" disabled={busy} write onPress={() => void save('reminders', true)} />
      </>}
    </Panel> : null}
    {data.available || data.insights.enabled ? <Panel title="For you">
      <Text style={styles.text}>Follow a category for two weeks and review personal insights on your dashboard. No notifications.</Text>
      {data.available && <>
        {!data.insights.enabled && <Toggle label="Enable For you" value={insights.enabled} change={enabled => setInsights({ ...insights, enabled })} />}
        {insights.enabled && <>
          <Choice label="Coaching style" value={insights.style} options={[{ value: 'numbers', label: 'Just numbers' }, { value: 'tips', label: 'Practical tips' }, { value: 'quotes', label: 'Tips with quotes' }]}
            onChange={v => setInsights({ ...insights, style: v as Insights['style'] })} />
          {toggle('weekly', 'Weekly review')}
          {insights.weekly && <Choice label="Review day" value={String(insights.reviewDay)} options={days.map((label, i) => ({ label, value: String(i) }))}
            onChange={v => setInsights({ ...insights, reviewDay: Number(v) })} />}
          {toggle('goals', 'Goal milestones')}{toggle('judgments', 'Judgments')}
          {toggle('learn', 'Learn from my feedback')}{toggle('paused', 'Pause suggestions and learning')}
          <Text style={ws.small}>Following remains available while paused. Feedback history expires after 90 days.</Text>
          {action('Save For you', 'insights', true)}
          {data.insights.enabled && action('Reset feedback learning', 'resetInsights')}
        </>}
      </>}
      {data.followingId && action('Stop following my category', 'stop')}
      {data.insights.enabled && <Action title="Turn off For you"  write disabled={busy} onPress={() => Alert.alert('Turn off For you?', 'This removes your followed question, preferences and feedback. Goals and reminders stay unchanged.', [
        { text: 'Cancel' }, { text: 'Turn off', style: 'destructive', onPress: () => void save('insights', true) },
      ])} />}
    </Panel> : null}
    {!!error && <Text accessibilityRole="alert" style={styles.error}>{error}</Text>}
  </>;
}
