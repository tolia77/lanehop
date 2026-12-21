import { useEffect } from "react";
import { act, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("src/utils/logger", () => ({
  frontendLogger: { log: vi.fn(), timing: vi.fn() },
}));

import { useAudioPlayback } from "./useAudioPlayback";
import { CONNECTED, makeFakeAudio, makeOptions, type HarnessProps } from "./__tests__/audioTestUtils";

afterEach(() => {
  vi.restoreAllMocks();
});

function setup(props: HarnessProps = CONNECTED) {
  const el = makeFakeAudio();
  const opts = makeOptions(el);
  const hook = renderHook((p: HarnessProps) => useAudioPlayback(opts.build(p)), {
    initialProps: props,
  });
  return { el, ...opts, ...hook };
}

async function enable(result: { current: ReturnType<typeof useAudioPlayback> }) {
  act(() => {
    result.current.toggle();
  });
  await act(async () => {});
}

describe("useAudioPlayback — lifecycle", () => {
  it("(a) reconnect keeps intent, re-sends audio.start, replays, keeps volume", async () => {
    const { result, rerender, send, el } = setup();
    await enable(result);
    act(() => {
      result.current.setVolume(0.4);
    });
    send.mockClear();
    el.play.mockClear();

    rerender({ ...CONNECTED, connectionState: "reconnecting" });
    expect(send).not.toHaveBeenCalled();
    rerender(CONNECTED);
    await act(async () => {});

    expect(send).toHaveBeenCalledWith("audio.start");
    expect(el.play).toHaveBeenCalledTimes(1);
    expect(result.current.enabled).toBe(true);
    expect(result.current.volume).toBe(0.4);
    expect(el.volume).toBe(0.4);
  });

  it("(a) a connected transition with intent off sends nothing", () => {
    const { rerender, send } = setup({ ...CONNECTED, connectionState: "connecting" });
    rerender(CONNECTED);
    expect(send).not.toHaveBeenCalled();
  });

  it("(b) going idle (Stop) clears intent without sending audio.stop", async () => {
    const { result, rerender, send } = setup();
    await enable(result);
    send.mockClear();

    rerender({ ...CONNECTED, connectionState: "idle" });

    expect(result.current.enabled).toBe(false);
    expect(send).not.toHaveBeenCalled();
  });

  it("(c) unmount with intent on sends audio.stop before an earlier-declared effect cleanup", async () => {
    const events: string[] = [];
    const el = makeFakeAudio();
    const opts = makeOptions(el);
    opts.send.mockImplementation((c) => {
      events.push(c);
    });

    const { result, unmount } = renderHook(() => {
      // Mirrors DeviceControl: useDeviceSocket (whose useEffect cleanup
      // unsubscribes) is declared before the audio hook.
      useEffect(() => () => {
        events.push("socket-unsubscribed");
      }, []);
      return useAudioPlayback(opts.build(CONNECTED));
    });
    await enable(result);

    unmount();

    expect(events).toEqual(["audio.start", "audio.stop", "socket-unsubscribed"]);
    expect(el.pause).toHaveBeenCalled();
    expect(el.srcObject).toBeNull();
  });

  it("(d) unmount with intent off sends nothing", () => {
    const { unmount, send } = setup();
    unmount();
    expect(send).not.toHaveBeenCalled();
  });

  it("(e) pagehide with intent on sends audio.stop; the listener is removed on unmount", async () => {
    const { result, send, unmount } = setup();
    await enable(result);
    send.mockClear();

    window.dispatchEvent(new Event("pagehide"));
    expect(send).toHaveBeenCalledWith("audio.stop");

    unmount();
    send.mockClear();
    window.dispatchEvent(new Event("pagehide"));
    expect(send).not.toHaveBeenCalled();
  });

  it("(e) pagehide with intent off sends nothing", () => {
    const { send } = setup();
    window.dispatchEvent(new Event("pagehide"));
    expect(send).not.toHaveBeenCalled();
  });

  it("(f) beforeFreshStart sends audio.stop only when intent is off", async () => {
    const { result, send } = setup({ ...CONNECTED, connectionState: "idle" });
    act(() => {
      result.current.beforeFreshStart();
    });
    expect(send).toHaveBeenCalledWith("audio.stop");

    const on = setup();
    await enable(on.result);
    on.send.mockClear();
    act(() => {
      on.result.current.beforeFreshStart();
    });
    expect(on.send).not.toHaveBeenCalled();
  });
});
