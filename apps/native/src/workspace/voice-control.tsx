import { useEffect, type ReactNode } from 'react';
import { ActivityIndicator, Platform, Pressable, StyleSheet, Text, View } from 'react-native';
import Animated, { Easing, useAnimatedStyle, useDerivedValue, useReducedMotion, useSharedValue, withTiming, type SharedValue } from 'react-native-reanimated';
import { Icon, useTheme } from '../ui';

export const WAVEFORM_BARS = 23;
const bars = Array.from({ length: WAVEFORM_BARS }, (_, index) => index);
const controlSize = 56;
const controlGap = 10;

type Props = {
  children: ReactNode;
  sendButton: ReactNode;
  active: boolean;
  recording: boolean;
  disabled: boolean;
  levels: SharedValue<number[]>;
  onPress: () => void;
};

export function VoiceControl({ children, sendButton, active, recording, disabled, levels, onPress }: Props) {
  const { color, type } = useTheme();
  const reduced = useReducedMotion();
  const progress = useSharedValue(active ? 1 : 0);
  useEffect(() => {
    const target = active ? 1 : 0;
    progress.value = reduced ? target : withTiming(target, { duration: 240, easing: Easing.out(Easing.cubic) });
  }, [active, progress, reduced]);

  // Lift the field clear of the controls before widening the waveform.
  const expansion = useDerivedValue(() => Math.max(0, 2 * progress.value - 1));
  const input = useAnimatedStyle(() => ({
    paddingRight: 2 * (controlSize + controlGap) * (1 - expansion.value),
    paddingBottom: (controlSize + controlGap) * Math.min(1, 2 * progress.value),
  }));
  const spacer = useAnimatedStyle(() => ({ flexGrow: 1 - expansion.value }));
  const control = useAnimatedStyle(() => ({ flexGrow: expansion.value }));
  const waveform = useAnimatedStyle(() => ({ opacity: expansion.value }));
  const mic = useAnimatedStyle(() => ({ opacity: 1 - expansion.value }));

  if (Platform.OS === 'web') return <View style={styles.webRow}>
    <View style={styles.webInput}>{children}</View>
    {sendButton}
  </View>;

  return <View style={styles.group}>
    <Animated.View style={input}>{children}</Animated.View>
    <View pointerEvents="box-none" style={styles.controls}>
      <View pointerEvents="box-none" style={styles.micRow}>
        <Animated.View pointerEvents="none" style={spacer} />
        <Animated.View style={[styles.control, control, { backgroundColor: color.primary }]}>
          <Pressable
            testID="assistant-mic"
            accessibilityRole="button"
            accessibilityLabel={recording ? 'Stop voice input' : active ? 'Connecting to voice provider' : 'Start voice input'}
            accessibilityHint={recording ? 'Sends the transcript' : undefined}
            accessibilityState={{ disabled, busy: active && !recording, expanded: active }}
            disabled={disabled} onPress={onPress} style={styles.button}>
            <Animated.View accessible={false} pointerEvents="none" style={[styles.waveform, waveform]}>
              {active && !recording ? <>
                {!reduced ? <ActivityIndicator size="small" color={color.onPrimary} /> : null}
                <Text numberOfLines={1} style={[type.label, styles.connecting, { color: color.onPrimary }]}>Connecting to voice…</Text>
              </> : <>
                <View testID="assistant-waveform" style={styles.bars}>
                  {bars.map(index => <WaveBar key={index} index={index} levels={levels} color={color.onPrimary} reduced={reduced} />)}
                </View>
                <Icon name={{ android: 'stop', ios: 'stop.fill' }} size={16} color={color.onPrimary} />
              </>}
            </Animated.View>
            <Animated.View accessible={false} pointerEvents="none" style={[styles.mic, mic]}>
              <Icon name={{ android: 'mic', ios: 'mic.fill' }} color={color.onPrimary} />
            </Animated.View>
          </Pressable>
        </Animated.View>
      </View>
      {sendButton}
    </View>
  </View>;
}

function WaveBar({ index, levels, color, reduced }: {
  index: number; levels: SharedValue<number[]>; color: string; reduced: boolean;
}) {
  const bar = useAnimatedStyle(() => {
    const scale = 0.13 + 0.87 * (levels.value[index] ?? 0);
    return { transform: [{ scaleY: reduced ? scale : withTiming(scale, { duration: 95 }) }] };
  });
  return <Animated.View style={[styles.bar, { backgroundColor: color }, bar]} />;
}

const styles = StyleSheet.create({
  group: { minWidth: 0 },
  webRow: { flexDirection: 'row', alignItems: 'flex-end', gap: controlGap },
  webInput: { flex: 1, minWidth: 0 },
  controls: { position: 'absolute', left: 0, right: 0, bottom: 0, flexDirection: 'row', gap: controlGap },
  micRow: { flex: 1, flexDirection: 'row' },
  control: { flexBasis: controlSize, height: controlSize, borderRadius: controlSize / 2, overflow: 'hidden' },
  button: { flex: 1 },
  mic: { ...StyleSheet.absoluteFill, alignItems: 'center', justifyContent: 'center' },
  waveform: { ...StyleSheet.absoluteFill, flexDirection: 'row', paddingHorizontal: 18, gap: 14, alignItems: 'center' },
  connecting: { flexShrink: 1 },
  bars: { flex: 1, flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between', gap: 2 },
  bar: { flex: 1, maxWidth: 4, height: 26, borderRadius: 2 },
});
