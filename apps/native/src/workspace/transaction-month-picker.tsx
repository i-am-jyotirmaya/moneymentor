import { useState } from 'react';
import { Pressable, Text, View } from 'react-native';
import { formatMonthKey } from '../lib/format';
import { Icon } from '../ui';
import { Sheet } from '../ui/Sheet';
import { useTheme } from '../ui/ThemeProvider';
import { monthRange } from './transaction-months';

type Props = {
  open: boolean; selected: string; first: string; current: string;
  onClose: () => void; onSelect: (month: string) => void;
};

export function TransactionMonthPicker({ open, selected, first, current, onClose, onSelect }: Props) {
  return <Sheet open={open} onClose={onClose} title="Transaction month" snap="half" testID="transaction-month-picker">
    <MonthGrid key={selected} selected={selected} first={first} current={current} onSelect={onSelect} />
  </Sheet>;
}

function MonthGrid({ selected, first, current, onSelect }: Pick<Props, 'selected' | 'first' | 'current' | 'onSelect'>) {
  const { color, type, radius, fontScale } = useTheme();
  const range = monthRange(first, current);
  const [year, setYear] = useState(Number(selected.slice(0, 4)));
  const [choosingYear, setChoosingYear] = useState(false);
  const multiple = range.years.length > 1;
  const options = choosingYear ? range.years.map(String) : range.months(year);
  const step = (delta: number) => {
    const disabled = !range.years.includes(year + delta);
    return <Pressable accessibilityRole="button" accessibilityLabel={delta < 0 ? 'Previous year' : 'Next year'}
      accessibilityState={{ disabled }} disabled={disabled} onPress={() => setYear(year + delta)}
      style={{ height: 48, width: 48, justifyContent: 'center', alignItems: 'center', opacity: disabled ? 0.3 : 1 }}>
      <Icon name={delta < 0 ? { android: 'chevron_left', ios: 'chevron.left' } : { android: 'chevron_right', ios: 'chevron.right' }}
        color={color.text} size={18} />
    </Pressable>;
  };
  return <View style={{ paddingHorizontal: 20, paddingBottom: 16, gap: 10 }}>
    <View style={{ flexDirection: 'row', justifyContent: 'center', alignItems: 'center' }}>
      {multiple && !choosingYear ? step(-1) : null}
      {multiple ? <Pressable accessibilityRole="button" accessibilityLabel={choosingYear ? 'Back to months' : `Choose year, ${year}`}
        onPress={() => setChoosingYear(!choosingYear)}
        style={{ flex: 1, minHeight: 48, flexDirection: 'row', justifyContent: 'center', alignItems: 'center', gap: 6 }}>
        <Text style={[type.title, { color: color.text }]}>{choosingYear ? 'Choose year' : year}</Text>
        <Icon name={choosingYear ? { android: 'expand_less', ios: 'chevron.up' } : { android: 'expand_more', ios: 'chevron.down' }}
          color={color.text2} size={14} />
      </Pressable> : <Text style={[type.label, { color: color.text2, flex: 1 }]}>{year}</Text>}
      {multiple && !choosingYear ? step(1) : null}
    </View>
    <View style={{ flexDirection: 'row', flexWrap: 'wrap', rowGap: 10, justifyContent: 'flex-start', columnGap: '2%' }}>
      {options.map(value => {
        const active = choosingYear ? value === String(year) : value === selected;
        const label = choosingYear ? value : formatMonthKey(value);
        return <Pressable key={value} testID={`transaction-month-${value}`} accessibilityRole="button"
          accessibilityState={{ selected: active }} accessibilityLabel={label}
          onPress={() => {
            if (choosingYear) { setYear(Number(value)); setChoosingYear(false); }
            else onSelect(value);
          }}
          style={({ pressed }) => ({ minHeight: 50, width: fontScale > 1.5 ? '49%' : '32%', borderRadius: radius.m,
            justifyContent: 'center', alignItems: 'center', paddingVertical: 10,
            backgroundColor: active ? color.primary : color.surfaceSunken, opacity: pressed ? 0.7 : 1 })}>
          <Text style={[type.label, { color: active ? color.onPrimary : color.text }]}>{choosingYear ? value : label.slice(0, 3)}</Text>
        </Pressable>;
      })}
    </View>
    {selected !== current || year !== Number(current.slice(0, 4)) ? <Pressable accessibilityRole="button"
      onPress={() => onSelect(current)} style={{ minHeight: 46, justifyContent: 'center', alignItems: 'center' }}>
      <Text style={[type.label, { color: color.primaryText }]}>This month</Text>
    </Pressable> : null}
  </View>;
}
