import FastSquircle, { type FastSquircleViewProps } from 'react-native-fast-squircle';

export function Squircle(props: FastSquircleViewProps) {
  return <FastSquircle cornerSmoothing={1} {...props} />;
}
