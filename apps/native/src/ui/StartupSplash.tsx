import { useEffect } from "react";
import { Platform, StyleSheet, useColorScheme, View } from "react-native";
import Animated, { Easing, useAnimatedStyle, useReducedMotion, useSharedValue, withSequence, withTiming } from "react-native-reanimated";
import { scheduleOnRN } from "react-native-worklets";
import { timing } from "./motion";
import { darkTheme, lightTheme } from "./theme";

// Match the visible paths in the Android splash vector and the 200 pt iOS artwork.
// Native views let both pieces paint on the first frame, before any PNGs decode.
const radius = Platform.OS === "android" ? 80 : 58;
const gap = Platform.OS === "android" ? 12 : 8;
const close = { ...timing("fast"), easing: Easing.bezier(0.42, 0, 0.58, 1) };
const release = { ...timing("base"), easing: Easing.bezier(0.22, 1, 0.36, 1.35) };

export function StartupSplash({ onFinish }: { onFinish: () => void }) {
  const dark = useColorScheme() === "dark";
  const { bg, primary, markSlice } = (dark ? darkTheme : lightTheme).color;
  const reduced = useReducedMotion();
  const tuck = useSharedValue(0);

  useEffect(() => {
    if (reduced) {
      onFinish();
      return;
    }
    // Match the native launch image, close the pie, then spring back to the original artwork.
    tuck.set(withSequence(
      withTiming(1, close),
      withTiming(0, release, finished => {
        if (finished) scheduleOnRN(onFinish);
      }),
    ));
  }, [onFinish, reduced, tuck]);

  const markStyle = useAnimatedStyle(() => {
    const offset = gap * tuck.value / 2;
    return {
      transform: [
        { scale: 1 - 0.16 * tuck.value }, { rotate: `${-18 * tuck.value}deg` },
        { translateX: offset }, { translateY: -offset },
      ],
    };
  });
  const sliceStyle = useAnimatedStyle(() => ({
    transform: [{ translateX: -gap * tuck.value }, { translateY: gap * tuck.value }],
  }));

  return (
    <View testID="startup-splash" accessible accessibilityLabel="Loading Spndrr" accessibilityRole="progressbar"
      accessibilityState={{ busy: true }} style={[StyleSheet.absoluteFill, styles.screen, { backgroundColor: bg }]}>
      <Animated.View style={[styles.mark, markStyle]}>
        <View style={[styles.disc, { backgroundColor: primary }]}>
          <View style={[styles.quarter, { backgroundColor: bg }]} />
        </View>
        <Animated.View style={[styles.quarter, styles.slice, { backgroundColor: markSlice }, sliceStyle]} />
      </Animated.View>
    </View>
  );
}

const styles = StyleSheet.create({
  screen: { alignItems: "center", justifyContent: "center" },
  mark: { direction: "ltr", width: 2 * radius + gap, height: 2 * radius + gap },
  disc: { marginTop: gap, width: 2 * radius, height: 2 * radius, borderRadius: radius },
  quarter: { width: radius, height: radius, alignSelf: "flex-end" },
  slice: { position: "absolute", top: 0, borderTopEndRadius: radius },
});
