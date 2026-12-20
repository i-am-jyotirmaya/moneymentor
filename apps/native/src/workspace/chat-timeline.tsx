import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { AppState, FlatList, StyleSheet, Text, View, useWindowDimensions } from 'react-native';
import { GestureDetector, useNativeGesture, usePanGesture } from 'react-native-gesture-handler';
import Animated, { useAnimatedStyle, useSharedValue, withDelay, withTiming, type SharedValue } from 'react-native-reanimated';
import { useTheme } from '../ui/ThemeProvider';
import { dayLabel, messageTime, nextMidnight, startsDay } from './chat-dates';
import type { ChatMessage } from './chat-history';

function useToday() {
  const [now, setNow] = useState(() => new Date());
  useEffect(() => {
    const refresh = () => setNow(new Date());
    const timer = setTimeout(refresh, nextMidnight(new Date()));
    const subscription = AppState.addEventListener('change', state => { if (state === 'active') refresh(); });
    return () => { clearTimeout(timer); subscription.remove(); };
  }, [now]);
  return now;
}

type Props = {
  messages: ChatMessage[];
  loadOlder: () => Promise<void>;
  renderMessage: (message: ChatMessage, index: number) => ReactNode;
  pending: ReactNode;
};

export function ChatTimeline({ messages, renderMessage, loadOlder, pending }: Props) {
  const { color, type, layout, fontScale } = useTheme();
  const { width } = useWindowDimensions();
  const now = useToday();
  const newestFirst = useMemo(() => [...messages].reverse(), [messages]);
  const list = useRef<FlatList<ChatMessage>>(null);
  const latest = newestFirst[0].id;
  useEffect(() => { list.current?.scrollToOffset({ offset: 0, animated: true }); }, [latest]);

  const reveal = useSharedValue(0);
  const scroll = useNativeGesture({});
  const swipe = usePanGesture({
    activeOffsetX: -10, failOffsetY: [-8, 8], maxPointers: 1, simultaneousWith: scroll,
    onUpdate: event => {
      'worklet';
      reveal.value = Math.min(1, Math.max(0, -event.translationX / 62));
    },
    onDeactivate: () => {
      'worklet';
      reveal.value = withDelay(500, withTiming(0, { duration: 180 }));
    },
  });
  // Leave an 8pt inset even for a full-width (86%) bubble on a small phone.
  const freeSpace = (width - layout.gutter * 2) * 0.14;
  const lane = Math.min(60 * Math.max(1, fontScale), freeSpace + layout.gutter - 8);
  const leftShift = Math.max(0, lane - freeSpace);
  return <GestureDetector gesture={swipe}>
    <View style={styles.fill}>
      <GestureDetector gesture={scroll}>
        <FlatList ref={list} inverted data={newestFirst} keyExtractor={item => item.id}
          style={styles.fill} contentContainerStyle={[styles.content, { paddingHorizontal: layout.gutter }]}
          keyboardShouldPersistTaps="handled" directionalLockEnabled alwaysBounceHorizontal={false}
          onEndReached={() => void loadOlder()} onEndReachedThreshold={0.4}
          ListHeaderComponent={pending ? <View style={styles.row}>{pending}</View> : undefined}
          renderItem={({ item, index }) => <View style={styles.row}>
            {startsDay(item.sentAt, newestFirst[index + 1]?.sentAt) ?
              <Text accessibilityRole="header" testID={`assistant-day-${item.id}`}
                style={[type.caption, styles.date, { color: color.text2, backgroundColor: color.surfaceSunken }]}>
                {dayLabel(item.sentAt, now)}
              </Text> : null}
            <TimedRow reveal={reveal} lane={lane} shift={item.role === 'user' ? lane : leftShift} sentAt={item.sentAt}>
              {renderMessage(item, messages.length - 1 - index)}
            </TimedRow>
          </View>} />
      </GestureDetector>
    </View>
  </GestureDetector>;
}

function TimedRow({ reveal, lane, shift, sentAt, children }: {
  reveal: SharedValue<number>; lane: number; shift: number; sentAt: number; children: ReactNode;
}) {
  const { color, type } = useTheme();
  const bubble = useAnimatedStyle(() => ({ transform: [{ translateX: -shift * reveal.value }] }));
  const clock = useAnimatedStyle(() => ({
    opacity: reveal.value, transform: [{ translateX: 18 * (1 - reveal.value) }],
  }));
  const time = messageTime(sentAt);
  return <View style={styles.timed}>
    <Animated.View style={bubble}>{children}</Animated.View>
    <View style={[styles.clock, { width: lane - 2 }]} pointerEvents="none" accessible accessibilityLabel={time}>
      <Animated.Text adjustsFontSizeToFit maxFontSizeMultiplier={1.3} numberOfLines={1}
        style={[type.caption, { color: color.text3, textAlign: 'right', fontVariant: ['tabular-nums'] }, clock]}>{time}</Animated.Text>
    </View>
  </View>;
}

const styles = StyleSheet.create({
  fill: { flex: 1 },
  content: { flexGrow: 1, justifyContent: 'flex-end', paddingTop: 4, paddingBottom: 12 },
  row: { marginBottom: 12 },
  timed: { justifyContent: 'center' },
  date: { alignSelf: 'center', paddingVertical: 4, paddingHorizontal: 12, borderRadius: 12,
    overflow: 'hidden', marginTop: 4, marginBottom: 16 },
  clock: { position: 'absolute', right: -6 },
});
