import { useEffect, useState } from 'react';
import { StyleSheet } from 'react-native';
import * as Haptics from 'expo-haptics';
import Animated, { useAnimatedStyle, useSharedValue, withSpring } from 'react-native-reanimated';
import { spring } from './motion';
import { PressableScale } from './PressableScale';
import { Squircle } from './Squircle';
import { Text } from './Text';
import { useTheme } from './ThemeProvider';

export function Segmented<K extends string>({ options, value, onChange, label }: {
  options: { key: K; label: string }[]; value: K; onChange: (key: K) => void; label: string;
}) {
  const { color, radius, elevation, space } = useTheme();
  const [width, setWidth] = useState(0);
  const index = options.findIndex(option => option.key === value);
  const inset = space.s2;
  const thumbRadius = radius.l - inset;
  const itemWidth = Math.max(0, width - 2 * inset) / Math.max(options.length, 1);
  const left = useSharedValue(0);
  useEffect(() => {
    left.value = withSpring(Math.max(0, index) * itemWidth, spring.indicator);
  }, [index, itemWidth, left]);
  const thumb = useAnimatedStyle(() => ({ transform: [{ translateX: left.value }] }));

  if (!options.length) return null;
  return (
    <Squircle accessibilityRole="tablist" accessibilityLabel={label} onLayout={event => setWidth(event.nativeEvent.layout.width)}
      style={{ borderRadius: radius.l, backgroundColor: color.surfaceSunken, flexDirection: 'row', padding: inset }}>
      {index >= 0 && itemWidth > 0 && <Animated.View pointerEvents="none" style={[
        StyleSheet.absoluteFill, { left: inset, top: inset, bottom: inset, width: itemWidth }, thumb,
      ]}>
        <Squircle style={[elevation.level1, { flex: 1, borderRadius: thumbRadius, backgroundColor: color.surface }]} />
      </Animated.View>}
      {options.map(option => (
        <PressableScale continuousCorners key={option.key} accessibilityRole="tab" accessibilityState={{ selected: option.key === value }}
          style={{ flex: 1 }} contentStyle={{ alignItems: 'center', borderRadius: thumbRadius, padding: space.s2 }}
          onPress={() => {
            if (option.key === value) return;
            void Haptics.selectionAsync().catch(() => {});
            onChange(option.key);
          }}>
          <Text variant="label" style={{ textAlign: 'center' }}>{option.label}</Text>
        </PressableScale>
      ))}
    </Squircle>
  );
}
