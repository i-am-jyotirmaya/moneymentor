import { createSpeechActivity } from "../src/workspace/speech-activity";

const sampleRate = 16_000;
const frame = (value: number) => new Int16Array(sampleRate / 10).fill(value).buffer;

test("short pauses stay open and sustained silence after speech ends capture", () => {
  const activity = createSpeechActivity();
  expect(activity(frame(100), sampleRate).level).toBeLessThan(0.1);
  for (let i = 0; i < 4; i++) expect(activity(frame(1200), sampleRate).ended).toBe(false);
  for (let i = 0; i < 10; i++) expect(activity(frame(100), sampleRate).ended).toBe(false);
  expect(activity(frame(1400), sampleRate).level).toBeGreaterThan(0.3);
  for (let i = 0; i < 14; i++) expect(activity(frame(100), sampleRate).ended).toBe(false);
  expect(activity(frame(100), sampleRate).ended).toBe(true);
});

test("an isolated loud sound does not count as speech and listening times out", () => {
  const activity = createSpeechActivity();
  expect(activity(frame(2000), sampleRate).ended).toBe(false);
  for (let i = 0; i < 70; i++) expect(activity(frame(100), sampleRate).ended).toBe(false);
  let result = { ended: false };
  for (let i = 0; i < 10; i++) result = activity(frame(100), sampleRate);
  expect(result.ended).toBe(true);
});
