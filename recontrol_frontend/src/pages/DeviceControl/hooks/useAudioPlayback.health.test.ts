import { act, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("src/utils/logger", () => ({
  frontendLogger: { log: vi.fn(), timing: vi.fn() },
}));

import { frontendLogger } from "src/utils/logger";
import { useAudioPlayback } from "./useAudioPlayback";
import { makeFakeAudio, makeOptions, type HarnessProps } from "./__tests__/audioTestUtils";

const CAPTURING: HarnessProps = {
  connectionState: "connected",
  audioStatus: { state: "capturing" },
};

type Stat = Record<string, unknown>;

function setup(props: HarnessProps = CAPTURING) {
  const stat: Stat = { type: "inbound-rtp", kind: "audio", packetsReceived: 0 };
  const getStats = vi.fn(async () => new Map<string, Stat>([["RTCInboundRTPAudioStream_1", stat]]));
  const opts = makeOptions(makeFakeAudio());
  opts.pcRef.current = { getStats } as unknown as RTCPeerConnection;
  const hook = renderHook((p: HarnessProps) => useAudioPlayback(opts.build(p)), {
    initialProps: props,
  });
  return { stat, getStats, ...opts, ...hook };
}

async function tick(ms: number) {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms);
  });
}

async function enable(result: { current: ReturnType<typeof useAudioPlayback> }) {
  act(() => {
    result.current.toggle();
  });
  await act(async () => {});
}

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(0);
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe("useAudioPlayback — health polling", () => {
  it("does not poll while disabled", async () => {
    const { getStats } = setup();
    await tick(3000);
    expect(getStats).not.toHaveBeenCalled();
  });

  it("does not poll while not connected, even with intent on", async () => {
    const { getStats, result, rerender } = setup();
    await enable(result);
    rerender({ ...CAPTURING, connectionState: "reconnecting" });
    getStats.mockClear();
    await tick(3000);
    expect(getStats).not.toHaveBeenCalled();
  });

  it("polls once per AUDIO_STATS_POLL_MS while on", async () => {
    const { getStats, result } = setup();
    await enable(result);
    await tick(1000);
    expect(getStats).toHaveBeenCalledTimes(1);
    await tick(2000);
    expect(getStats).toHaveBeenCalledTimes(3);
  });

  it("rising packets with audible level → live", async () => {
    const { stat, result } = setup();
    await enable(result);
    stat.packetsReceived = 50;
    stat.audioLevel = 0.25;
    await tick(1000);
    expect(result.current.indicator).toEqual({ state: "live" });
  });

  it("level at zero for SOUND_HOLD_MS → silent", async () => {
    const { stat, result } = setup();
    await enable(result);
    stat.packetsReceived = 50;
    stat.audioLevel = 0.25;
    await tick(1000); // sound at t=1000
    expect(result.current.indicator.state).toBe("live");

    stat.audioLevel = 0;
    for (let i = 0; i < 2; i++) {
      stat.packetsReceived = (stat.packetsReceived as number) + 50;
      await tick(1000);
    }
    expect(result.current.indicator.state).toBe("live"); // t=3000, 2 s since sound

    stat.packetsReceived = (stat.packetsReceived as number) + 50;
    await tick(1000); // t=4000, 3 s since sound
    expect(result.current.indicator).toEqual({ state: "silent" });
  });

  it("frozen packet counter for STALL_MS → failed / stalled", async () => {
    const { stat, result } = setup();
    await enable(result);
    stat.packetsReceived = 50;
    stat.audioLevel = 0.25;
    await tick(1000); // last change at t=1000
    await tick(4000); // t=5000
    expect(result.current.indicator.state).not.toBe("failed");
    await tick(1000); // t=6000
    expect(result.current.indicator).toEqual({ state: "failed", reasonKey: "stalled" });
  });

  it("a counter that goes down (new peer connection) counts as a change", async () => {
    const { stat, result } = setup();
    await enable(result);
    stat.packetsReceived = 500;
    stat.audioLevel = 0.25;
    await tick(1000);
    await tick(3000); // frozen at 500 until t=4000
    stat.packetsReceived = 3; // reset by a new PC
    await tick(1000); // change seen at t=5000
    await tick(3000); // t=8000: frozen 3 s only
    expect(result.current.indicator.state).not.toBe("failed");
  });

  it("derives the level from totalAudioEnergy when audioLevel is missing", async () => {
    const { stat, result } = setup();
    await enable(result);
    stat.packetsReceived = 50;
    stat.totalAudioEnergy = 0;
    stat.totalSamplesDuration = 0;
    await tick(1000);
    stat.packetsReceived = 100;
    stat.totalAudioEnergy = 0.0625; // rms 0.25 over 1 s
    stat.totalSamplesDuration = 1;
    await tick(1000);
    expect(result.current.indicator).toEqual({ state: "live" });

    // Quiet second: no added energy → silent once the hold window passes.
    for (let i = 0; i < 3; i++) {
      stat.packetsReceived = (stat.packetsReceived as number) + 50;
      stat.totalSamplesDuration = (stat.totalSamplesDuration as number) + 1;
      await tick(1000);
    }
    expect(result.current.indicator).toEqual({ state: "silent" });
  });

  it("no level fields at all → live (sound unknown, never failed)", async () => {
    const { stat, result } = setup();
    await enable(result);
    for (let i = 1; i <= 4; i++) {
      stat.packetsReceived = i * 50;
      await tick(1000);
    }
    expect(result.current.indicator).toEqual({ state: "live" });
  });

  it("swallows getStats rejections and never logs to the console", async () => {
    const log = vi.spyOn(console, "log");
    const warn = vi.spyOn(console, "warn");
    const error = vi.spyOn(console, "error");
    const { getStats, result } = setup();
    getStats.mockRejectedValue(new Error("pc closed"));
    await enable(result);
    await tick(3000);
    expect(getStats).toHaveBeenCalled();
    expect(result.current.enabled).toBe(true);
    expect(log).not.toHaveBeenCalled();
    expect(warn).not.toHaveBeenCalled();
    expect(error).not.toHaveBeenCalled();
  });

  // --- Phase 48 (R48-04): audio health stays out of the reconnect path ---

  it("a stalled stream is reported but never stops audio or the session", async () => {
    const { stat, result, send } = setup();
    await enable(result);
    send.mockClear();
    stat.packetsReceived = 50;
    await tick(1000);

    await tick(10 * 60_000); // counter frozen for 10 minutes

    expect(result.current.indicator).toEqual({ state: "failed", reasonKey: "stalled" });
    expect(result.current.enabled).toBe(true);
    expect(send).not.toHaveBeenCalled();
  });

  it("a silent but healthy stream stays silent for 10 minutes, never failed", async () => {
    const { stat, result } = setup();
    await enable(result);
    for (let i = 0; i < 600; i++) {
      stat.packetsReceived = (stat.packetsReceived as number) + 50;
      stat.audioLevel = 0;
      await tick(1000);
      expect(result.current.indicator.state).not.toBe("failed");
    }
    expect(result.current.indicator).toEqual({ state: "silent" });
  });

  // --- Phase 48 (R48-09): jitter telemetry once a minute ---

  function jitterCalls() {
    return vi
      .mocked(frontendLogger.timing)
      .mock.calls.filter(([area, event]) => area === "audio" && event === "jitter");
  }

  it("logs audio jitter once per 60 s with deltas, and never while off", async () => {
    vi.mocked(frontendLogger.timing).mockClear();
    const { stat, result } = setup();
    await tick(120_000);
    expect(jitterCalls()).toHaveLength(0);

    await enable(result);
    let n = 0;
    const advance = async (seconds: number) => {
      for (let i = 0; i < seconds; i++) {
        n++;
        stat.packetsReceived = n * 50;
        stat.audioLevel = 0.2;
        stat.jitterBufferDelay = n * 4.8; // 0.08 s per emitted 960-sample frame → 80 ms
        stat.jitterBufferEmittedCount = n * 60;
        stat.concealedSamples = n * 480; // 1 % of 48000 received per second
        stat.totalSamplesReceived = n * 48000;
        await tick(1000);
      }
    };

    await advance(59);
    expect(jitterCalls()).toHaveLength(0);
    await advance(2);
    expect(jitterCalls()).toHaveLength(1);
    expect(jitterCalls()[0][2]).toEqual({ avgDelayMs: 80, concealedPct: 1 });

    await advance(60);
    expect(jitterCalls()).toHaveLength(2);

    act(() => {
      result.current.toggle();
    });
    await tick(120_000);
    expect(jitterCalls()).toHaveLength(2);
  });
});
