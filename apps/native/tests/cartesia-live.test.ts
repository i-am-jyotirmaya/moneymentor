import { openCartesiaTranscription } from "../src/workspace/cartesia-live";

class TestSocket {
  static readonly OPEN = 1;
  static current: TestSocket;
  readyState = TestSocket.OPEN;
  onopen?: () => void;
  onmessage?: (event: { data: string }) => void;
  send = jest.fn();
  close = jest.fn();
  constructor() { TestSocket.current = this; }
  emit(event: object) { this.onmessage?.({ data: JSON.stringify(event) }); }
}

const originalWebSocket = global.WebSocket;
beforeEach(() => { global.WebSocket = TestSocket as unknown as typeof WebSocket; });
afterEach(() => { global.WebSocket = originalWebSocket; });

test("shows live deltas and returns the finalized text once Cartesia is done", async () => {
  const onTranscript = jest.fn();
  const onFailure = jest.fn();
  const session = openCartesiaTranscription({ token: "test", version: "2026-08-14" }, onTranscript, onFailure);
  const socket = TestSocket.current;
  socket.onopen?.();
  await session.ready;
  expect(session.begin()).toBe(true);
  const pcm = new ArrayBuffer(3200);
  session.send(pcm);
  expect(socket.send).toHaveBeenCalledWith(pcm);

  socket.emit({ type: "transcript", text: "Where did I", is_final: true });
  socket.emit({ type: "transcript", text: " spend", is_final: false });
  expect(onTranscript).toHaveBeenLastCalledWith("Where did I spend");

  const result = session.finish();
  expect(socket.send).toHaveBeenLastCalledWith("finalize");
  socket.emit({ type: "transcript", text: " spend last month", is_final: true });
  socket.emit({ type: "transcript", text: "?", is_final: true });
  socket.emit({ type: "flush_done" });
  await expect(result).resolves.toBe("Where did I spend last month?");
  expect(socket.close).not.toHaveBeenCalled();
  expect(session.available).toBe(true);
  expect(session.begin()).toBe(true);
  socket.emit({ type: "transcript", text: "New message", is_final: true });
  expect(onTranscript).toHaveBeenLastCalledWith("New message");
  const next = session.finish();
  socket.emit({ type: "flush_done" });
  await expect(next).resolves.toBe("New message");
  session.cancel();
  expect(onFailure).not.toHaveBeenCalled();
});

test("cancelling a session stops a pending transcript from being submitted", async () => {
  const session = openCartesiaTranscription({ token: "test", version: "2026-08-14" }, jest.fn(), jest.fn());
  const socket = TestSocket.current;
  socket.onopen?.();
  await session.ready;
  expect(session.begin()).toBe(true);
  const result = session.finish();
  session.cancel();
  socket.emit({ type: "flush_done" });
  await expect(result).rejects.toThrow("Transcription cancelled.");
  expect(socket.close).toHaveBeenCalledTimes(1);
});


test("expires an idle socket and does not report an idle connection drop as a recording error", async () => {
  jest.useFakeTimers();
  try {
    const onFailure = jest.fn();
    const session = openCartesiaTranscription({ token: "test", version: "2026-08-14" }, jest.fn(), onFailure);
    const socket = TestSocket.current;
    socket.onopen?.();
    await session.ready;
    jest.advanceTimersByTime(29_999);
    expect(session.available).toBe(true);
    jest.advanceTimersByTime(1);
    expect(session.available).toBe(false);
    expect(socket.close).toHaveBeenCalledTimes(1);
    expect(onFailure).not.toHaveBeenCalled();
  } finally {
    jest.useRealTimers();
  }
});
