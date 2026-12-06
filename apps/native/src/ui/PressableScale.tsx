import type { ReactNode } from 'react';
import { Pressable, StyleSheet, type PressableProps, type StyleProp, type ViewStyle } from 'react-native';
import Animated, { useAnimatedStyle, useReducedMotion, useSharedValue, withSpring, withTiming } from 'react-native-reanimated';
import { withAlpha } from './color';
import { pressScale, spring, timing } from './motion';
import { useTheme } from './ThemeProvider';
import { Squircle } from './Squircle';
import type { Theme } from './theme';

export type PressLayer = 'primary' | 'on-primary' | 'none';

export function pressLayerColor(theme: Theme, layer: PressLayer) {
  if (layer === 'none') return 'transparent';
  if (layer === 'on-primary') return withAlpha(theme.color.onPrimary, 0.12);
  return withAlpha(theme.color.primary, theme.scheme === 'dark' ? 0.14 : 0.1);
}

export type PressableScaleProps = Omit<PressableProps, 'style' | 'children'> & {
  children?: ReactNode;
  style?: StyleProp<ViewStyle>;
  scaleTo?: 0.97 | 0.92;
  layer?: PressLayer;
  /** When supplied, only this content scales. */
  scaleContent?: ReactNode;
  contentStyle?: StyleProp<ViewStyle>;
  continuousCorners?: boolean;
  pressedBackground?: string;
  stateLayerStyle?: StyleProp<ViewStyle>;
};

export function PressableScale({
  children, style, scaleTo = pressScale, layer = 'primary', scaleContent, contentStyle,
  pressedBackground, stateLayerStyle, continuousCorners = false, onPressIn, onPressOut, ...props
}: PressableScaleProps) {
  const theme = useTheme();
  const reduced = useReducedMotion();
  const scale = useSharedValue(1);
  const opacity = useSharedValue(0);
  const transform = useAnimatedStyle(() => ({ transform: [{ scale: scale.value }] }));
  const overlay = useAnimatedStyle(() => ({ opacity: opacity.value }));
  const setPressed = (pressed: boolean) => {
    scale.set(reduced ? 1 : withSpring(pressed ? scaleTo : 1, spring.press));
    opacity.set(withTiming(pressed ? 1 : 0, timing('instant')));
  };
  const usesContentProps = contentStyle !== undefined || scaleContent !== undefined ||
    pressedBackground !== undefined || stateLayerStyle !== undefined;
  const visualStyle = usesContentProps ? contentStyle : style;
  const surfaceStyle = [{ justifyContent: 'center' as const }, visualStyle];
  const surfaceTransform = scaleContent === undefined && transform;
  const stateStyle = [
    StyleSheet.absoluteFill,
    { borderRadius: StyleSheet.flatten(visualStyle)?.borderRadius },
    stateLayerStyle,
    overlay,
  ];

  const content = <>
    {pressedBackground && <Animated.View pointerEvents="none" style={[stateStyle, { backgroundColor: pressedBackground }]} />}
    {scaleContent !== undefined && <Animated.View style={transform}>{scaleContent}</Animated.View>}
    {children}
    {layer !== 'none' && <Animated.View pointerEvents="none" style={[
      stateStyle, { backgroundColor: pressLayerColor(theme, layer) },
    ]} />}
  </>;

  // Center the visual content in the touch target without growing it to the scroll viewport.
  return (
    <Pressable
      {...props}
      style={(usesContentProps || !style) ? [{ minWidth: 48, minHeight: 48, justifyContent: 'center' }, style] : undefined}
      onPressIn={event => { setPressed(true); onPressIn?.(event); }}
      onPressOut={event => { setPressed(false); onPressOut?.(event); }}
    >
      {continuousCorners ? (
        <Animated.View style={surfaceTransform}>
          <Squircle style={[surfaceStyle, { overflow: 'hidden' }]}>{content}</Squircle>
        </Animated.View>
      ) : (
        <Animated.View style={[surfaceStyle, surfaceTransform, !usesContentProps && style && { overflow: 'hidden' }]}>
          {content}
        </Animated.View>
      )}
    </Pressable>
  );
}
