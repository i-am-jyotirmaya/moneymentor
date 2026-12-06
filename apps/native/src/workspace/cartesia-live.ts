export const CARTESIA_SAMPLE_RATE = 16_000;
const MAX_WAIT_MS = 8_000;
const IDLE_TIMEOUT_MS = 30_000;

type SessionCredentials = { token: string; version: string };
type TranscriptEvent = { type: 'transcript'; text: string; is_final?: boolean };

export function openCartesiaTranscription(
  { token, version }: SessionCredentials,
  onTranscript: (transcript: string) => void,
  onFailure: (error: Error) => void,
) {
  const params = new URLSearchParams({
    access_token: token,
    cartesia_version: version,
    model: 'ink-2',
    encoding: 'pcm_s16le',
    sample_rate: String(CARTESIA_SAMPLE_RATE),
  });
  const socket = new WebSocket(`wss://api.cartesia.ai/stt/websocket?${params}`);
  const finalized: string[] = [];
  let partial = '';
  let pending: { resolve: (text: string) => void; reject: (error: Error) => void } | undefined;
  let closed = false;
  let active = false;
  let idleTimer: ReturnType<typeof setTimeout> | undefined;
  let finishTimer: ReturnType<typeof setTimeout> | undefined;
  let cancelConnect: (() => void) | undefined;

  const ready = new Promise<void>((resolve, reject) => {
    const timer = setTimeout(() => fail(new Error('Cartesia took too long to connect.')), MAX_WAIT_MS);
    cancelConnect = () => {
      clearTimeout(timer);
      reject(new Error('Could not connect to Cartesia.'));
    };
    socket.onopen = () => {
      if (closed) return;
      clearTimeout(timer);
      waitForNextRecording();
      cancelConnect = undefined;
      resolve();
    };
  });

  function waitForNextRecording() {
    clearTimeout(idleTimer);
    idleTimer = setTimeout(close, IDLE_TIMEOUT_MS);
  }

  function close() {
    if (closed) return;
    closed = true;
    cancelConnect?.();
    clearTimeout(finishTimer);
    clearTimeout(idleTimer);
    socket.close();
  }

  function fail(error: Error) {
    if (closed) return;
    const connecting = !!cancelConnect;
    close();
    if (pending) pending.reject(error);
    else if (!connecting && active) onFailure(error);
  }

  socket.onmessage = ({ data }) => {
    if (closed || typeof data !== 'string') return;
    let event: { type?: string };
    try { event = JSON.parse(data); }
    catch { fail(new Error('Cartesia returned an invalid response.')); return; }
    if (event?.type === 'transcript' && active) {
      const { text, is_final } = event as TranscriptEvent;
      if (typeof text !== 'string') return;
      if (is_final) {
        if (text) finalized.push(text);
        partial = '';
      } else {
        partial = text;
      }
      onTranscript((finalized.join('') + partial).trim().slice(0, 4000));
    } else if (event?.type === 'flush_done' && pending) {
      const { resolve } = pending;
      pending = undefined;
      active = false;
      clearTimeout(finishTimer);
      waitForNextRecording();
      resolve(finalized.join('').trim().slice(0, 4000));
    } else if (event?.type === 'error') {
      fail(new Error('Cartesia could not transcribe this recording.'));
    }
  };
  socket.onerror = () => fail(new Error('The connection to Cartesia failed.'));
  socket.onclose = () => fail(new Error('Cartesia disconnected before transcription finished.'));

  return {
    ready,
    get available() { return !closed && !active && socket.readyState === WebSocket.OPEN; },
    begin() {
      if (!this.available) return false;
      clearTimeout(idleTimer);
      finalized.length = 0;
      partial = '';
      active = true;
      return true;
    },
    send(buffer: ArrayBuffer) {
      if (closed || !active || pending || socket.readyState !== WebSocket.OPEN) return;
      try { socket.send(buffer); }
      catch { fail(new Error('Could not stream microphone audio to Cartesia.')); }
    },
    finish() {
      return new Promise<string>((resolve, reject) => {
        if (closed || !active || pending || socket.readyState !== WebSocket.OPEN) {
          reject(new Error('Cartesia is no longer connected.'));
          return;
        }
        pending = { resolve, reject };
        finishTimer = setTimeout(() => fail(new Error('Cartesia took too long to finish transcription.')), MAX_WAIT_MS);
        try { socket.send('finalize'); }
        catch { fail(new Error('Could not finish live transcription.')); }
      });
    },
    cancel() {
      close();
      pending?.reject(new Error('Transcription cancelled.'));
    },
  };
}
