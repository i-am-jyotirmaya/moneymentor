import type { SymbolViewProps } from 'expo-symbols';
import { useLayoutEffect, useRef, useState } from 'react';
import { I18nManager, Pressable, StyleSheet, Text, View } from 'react-native';
import Animated, { ReduceMotion, useAnimatedStyle, useSharedValue, withSequence, withSpring, withTiming } from 'react-native-reanimated';
import { layout, motion, radius, type } from '../ui/theme';
import { useTheme } from '../ui/ThemeProvider';
import { Squircle } from '../ui/Squircle';
import { activeDockRoute, pillOffset, type DockRoute } from './navigation';
import { showNavLabels } from './section-state';
import { Icon } from './ui';

const springIndicator = { ...motion.spring.indicator, reduceMotion: ReduceMotion.System };
const dockGeometry = {
  inset: 12, radius: radius.l, indicatorInset: 4, labelInset: 5,
  stretch: 4, iconWidth: 64, iconHeight: 32,
} as const;

export type NavDockRoute = { key: DockRoute; label: string; icon: SymbolViewProps['name'] };
export type NavDockProps = { routes: readonly NavDockRoute[]; active: string; moreOpen: boolean; onPress: (key: DockRoute) => void };

export function NavDock({ routes, active, moreOpen, onPress }: NavDockProps) {
  const { color, elevation, fontScale } = useTheme();
  const labels = showNavLabels(fontScale);
  const current = activeDockRoute(active, moreOpen);
  const index = Math.max(0, routes.findIndex(route => route.key === current));
  const [width, setWidth] = useState(0);
  const availableWidth = Math.max(0, width / routes.length - 2 * dockGeometry.indicatorInset);
  const restingWidth = labels ? availableWidth : Math.min(availableWidth, dockGeometry.iconWidth);
  const height = labels ? layout.navHeight - 2 * dockGeometry.indicatorInset : dockGeometry.iconHeight;
  // The native curve needs space beyond the radius to reach full smoothing.
  const indicatorRadius = Math.min(dockGeometry.radius - dockGeometry.indicatorInset, height / 4, restingWidth / 4);
  const labelWidth = Math.max(0, restingWidth - 2 * dockGeometry.labelInset);
  const direction = I18nManager.isRTL ? -1 : 1;
  const x = useSharedValue(0);
  const pillWidth = useSharedValue(0);
  const placed = useRef<{ index: number; width: number; restingWidth: number } | null>(null);
  useLayoutEffect(() => {
    if (!width) return;
    const target = pillOffset(width, index, routes.length, 0);
    const last = placed.current;
    placed.current = { index, width, restingWidth };
    if (!last || last.width !== width || last.restingWidth !== restingWidth) {
      x.value = target;
      pillWidth.value = restingWidth;
      return;
    }
    if (last.index === index) return;
    x.value = withSpring(target, springIndicator);
    pillWidth.value = withSequence(
      withTiming(restingWidth + dockGeometry.stretch, { duration: motion.duration.instant, reduceMotion: ReduceMotion.System }),
      withSpring(restingWidth, springIndicator),
    );
  }, [index, width, routes.length, restingWidth, x, pillWidth]);
  const pill = useAnimatedStyle(() => ({
    width: pillWidth.value,
    transform: [{ translateX: direction * (x.value - pillWidth.value / 2) }],
  }));
  return <View style={dock.wrap} pointerEvents="box-none">
    <Squircle accessibilityRole="tablist" accessibilityLabel="Quick navigation" testID="nav-dock" onLayout={event => setWidth(event.nativeEvent.layout.width)}
      style={[dock.root, { backgroundColor: color.surfaceRaised }, elevation.level2]}>
      {width ? <Animated.View pointerEvents="none" importantForAccessibility="no-hide-descendants" accessibilityElementsHidden
        style={[dock.pill, { height, top: (layout.navHeight - height) / 2 }, pill]}>
        <Squircle testID="nav-selection" style={{ flex: 1, borderRadius: indicatorRadius, backgroundColor: color.primary }} />
      </Animated.View> : null}
      {routes.map(route => {
        const selected = route.key === current;
        const tintColor = selected ? color.onPrimary : color.text2;
        return <Pressable key={route.key} testID={`nav-${route.key}`} accessibilityRole="tab" accessibilityLabel={route.label}
          accessibilityState={{ selected, ...(route.key === 'more' ? { expanded: moreOpen } : {}) }} onPress={() => onPress(route.key)}
          style={({ pressed }) => [dock.item, pressed && dock.pressed]}>
          <Icon name={route.icon} tintColor={tintColor} />
          {labels && labelWidth > 0 ? <Text numberOfLines={1} adjustsFontSizeToFit minimumFontScale={0.7}
            maxFontSizeMultiplier={1.4} style={[type.labelS, dock.label, { color: tintColor, width: labelWidth }, selected && dock.labelActive]}>
            {route.label}
          </Text> : null}
        </Pressable>;
      })}
    </Squircle>
  </View>;
}

const dock = StyleSheet.create({
  wrap: { paddingHorizontal: dockGeometry.inset, paddingTop: 4, paddingBottom: dockGeometry.inset },
  root: { height: layout.navHeight, borderRadius: dockGeometry.radius, flexDirection: 'row' },
  pill: { position: 'absolute', start: 0 },
  item: { flex: 1, minHeight: 64, alignItems: 'center', justifyContent: 'center', gap: 4 },
  label: { textAlign: 'center' },
  labelActive: { fontFamily: 'Inter_700Bold' },
  pressed: { opacity: 0.7 },
});
