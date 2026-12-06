const START_HOLD_SECONDS = 0.18;
const PAUSE_SECONDS = 1.5;
const WAIT_FOR_SPEECH_SECONDS = 8;

export function createSpeechActivity() {
  let noise = 0.0015;
  let heardSpeech = false;
  let onset = 0;
  let quiet = 0;
  let elapsed = 0;

  return (data: ArrayBuffer, sampleRate: number) => {
    const samples = new Int16Array(data);
    if (!samples.length || sampleRate <= 0) return { level: 0, ended: false };

    let energy = 0;
    for (const sample of samples) energy += (sample / 32768) ** 2;
    const rms = Math.sqrt(energy / samples.length);
    const duration = samples.length / sampleRate;
    const threshold = heardSpeech ? Math.max(0.004, noise * 2.1) : Math.max(0.006, noise * 3);
    elapsed += duration;

    if (rms >= threshold) {
      quiet = 0;
      onset += duration;
      if (onset >= START_HOLD_SECONDS) heardSpeech = true;
    } else {
      onset = 0;
      quiet += duration;
      noise += (Math.min(rms, 0.012) - noise) * Math.min(1, duration * 1.5);
    }

    return {
      level: Math.max(0, Math.min(1, Math.log10(1 + Math.max(0, rms - noise) * 90))),
      ended: heardSpeech ? quiet >= PAUSE_SECONDS : elapsed >= WAIT_FOR_SPEECH_SECONDS,
    };
  };
}
