import { useFocusEffect, useRouter } from 'expo-router';
import { useCallback, useRef, useState } from 'react';
import { AppState, Text, View } from 'react-native';
import type { CategoryCatalog, Transaction } from '../api/models';
import { isTransaction } from '../api/client';
import { useSession } from '../auth/session';
import { formatMoney } from '../lib/format';
import { Card } from '../ui';
import { useToast } from '../ui/Toast';
import { Choice } from '../workspace/choice';
import { useOffline } from '../workspace/connection';
import { useWorkspace } from '../workspace/context';
import { useLegacy } from '../workspace/legacy-styles';
import { TransactionEditor } from '../workspace/transaction-editor';
import { buildTransactionPatch, categoryRows, toTransactionEditForm, validateTransactionEdit, type TransactionEditForm } from '../workspace/transactions-data';
import { Action } from '../workspace/ui';
import { guidance, type Guidance, type Period } from './models';

export function ForYou() {
  const { householdId, households, settings, dataRevision } = useWorkspace();
  const offline = useOffline();
  const personal = households?.households.find(h => h.id === householdId && h.kind === 'Personal' && h.canWrite);
  if (!personal || !settings || offline) return null;
  return <PersonalCard key={[settings.userProfileId, personal.id, dataRevision].join('/')} home={personal.id} currency={personal.currencyCode} />;
}

function PersonalCard({ home, currency }: { home: string; currency: string }) {
  const { client } = useSession();
  const workspace = useWorkspace();
  const router = useRouter();
  const toast = useToast();
  const { styles, ws } = useLegacy();
  const [data, setData] = useState<Guidance>();
  const [catalog, setCatalog] = useState<CategoryCatalog>();
  const [preview, setPreview] = useState(false);
  const [details, setDetails] = useState(false);
  const [busy, setBusy] = useState(false);
  const [editor, setEditor] = useState<{ tx: Transaction; form: TransactionEditForm }>();
  const [error, setError] = useState('');
  const generation = useRef(0);
  const currentGeneration = useCallback(() => generation.current, []);
  useFocusEffect(useCallback(() => {
    let timeout: ReturnType<typeof setTimeout>;
    function refresh() {
      const current = ++generation.current;
      setData(undefined); setDetails(false); setPreview(false); setEditor(undefined); setCatalog(undefined); setBusy(false);
      clearTimeout(timeout);
      if (AppState.currentState !== 'active') return;
      timeout = setTimeout(() => { if (current === currentGeneration()) generation.current++; }, 5000);
      void guidance(client, 'dashboard', { householdId: home }).then(result => {
        if (currentGeneration() !== current || !result?.available) return;
        clearTimeout(timeout);
        setData(result);
      }).catch(() => undefined);
    }
    refresh();
    const sub = AppState.addEventListener('change', refresh);
    return () => { generation.current++; clearTimeout(timeout); sub.remove(); };
  }, [client, home, currentGeneration]));

  const card = data?.card;
  const comparison = data?.following;
  const question = comparison?.question;
  const money = (n: number) => formatMoney(n, currency);
  async function run(action: string, extra: Record<string, unknown> = {}) {
    if (busy || !data) return;
    const current = currentGeneration();
    setBusy(true);
    try {
      const result = await guidance(client, action, { householdId: home,
        questionId: preview ? undefined : question?.id, cardId: card?.id,
        version: comparison?.version ?? card?.version, ...extra });
      if (currentGeneration() !== current) return;
      if (action === 'insights') {
        setData({ ...data, insights: result.insights, revision: result.revision, card: card ? { ...card, quote: null } : null });
        return;
      }
      setData(result);
      setPreview(action === 'preview');
      setDetails(action === 'preview' || action === 'missing' || action === 'verify');
      if (action === 'useful' || action === 'negative') toast.show({ message: 'Thanks for the feedback.' });
      if (action === 'verify' && result.card) {
        if (card?.topic === 'goals') router.navigate('/(tabs)/planning');
        if (card?.topic === 'judgments') router.navigate('/(tabs)/reports');
      }
      if (action === 'missing') router.navigate('/(tabs)/transactions');
    } catch {
      if (current === currentGeneration()) {
        setData(undefined);
        toast.show({ message: 'Check your connection and reopen the dashboard to refresh.' });
      }
    } finally { if (current === currentGeneration()) setBusy(false); }
  }
  async function edit(entry: Period['entries'][number]) {
    const current = currentGeneration();
    try {
      const [tx, categories] = await Promise.all([client.request<Transaction>('/api/transactions/' + entry.id), client.categories(home)]);
      if (current !== currentGeneration()) return;
      if (!isTransaction(tx) || tx.householdId !== home || tx.userProfileId !== workspace.settings?.userProfileId
        || tx.updatedAt !== entry.updatedAt || !categories.canWrite) throw new Error();
      setCatalog(categories); setError(''); setEditor({ tx, form: toTransactionEditForm(tx) });
    } catch { if (currentGeneration() === current) workspace.retry(); }
  }
  async function correct() {
    if (!editor || busy) return;
    const invalid = validateTransactionEdit(editor.form);
    if (invalid) { setError(invalid); return; }
    setBusy(true);
    try {
      await client.updateTransaction(editor.tx.id, buildTransactionPatch(editor.tx, editor.form));
      setEditor(undefined); workspace.retry();
    } catch (e) { setError(e instanceof Error ? e.message : 'Could not save the correction.'); }
    finally { setBusy(false); }
  }
  async function choose() {
    const current = currentGeneration();
    try {
      const categories = await client.categories(home);
      if (current === currentGeneration() && categories.canWrite) setCatalog(categories);
    } catch { toast.show({ message: 'Could not load categories.' }); }
  }
  if (!data?.available) return null;
  if (!data.insights.enabled) return <Action title="Set up For you" onPress={() => router.navigate('/(tabs)/settings')} />;
  const button = (title: string, action: string, filled = false, fields?: Record<string, unknown>) =>
    <Action title={title} disabled={busy} filled={filled} onPress={() => void run(action, fields)} />;
  const period = (p: Period) => <View style={ws.item} key={p.from}>
    <Text style={styles.label}>{p.from} – {p.through}</Text>
    <Text style={styles.text}>{money(p.net)} net · {p.count} purchases on {p.days} days</Text>
    {p.average !== null && (comparison?.supported || (!comparison && card?.tip)) && <Text style={styles.text}>{money(p.average)} per purchase</Text>}
    {p.entries.map(e => <Action key={e.id} title={e.date + ' · ' + e.kind + ' · ' + money(e.amount)}
      label={'Review ' + e.kind + ' on ' + e.date + ' for ' + money(e.amount)} onPress={() => void edit(e)} />)}
  </View>;
  const feedback = data.insights.learn && !data.insights.paused && <View style={ws.row}>{button('Useful', 'useful')}{button('Not useful', 'negative')}</View>;
  const follow = catalog ? <Choice label="Category to follow" value="Choose a category" disabled={busy}
    options={categoryRows(catalog.categories, false).filter(row => row.selectable).map(row => ({ label: row.path, value: row.value }))}
    onChange={categoryId => void run('preview', { categoryId })} /> : <Action title="Follow a category" onPress={() => void choose()} />;

  return <Card testID="for-you" tone="tonal">
    <Text accessibilityRole="header" style={ws.heading}>{question ? (preview ? 'Preview comparison' : 'Following') : 'For you'}</Text>
    {question && comparison ? <>
      <Text style={styles.label}>{comparison.category} · {comparison.ready ? 'Weekly comparison' : 'Review on ' + question.due}</Text>
      {question.revised && <Text style={ws.small}>Updated after an edit</Text>}
      {comparison.ready && (comparison.supported ? <>
        <Text style={styles.text}>{money(comparison.before.net)} last period · {money(comparison.after.net)} this period</Text>
        {comparison.difference !== null && <Text style={styles.text}>{comparison.difference === 0 ? 'Same average per purchase' :
          money(Math.abs(comparison.difference)) + (comparison.difference < 0 ? ' less' : ' more') + ' per purchase'}</Text>}
      </> : <Text style={styles.text}>Check what’s included before drawing a conclusion.</Text>)}
      <Action title={details ? 'Close details' : 'Check what’s included'} onPress={() => setDetails(!details)} />
      {details && <>
        <Text style={ws.small}>Personal entries in this exact category, net of adjustments. Only closed days in {question.zone} are shown. Tap an entry to review it.</Text>
        {period(comparison.before)}{period(comparison.after)}
      </>}
      {preview ? <View style={ws.row}>{button('Follow', 'follow', true, { categoryId: question.categoryId })}
        {button('Cancel', 'dashboard')}</View> : <>
        {comparison.ready && <>
          {feedback}{button('Something’s missing', 'missing')}
          <View style={ws.row}>{button('Done', 'done', true)}{!question.repeated && comparison.supported && button('Repeat once', 'repeat')}</View>
        </>}
        {!comparison.ready && button('Stop following', 'stop')}
      </>}
    </> : card ? <>
      <View key={card.id} onLayout={() => {
        const current = currentGeneration();
        void guidance(client, 'shown', { householdId: home, cardId: card.id, version: card.version }).catch(() => {
          if (current === currentGeneration()) setData(undefined);
        });
      }}><Text style={styles.label}>{card.title}</Text></View>
      {!!card.quote && <Text style={styles.text}>“{card.quote}”</Text>}
      <Text style={styles.text}>{card.fact}</Text>
      {!!card.tip && <Text style={styles.text}>{card.tip}</Text>}
      {button(card.topic === 'goals' ? 'See progress' : card.topic === 'judgments' ? 'Open Judgments' : 'Review this week', 'verify', true)}
      <View style={ws.row}><Action title="Why this?" onPress={() => setDetails(!details)} />{button('Hide', 'hide')}</View>
      {details && <>
        <Text style={styles.text}>{card.why}</Text>
        {card.before && period(card.before)}{card.after && period(card.after)}
        {feedback}
        {card.topic === 'weekly' && button('Done for this week', 'done', true)}
        {card.topic === 'judgments' && button('Planned', 'planned')}
        {button('Less like this', 'less')}
        {card.quote && button('Never show quotes', 'insights', false, { revision: data.revision, insights: { ...data.insights, style: 'tips' } })}
        {follow}
      </>}
    </> : follow}
    {editor && <TransactionEditor transaction={editor.tx} catalog={catalog ?? null} form={editor.form}
      setForm={form => setEditor({ ...editor, form })} saving={busy} error={error} close={() => setEditor(undefined)} save={() => void correct()} />}
  </Card>;
}
