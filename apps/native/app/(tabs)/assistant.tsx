import { AfterLog } from '../../src/guidance/AfterLog';
import { guidance } from '../../src/guidance/models';
import { deviceInfo } from '../../src/guidance/device';
import { useOffline } from '../../src/workspace/connection';
import { useSectionBanner } from '../../src/workspace/sections';
import { ChatTimeline } from '../../src/workspace/chat-timeline';
import { useChatHistory } from '../../src/workspace/use-chat-history';
import type { ChatMessage, ChatScope } from '../../src/workspace/chat-history';
import { ErrorNotice, Loading } from '../../src/workspace/ui';
import { useCallback, useEffect, useRef, useState, type ComponentRef } from 'react';
import { AppState, Keyboard, KeyboardAvoidingView, Platform, Pressable, ScrollView, Text, View } from 'react-native';
import Animated, { FadeInDown, ReduceMotion, useAnimatedStyle, useReducedMotion, useSharedValue, withDelay, withRepeat, withSequence, withTiming } from 'react-native-reanimated';
import { useFocusEffect, useLocalSearchParams } from 'expo-router';
import { AudioModule, useAudioStream } from 'expo-audio';
import { CARTESIA_SAMPLE_RATE, openCartesiaTranscription } from '../../src/workspace/cartesia-live';
import { createSpeechActivity } from '../../src/workspace/speech-activity';
import { VoiceControl, WAVEFORM_BARS } from '../../src/workspace/voice-control';
import type { CategoryCatalog, Transaction } from '../../src/api/models';
import type { FinanceQuestionAnswer } from '../../src/api/workspace-models';
import { formatMoney } from '../../src/lib/format';
import { TransactionEditor } from '../../src/workspace/transaction-editor';
import { buildTransactionPatch, toTransactionEditForm, validateTransactionEdit, type TransactionEditForm } from '../../src/workspace/transactions-data';
import { useSession } from '../../src/auth/session';
import { PlaceholderInput } from '../../src/ui/AuthForm';
import { Squircle } from '../../src/ui/Squircle';
import { useToast } from '../../src/ui/Toast';
import { Chip, Icon, PressableScale, TxRow, useThemedStyles, type IconName } from '../../src/ui';
import { useTheme, type ThemeValue } from '../../src/ui/ThemeProvider';
import { useDockSpace } from '../../src/workspace/dock';
import { useWorkspace } from '../../src/workspace/context';
import { askExamples, assistantError, buildAssistantRequest, financeContextFor, logExamples, looksLikeFinanceQuestion, responseMessage, userMessage } from '../../src/workspace/assistant-data';

export default function Assistant() {
  const { session } = useSession();
  const { householdId, households, loading, retry } = useWorkspace();
  const userId = session?.user.id;
  if (!userId || !householdId || !households?.households.some(h => h.id === householdId)) {
    return loading ? <Loading label="Loading chat" /> :
      <ErrorNotice error="Couldn’t open this household." retry={retry} />;
  }
  return <AssistantChat key={userId + ':' + householdId} scope={{ userId, householdId }} />;
}
function AssistantChat({ scope }: { scope: ChatScope }) {
  const { client } = useSession();
  const toast = useToast();
  const workspace = useWorkspace();
  const offline = useOffline();
  const banner = useSectionBanner('assistant');
  const { messages, ready, storageError, syncError, refresh, append, update, loadOlder } = useChatHistory(scope);
  const [text, setText] = useState('');
  const [busy, setBusy] = useState(false);
  const [recording, setRecording] = useState(false);
  const [voiceStarting, setVoiceStarting] = useState(false);
  const [voiceFinishing, setVoiceFinishing] = useState(false);
  const voiceActive = voiceStarting || recording;
  const voiceInput = voiceActive || voiceFinishing;
  const [liveTranscript, setLiveTranscript] = useState('');
  const composerText = voiceInput ? liveTranscript : text;
  const voiceSession = useRef<ReturnType<typeof openCartesiaTranscription> | null>(null);
  const speechActivity = useRef<ReturnType<typeof createSpeechActivity> | null>(null);
  const waveform = useSharedValue<number[]>([]);
  const { stream } = useAudioStream({
    sampleRate: CARTESIA_SAMPLE_RATE,
    channels: 1,
    encoding: 'int16',
    onBuffer: ({ data, sampleRate }) => {
      const session = voiceSession.current;
      if (!session) return;
      session.send(data);
      const activity = speechActivity.current?.(data, sampleRate);
      if (!activity) return;
      waveform.value = [...waveform.value.slice(1), activity.level];
      if (activity.ended) void finishRecording();
    },
  });
  const recordingTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const [error, setError] = useState<string | null>(null);
  const lock = useRef(false);
  const alive = useRef(true);
  const focused = useRef(false);
  const root = useRef<ComponentRef<typeof View>>(null);
  const [keyboardOffset, setKeyboardOffset] = useState(0);
  const theme = useTheme();
  const s = useThemedStyles(makeStyles);
  const dock = useDockSpace();
  // Dashboard "Add" / "Ask" (and the Transactions FAB) open this tab with the composer focused.
  // Each request carries a fresh `at`, so the input remounts focused even when the mode repeats.
  const { compose, at, invitationId } = useLocalSearchParams<{ compose?: string; at?: string; invitationId?: string }>();
  const [lastSaved, setLastSaved] = useState<string>();
  const credited = useRef<string | undefined>(undefined);
  const [fillNonce, setFillNonce] = useState(0);
  const focusKey = `${compose ?? ''}:${at ?? ''}:${fillNonce}`;
  const autoFocus = !!at || fillNonce > 0;
  function fill(example: string) { setText(example); setFillNonce(n => n + 1); }
  const cancelVoice = useCallback(() => {
    if (recordingTimer.current) clearTimeout(recordingTimer.current);
    speechActivity.current = null;
    const session = voiceSession.current;
    voiceSession.current = null;
    session?.cancel();
    if (stream.isStreaming) stream.stop();
  }, [stream]);

  useFocusEffect(useCallback(() => {
    focused.current = true;
    return () => {
      focused.current = false;
      cancelVoice();
      setVoiceStarting(false);
      setRecording(false);
      setVoiceFinishing(false);
      setLiveTranscript('');
    };
  }, [cancelVoice]));

  useEffect(() => {
    alive.current = true;
    const subscription = AppState.addEventListener('change', state => {
      if (state !== 'background') return;
      cancelVoice();
      setVoiceStarting(false);
      setRecording(false);
      setVoiceFinishing(false);
      setLiveTranscript('');
    });
    return () => {
      alive.current = false;
      subscription.remove();
      cancelVoice();
    };
  }, [cancelVoice]);
  async function submit(source = text, mode: 'Text' | 'Voice' = 'Text') {
    if (offline || !source.trim() || lock.current || !alive.current) return;
    const selected = workspace.households?.households.find(h => h.id === workspace.householdId);
    if (mode === 'Text' && selected?.canWrite === false && !looksLikeFinanceQuestion(source.trim())) {
      setError('This household is read-only for Viewers. You can still ask finance questions.'); return;
    }
    lock.current = true; setBusy(true); setError(null); setLastSaved(undefined);
    const request = { ...buildAssistantRequest(source, workspace.settings?.currencyCode ?? workspace.dashboard?.currencyCode ?? 'INR',
      workspace.householdId, undefined, financeContextFor(messages, workspace.householdId)), inputMode: mode };
    append([userMessage(source)]);
    if (mode === 'Text') setText('');
    try {
      const result = await client.sendAssistant(request);
      if (result.transaction) workspace.retry();
      const purchase = (result.transactions?.length ? result.transactions : [result.transaction])
        .filter(t => t?.type === 'Expense' && (!t.kind || t.kind === 'Purchase')).at(-1);
      if (result.status === 'Responded' && purchase && client.getSnapshot().session?.user.id === scope.userId) {
        setLastSaved(purchase.id);
        if (invitationId && credited.current !== invitationId) {
          credited.current = invitationId;
          void deviceInfo().then(device => guidance(client, 'saved', { invitationId, transactionId: purchase.id, device })).catch(() => undefined);
        }
      }
      if (client.getSnapshot().session?.user.id === scope.userId) append(result.transactions && result.transactions.length > 1
        ? result.transactions.map((transaction, index) => responseMessage({ ...result, status: 'Responded', transaction, assistantMessage: index === result.transactions!.length - 1 ? result.assistantMessage : null }))
        : [responseMessage(result, scope.householdId)]);
    } catch (caught) {
      if (alive.current && focused.current) toast.show({ message: assistantError(caught), tone: 'negative' });
    }
    finally { lock.current = false; if (alive.current) setBusy(false); }
  }
  async function toggleRecording() {
    if (lock.current || Platform.OS === 'web') return;
    if (recording) {
      await finishRecording();
      return;
    }
    if (offline) return;

    lock.current = true;
    Keyboard.dismiss();
    setVoiceStarting(true);
    setError(null);
    waveform.value = Array(WAVEFORM_BARS).fill(0);
    setLiveTranscript('');
    try {
      const permission = await AudioModule.requestRecordingPermissionsAsync();
      if (!permission.granted) throw new Error('Microphone access is required.');
      let session = voiceSession.current;
      if (!session?.available) {
        session?.cancel();
        const credentials = await client.createTranscriptionSession();
        if (!alive.current || !focused.current || AppState.currentState !== 'active') return;
        session = openCartesiaTranscription(credentials, setLiveTranscript, error => {
          cancelVoice();
          setRecording(false);
          setLiveTranscript('');
          if (focused.current) toast.show({ message: error.message, tone: 'negative' });
        });
        voiceSession.current = session;
        await session.ready;
      }
      if (voiceSession.current !== session) return;
      if (!session.begin()) throw new Error('The voice provider disconnected. Tap the microphone to retry.');
      await stream.start();
      if (voiceSession.current !== session) {
        if (stream.isStreaming) stream.stop();
        return;
      }
      speechActivity.current = createSpeechActivity();
      setRecording(true);
      recordingTimer.current = setTimeout(() => void finishRecording(), 30000);
    } catch (caught) {
      cancelVoice();
      if (alive.current && focused.current && AppState.currentState === 'active') {
        setLiveTranscript('');
        toast.show({ message: caught instanceof Error ? caught.message : 'Could not start live transcription.', tone: 'negative' });
      }
    } finally {
      lock.current = false;
      if (alive.current) setVoiceStarting(false);
    }
  }
  async function finishRecording() {
    const session = voiceSession.current;
    if (lock.current || !alive.current || !session) return;

    lock.current = true;
    if (recordingTimer.current) clearTimeout(recordingTimer.current);
    speechActivity.current = null;
    setRecording(false);
    setVoiceFinishing(true);
    let transcript = '';
    try {
      stream.stop();
      transcript = await session.finish();
      if (!transcript) throw new Error('No speech was detected. Try again.');
    } catch (caught) {
      if (alive.current && voiceSession.current === session) {
        toast.show({ message: caught instanceof Error ? caught.message : 'Could not finish live transcription.', tone: 'negative' });
      }
    } finally {
      if (voiceSession.current === session) {
        setLiveTranscript('');
      } else {
        transcript = '';
      }
      lock.current = false;
      if (alive.current) setVoiceFinishing(false);
    }
    if (transcript && alive.current && focused.current) await submit(transcript, 'Voice');
  }
  const [editor, setEditor] = useState<{ message: ChatMessage; transaction: Transaction; form: TransactionEditForm; catalog: CategoryCatalog | null } | null>(null);
  const [editorError, setEditorError] = useState<string | null>(null);
  function openEditor(message: ChatMessage) {
    const tx = message.transaction;
    if (!tx) return;
    setEditorError(null);
    setEditor({ message, transaction: tx, form: toTransactionEditForm(tx), catalog: null });
    void client.categories(tx.householdId).then(catalog => setEditor(current => current && current.transaction.id === tx.id ? { ...current, catalog } : current)).catch(() => undefined);
  }
  async function saveEditor() {
    if (!editor || offline || lock.current) return;
    const invalid = validateTransactionEdit(editor.form);
    if (invalid) { setEditorError(invalid); return; }
    lock.current = true; setBusy(true); setEditorError(null);
    try {
      const updated = await client.updateTransaction(editor.transaction.id, buildTransactionPatch(editor.transaction, editor.form));
      workspace.retry();
      if (client.getSnapshot().session?.user.id === scope.userId) update({ ...editor.message, transaction: updated });
      if (alive.current) setEditor(null);
    } catch (caught) { if (alive.current) setEditorError(assistantError(caught)); }
    finally { lock.current = false; if (alive.current) setBusy(false); }
  }
  async function undoLogged(message: ChatMessage) {
    const tx = message.transaction;
    if (!tx || offline || lock.current) return;
    lock.current = true; setBusy(true); setError(null);
    try {
      await client.deleteTransaction(tx.id);
      workspace.retry();
      if (client.getSnapshot().session?.user.id === scope.userId) update({ ...message, undone: true });
    } catch (caught) { if (alive.current) setError(assistantError(caught)); }
    finally { lock.current = false; if (alive.current) setBusy(false); }
  }
  if (!ready) return <Loading label="Loading chat" />;
  const placeholder = offline ? "You're offline" : voiceInput ? 'Voice transcript…' : 'Log a spend or ask…';
  return <View ref={root} testID="assistant-screen" style={[s.fill, { paddingBottom: dock }]} onLayout={() => root.current?.measureInWindow((_x, y) => setKeyboardOffset(y))}>
    <KeyboardAvoidingView style={s.fill} behavior={Platform.OS === 'ios' ? 'padding' : undefined} keyboardVerticalOffset={keyboardOffset}>
      {storageError ? <Text accessibilityRole="alert" style={s.error}>Chat history is unavailable. New messages may only appear in this session.</Text> : null}
      {syncError && !storageError && !offline ? <Pressable accessibilityRole="button" onPress={() => void refresh()}
        style={{ minHeight: 44, justifyContent: 'center', alignItems: 'center' }}>
        <Text style={s.body}>Chat sync paused. Tap to retry</Text>
      </Pressable> : null}
      {!messages.length ? <ScrollView style={{ flex: 1 }} contentContainerStyle={s.messages} keyboardShouldPersistTaps="handled">
        <View testID="assistant-empty" style={s.empty}>
          <Text accessibilityRole="header" maxFontSizeMultiplier={1.5} style={s.display}>Log it, or ask about it.</Text>
          <Text style={s.body}>Type what you spent or received the way you’d text a friend, or ask anything about your money.</Text>
          <View style={s.examples}>{logExamples.map(example => <Example key={example} text={example} icon={{ android: 'north_west', ios: 'arrow.up.left' }} onPress={() => fill(example)} />)}</View>
          <Text style={s.overline}>Or ask</Text>
          <View style={s.examples}>{askExamples.map(example => <Chip key={example} label={example} icon={{ android: 'forum', ios: 'bubble.left.and.bubble.right' }} onPress={() => fill(example)} />)}</View>
        </View>
      </ScrollView> : <ChatTimeline messages={messages} loadOlder={loadOlder}
        renderMessage={(message, index) => message.role === 'user'
          ? <Squircle testID={`assistant-message-${index}`} style={[s.message, s.bubble, s.user]}><Text style={s.userText}>{message.text}</Text></Squircle>
          : <Animated.View entering={index === messages.length - 1 ? FadeInDown.duration(theme.motion.duration.base).reduceMotion(ReduceMotion.System) : undefined} testID={`assistant-message-${index}`} style={s.message}>
            <Squircle style={[s.bubble, s.assistant]}>
              {message.transaction ? <View style={{ gap: 10 }}>
                <TxRow tx={message.transaction} />
                {message.undone
                  ? <View style={s.confirm} accessibilityLiveRegion="polite"><Icon name={{ android: 'undo', ios: 'arrow.uturn.backward' }} size={18} color={theme.color.text2} /><Text style={[s.confirmText, { color: theme.color.text2 }]}>Removed from Transactions</Text></View>
                  : <><View style={s.confirm} accessibilityLiveRegion="polite"><Icon name={{ android: 'check_circle', ios: 'checkmark.circle.fill' }} size={18} color={theme.color.income} /><Text style={s.confirmText}>Added to Transactions</Text></View>
                    <View style={s.cardActions}>
                      <SmallButton icon={{ android: 'edit', ios: 'pencil' }} label="Edit" disabled={busy || offline} onPress={() => openEditor(message)} />
                      <SmallButton icon={{ android: 'undo', ios: 'arrow.uturn.backward' }} label="Undo" disabled={busy || offline} onPress={() => void undoLogged(message)} />
                    </View>
                    {lastSaved === message.transaction.id && !text && !busy && !voiceInput && !editor && !offline && !error &&
                      <AfterLog key={lastSaved} id={lastSaved} date={message.transaction.transactionDate} />}
                  </>}
                {message.text ? <Text style={s.assistantText}>{message.text}</Text> : null}
              </View> : <><Text style={s.assistantText}>{message.text}</Text>{message.financeAnswer ? <FinanceAnswerDetails answer={message.financeAnswer} /> : null}{message.undone ? <Text style={s.body}>Removed from Transactions</Text> : message.addedToTransactions ? <Text style={s.confirmText} accessibilityLiveRegion="polite">Added to Transactions</Text> : null}</>}
            </Squircle>
          </Animated.View>}
        pending={busy ? <Squircle style={[s.message, s.bubble, s.assistant, s.pending]} accessible accessibilityRole="progressbar" accessibilityLabel="Sending message" accessibilityState={{ busy: true }} accessibilityLiveRegion="polite"><TypingDots /></Squircle> : null} />}
      <View style={s.composer}>
        {voiceActive ? <Text style={s.body} accessibilityLiveRegion="polite">
          {recording ? 'Listening… Pause to send, or tap Stop.' : 'Wait for Listening before speaking.'}
        </Text> : null}
        {error && !offline && !banner ? <Text accessibilityRole="alert" style={s.error}>{error}</Text> : null}
        <VoiceControl active={voiceActive} recording={recording} levels={waveform}
          disabled={voiceStarting || voiceFinishing || busy || (offline && !recording)}
          onPress={() => void toggleRecording()}
          sendButton={
            <Pressable testID="assistant-send" accessibilityRole="button" accessibilityLabel={busy ? 'Sending message' : 'Send message'}
              accessibilityState={{ disabled: busy || offline || voiceInput, busy }} disabled={busy || offline || voiceInput}
              accessibilityHint={offline ? "You're offline" : undefined} onPress={() => void submit()}
              style={[s.send, (busy || voiceInput || !text.trim()) && { opacity: 0.6 }]}>
              <Icon name={{ android: 'arrow_upward', ios: 'arrow.up' }} color={theme.color.onPrimary} />
            </Pressable>
          }>
          <PlaceholderInput key={focusKey} autoFocus={autoFocus} testID="assistant-input" accessibilityLabel="Message Spndrr"
            wrapperStyle={s.inputWrapper} style={[s.inputText, s.input, Platform.OS === 'ios' && !composerText && s.emptyInput]}
            placeholderStyle={s.inputText} placeholderOverlayStyle={s.inputPlaceholderOverlay}
            multiline maxLength={4000} editable={!offline && !voiceInput}
            placeholder={placeholder} placeholderTextColor={theme.color.text3} value={composerText} onChangeText={setText} />
        </VoiceControl>
      </View>
    </KeyboardAvoidingView>
    {editor ? <TransactionEditor transaction={editor.transaction} catalog={editor.catalog} form={editor.form} setForm={form => setEditor({ ...editor, form })} saving={busy} error={editorError}
      close={() => setEditor(null)} save={() => void saveEditor()} onDelete={() => { const message = editor.message; setEditor(null); void undoLogged(message); }} /> : null}
  </View>;
}
function FinanceAnswerDetails({ answer }: { answer: FinanceQuestionAnswer }) {
  const { color, type, radius } = useTheme();
  const money = (amount: number) => formatMoney(amount, answer.currencyCode);
  const comparison = answer.comparison;
  const bars = comparison && answer.amount !== null
    ? [{ name: 'Selected period', amount: answer.amount }, { name: 'Comparison period', amount: comparison.amount }]
    : answer.kind === 'SpendingBreakdown' ? answer.categories.slice(0, 5) : [];
  const max = Math.max(1, ...bars.map(item => Math.abs(item.amount)));
  const matches = answer.matches ?? [];
  if (!bars.length && !matches.length) return null;
  return <View testID="finance-answer-details" style={{ marginTop: 12, gap: 12 }}>
    {bars.map((item, index) => <View key={`${item.name}-${index}`} style={{ gap: 4 }}>
      <View style={{ flexDirection: 'row', justifyContent: 'space-between', gap: 8 }}>
        <Text style={[type.caption, { color: color.text2, flex: 1 }]}>{item.name}</Text>
        <Text style={[type.label, { color: color.text }]}>{money(item.amount)}</Text>
      </View>
      <View style={{ height: 6, backgroundColor: color.outline, borderRadius: radius.m, overflow: 'hidden' }}>
        <View style={{ height: 6, backgroundColor: item.amount < 0 ? color.income : color.primary,
          width: `${Math.abs(item.amount) / max * 100}%` }} />
      </View>
    </View>)}
    {comparison?.percentageChange != null ? <Text style={[type.caption, { color: color.text2 }]}>
      Change: {comparison.percentageChange > 0 ? '+' : ''}{comparison.percentageChange}%
    </Text> : null}
    {matches.map(match => <View key={match.id} style={{ gap: 2 }}>
      <Text style={[type.label, { color: color.text }]}>{match.description} · {money(match.amount)}</Text>
      <Text style={[type.caption, { color: color.text2 }]}>{match.transactionDate}{match.categoryName ? ` · ${match.categoryName}` : ''}</Text>
    </View>)}
  </View>;
}
function Example({ text, icon, onPress }: { text: string; icon: IconName; onPress: () => void }) {
  const { color, elevation, radius, scheme, type } = useTheme();
  return <PressableScale onPress={onPress} accessibilityRole="button" accessibilityLabel={`Example: ${text}`} accessibilityHint="Fills the message box"
    style={[{ alignSelf: 'flex-start', minHeight: 48, flexDirection: 'row', alignItems: 'center', gap: 10, paddingHorizontal: 16, borderRadius: radius.m, backgroundColor: scheme === 'dark' ? color.surfaceRaised : color.surface }, scheme === 'dark' ? null : elevation.level1]}>
    <Icon name={icon} size={18} color={color.text2} /><Text style={[type.label, { color: color.text, flexShrink: 1 }]}>{text}</Text>
  </PressableScale>;
}
function SmallButton({ icon, label, onPress, disabled = false }: { icon: IconName; label: string; onPress: () => void; disabled?: boolean }) {
  const { color, radius, type } = useTheme();
  return <PressableScale onPress={onPress} disabled={disabled} accessibilityRole="button" accessibilityLabel={label} accessibilityState={{ disabled }}
    style={{ minHeight: 48, flexDirection: 'row', alignItems: 'center', gap: 8, paddingHorizontal: 18, borderRadius: radius.m, borderWidth: 1, borderColor: color.outlineStrong, opacity: disabled ? 0.5 : 1 }}>
    <Icon name={icon} size={18} color={color.text} /><Text style={[type.label, { color: color.text }]}>{label}</Text>
  </PressableScale>;
}
/** motion.md: 3 dots, 0.3→1→0.3 over 900ms, 150ms offset; static dots plus "Thinking…" under reduced motion. */
function TypingDots() {
  const { color, type } = useTheme();
  const reduced = useReducedMotion();
  return <View style={{ flexDirection: 'row', alignItems: 'center', gap: 6 }}>
    {[0, 1, 2].map(i => <Dot key={i} delay={i * 150} color={color.text2} still={reduced} />)}
    {reduced ? <Text style={[type.caption, { color: color.text2 }]}>Thinking…</Text> : null}
  </View>;
}
function Dot({ delay, color, still }: { delay: number; color: string; still: boolean }) {
  const opacity = useSharedValue(still ? 1 : 0.3);
  useEffect(() => {
    if (still) return;
    opacity.value = withDelay(delay, withRepeat(withSequence(withTiming(1, { duration: 450 }), withTiming(0.3, { duration: 450 })), -1));
  }, [delay, still, opacity]);
  const style = useAnimatedStyle(() => ({ opacity: opacity.value }));
  return <Animated.View style={[{ width: 8, height: 8, borderRadius: 4, backgroundColor: color }, style]} />;
}
const inputInsets = { horizontal: 18, vertical: 16, border: 1 };
const inputMinHeight = 56;
const makeStyles = (t: ThemeValue) => ({
  fill: { flex: 1, backgroundColor: t.color.bg },
  messages: { paddingHorizontal: t.layout.gutter, paddingVertical: 16, gap: 12, flexGrow: 1 },
  empty: { gap: 16, paddingTop: 8 },
  display: { ...t.type.display, color: t.color.text },
  body: { ...t.type.bodyL, color: t.color.text2 },
  overline: { ...t.type.overline, color: t.color.text2, marginTop: 8 },
  examples: { gap: 10, alignItems: 'flex-start' as const },
  message: { maxWidth: '86%' as const, alignSelf: 'flex-start' as const },
  bubble: { paddingHorizontal: 16, paddingVertical: 12, borderRadius: t.radius.l },
  user: { alignSelf: 'flex-end' as const, backgroundColor: t.color.primary, borderBottomRightRadius: 6 },
  userText: { ...t.type.bodyL, color: t.color.onPrimary },
  assistant: { backgroundColor: t.color.surfaceRaised, borderBottomLeftRadius: 6, ...(t.scheme === 'dark' ? {} : t.elevation.level1) },
  assistantText: { ...t.type.bodyL, color: t.color.text },
  confirm: { flexDirection: 'row' as const, alignItems: 'center' as const, gap: 6 },
  confirmText: { ...t.type.label, color: t.color.income },
  cardActions: { flexDirection: 'row' as const, gap: 10, flexWrap: 'wrap' as const },
  pending: { minWidth: 72 },
  error: { ...t.type.body, color: t.color.negative, backgroundColor: t.color.negativeContainer, borderRadius: t.radius.m, padding: 12 },
  composer: { paddingHorizontal: t.layout.gutter, paddingVertical: 8, gap: 8 },
  inputWrapper: { minWidth: 0 },
  input: { minHeight: inputMinHeight, maxHeight: 120, borderRadius: 28, backgroundColor: t.scheme === 'dark' ? t.color.surfaceRaised : t.color.surface,
    borderColor: t.color.outline, borderWidth: inputInsets.border, paddingHorizontal: inputInsets.horizontal,
    paddingVertical: inputInsets.vertical, textAlignVertical: 'top' as const, color: t.color.text },
  // iOS can measure the last native text after a programmatic clear.
  emptyInput: { height: Math.max(inputMinHeight, Math.ceil(t.type.body.lineHeight * t.fontScale) + 2 * (inputInsets.vertical + inputInsets.border)) },
  inputText: { ...t.type.body, includeFontPadding: false },
  inputPlaceholderOverlay: { top: inputInsets.vertical + inputInsets.border,
    left: inputInsets.horizontal + inputInsets.border, right: inputInsets.horizontal + inputInsets.border },
  send: { height: 56, width: 56, borderRadius: 28, backgroundColor: t.color.primary, alignItems: 'center' as const, justifyContent: 'center' as const },
});
