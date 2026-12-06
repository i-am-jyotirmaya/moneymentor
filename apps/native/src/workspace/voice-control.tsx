import { useEffect, type ReactNode } from 'react';
import { ActivityIndicator, Platform, Pressable, StyleSheet, Text, View } from 'react-native';
import Animated, { Easing, useAnimatedStyle, useReducedMotion, useSharedValue, withTiming, type SharedValue } from 'react-native-reanimated';
import { Icon, useTheme } from '../ui';

export const WAVEFORM_BARS = 23;
const bars = Array.from({ length: WAVEFORM_BARS }, (_, index) => index);

type Props = {
  children: ReactNode;
  active: boolean;
  recording: boolean;
  disabled: boolean;
  levels: SharedValue<number[]>;
  onPress: () => void;
};

export function VoiceControl({ children, active, recording, disabled, levels, onPress }: Props) {
  const { color, type } = useTheme();
  const reduced = useReducedMotion();
  const progress = useSharedValue(active ? 1 : 0);
  useEffect(() => {
    const target = active ? 1 : 0;
    progress.value = reduced ? target : withTiming(target, { duration: 240, easing: Easing.out(Easing.cubic) });
  }, [active, progress, reduced]);

  const input = useAnimatedStyle(() => ({
    flexGrow: 1 - progress.value,
    marginRight: 10 * (1 - progress.value),
    opacity: 1 - progress.value,
  }));
  const control = useAnimatedStyle(() => ({ flexGrow: progress.value }));
  const waveform = useAnimatedStyle(() => ({ opacity: progress.value }));
  const mic = useAnimatedStyle(() => ({ opacity: 1 - progress.value }));

  if (Platform.OS === 'web') return <View style={styles.webInput}>{children}</View>;

  return <View style={styles.group}>
    <Animated.View pointerEvents={active ? 'none' : 'auto'}
      accessibilityElementsHidden={active} importantForAccessibility={active ? 'no-hide-descendants' : 'auto'}
      style={[styles.input, input]}>
      {children}
    </Animated.View>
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
  group: { flex: 1, minWidth: 0, flexDirection: 'row', alignItems: 'flex-end' },
  webInput: { flex: 1, minWidth: 0 },
  input: { flexBasis: 0, minWidth: 0, flexDirection: 'row', overflow: 'hidden' },
  control: { flexBasis: 56, height: 56, borderRadius: 28, overflow: 'hidden' },
  button: { flex: 1 },
  mic: { ...StyleSheet.absoluteFill, alignItems: 'center', justifyContent: 'center' },
  waveform: { ...StyleSheet.absoluteFill, flexDirection: 'row', paddingHorizontal: 18, gap: 14, alignItems: 'center' },
  connecting: { flexShrink: 1 },
  bars: { flex: 1, flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between', gap: 2 },
  bar: { flex: 1, maxWidth: 4, height: 26, borderRadius: 2 },
});
