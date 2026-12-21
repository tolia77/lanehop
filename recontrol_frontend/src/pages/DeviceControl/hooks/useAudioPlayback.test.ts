import { act, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("src/utils/logger", () => ({
  frontendLogger: { log: vi.fn(), timing: vi.fn() },
}));

import { useAudioPlayback } from "./useAudioPlayback";
import {
  asAudio,
  CONNECTED,
  makeFakeAudio,
  makeOptions,
  type HarnessProps,
} from "./__tests__/audioTestUtils";

afterEach(() => {
  vi.restoreAllMocks();
});

function setup(el = makeFakeAudio(), props: HarnessProps = CONNECTED) {
  const opts = makeOptions(el);
  const hook = renderHook((p: HarnessProps) => useAudioPlayback(opts.build(p)), {
    initialProps: props,
  });
  return { el, ...opts, ...hook };
}

describe("useAudioPlayback — control flow", () => {
  it("(a) starts disabled and sends nothing on mount", () => {
    const { result, send } = setup();
    expect(result.current.enabled).toBe(false);
    expect(result.current.indicator).toEqual({ state: "off" });
    expect(send).not.toHaveBeenCalled();
  });

  it("(b) toggle on resets the status, calls play() before sending audio.start", async () => {
    const { result, send, el, resetAudioStatus } = setup();

    act(() => {
      result.current.toggle();
    });
    await act(async () => {});

    expect(resetAudioStatus).toHaveBeenCalledTimes(1);
    expect(el.play).toHaveBeenCalledTimes(1);
    expect(send).toHaveBeenCalledWith("audio.start");
    expect(resetAudioStatus.mock.invocationCallOrder[0]).toBeLessThan(
      el.play.mock.invocationCallOrder[0],
    );
    expect(el.play.mock.invocationCallOrder[0]).toBeLessThan(send.mock.invocationCallOrder[0]);
    expect(result.current.enabled).toBe(true);
    expect(result.current.indicator.state).toBe("starting");
  });

  it("(c) NotAllowedError from play() → blocked, disabled, audio.stop sent; next click clears", async () => {
    let reject = true;
    const el = makeFakeAudio(() =>
      reject ? Promise.reject(new DOMException("blocked", "NotAllowedError")) : Promise.resolve(),
    );
    const { result, send } = setup(el);

    act(() => {
      result.current.toggle();
    });
    await act(async () => {});

    expect(result.current.enabled).toBe(false);
    expect(send).toHaveBeenLastCalledWith("audio.stop");
    expect(result.current.indicator).toEqual({ state: "failed", reasonKey: "blocked" });

    reject = false;
    act(() => {
      result.current.toggle();
    });
    await act(async () => {});

    expect(result.current.enabled).toBe(true);
    expect(send).toHaveBeenLastCalledWith("audio.start");
    expect(result.current.indicator.state).toBe("starting");
  });

  it("(d) AbortError from play() is ignored", async () => {
    const el = makeFakeAudio(() => Promise.reject(new DOMException("aborted", "AbortError")));
    const { result, send } = setup(el);

    act(() => {
      result.current.toggle();
    });
    await act(async () => {});

    expect(result.current.enabled).toBe(true);
    expect(send).toHaveBeenCalledTimes(1);
    expect(send).toHaveBeenCalledWith("audio.start");
  });

  it("(e) toggle off sends audio.stop and returns to off", async () => {
    const { result, send } = setup();
    act(() => {
      result.current.toggle();
    });
    await act(async () => {});
    act(() => {
      result.current.toggle();
    });

    expect(send).toHaveBeenLastCalledWith("audio.stop");
    expect(result.current.enabled).toBe(false);
    expect(result.current.indicator).toEqual({ state: "off" });
  });

  it("(e) toggle off silences locally at once (pause), before the desktop stop lands", async () => {
    const { result, send, el } = setup();
    act(() => {
      result.current.toggle();
    });
    await act(async () => {});
    el.play.mockClear();

    act(() => {
      result.current.toggle();
    });

    expect(el.pause).toHaveBeenCalledTimes(1);
    expect(el.pause.mock.invocationCallOrder[0]).toBeLessThan(
      send.mock.invocationCallOrder[send.mock.invocationCallOrder.length - 1],
    );
    expect(el.srcObject).not.toBeNull(); // stream kept, so re-enabling resumes live

    act(() => {
      result.current.toggle();
    });
    await act(async () => {});
    expect(el.play).toHaveBeenCalledTimes(1);
  });

  it("(f) volume and mute touch only .volume/.muted", async () => {
    const { result, el } = setup();
    act(() => {
      result.current.toggle();
    });
    await act(async () => {});
    const playCalls = el.play.mock.calls.length;
    const srcWrites = el.srcObjectWrites;

    act(() => {
      result.current.setVolume(0.4);
    });
    expect(el.volume).toBe(0.4);
    expect(result.current.volume).toBe(0.4);

    act(() => {
      result.current.toggleMute();
    });
    expect(el.muted).toBe(true);
    expect(result.current.muted).toBe(true);
    act(() => {
      result.current.toggleMute();
    });
    expect(el.muted).toBe(false);
    expect(el.volume).toBe(0.4);

    act(() => {
      result.current.setVolume(1.7);
    });
    expect(el.volume).toBe(1);
    act(() => {
      result.current.setVolume(-1);
    });
    expect(el.volume).toBe(0);

    expect(el.play.mock.calls.length).toBe(playCalls);
    expect(el.pause).not.toHaveBeenCalled();
    expect(el.srcObjectWrites).toBe(srcWrites);
  });

  it("(f) unmuting at volume 0 restores volume 0.5", () => {
    const { result, el } = setup();
    act(() => {
      result.current.setVolume(0);
    });
    act(() => {
      result.current.toggleMute();
    });
    act(() => {
      result.current.toggleMute();
    });
    expect(result.current.muted).toBe(false);
    expect(result.current.volume).toBe(0.5);
    expect(el.volume).toBe(0.5);
  });

  it("(g) bindAudioNode delegates to setAudioNode and applies current prefs", () => {
    const { result, setAudioNode } = setup();
    act(() => {
      result.current.setVolume(0.3);
    });
    act(() => {
      result.current.toggleMute();
    });

    const next = makeFakeAudio();
    act(() => {
      result.current.bindAudioNode(asAudio(next));
    });

    expect(setAudioNode).toHaveBeenLastCalledWith(next);
    expect(next.volume).toBe(0.3);
    expect(next.muted).toBe(true);
  });

  it("bindAudioNode is a stable callback", () => {
    const { result, rerender } = setup();
    const first = result.current.bindAudioNode;
    act(() => {
      result.current.setVolume(0.2);
    });
    rerender(CONNECTED);
    expect(result.current.bindAudioNode).toBe(first);
  });
});
