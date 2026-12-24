import { act, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { InputRouter } from "src/pages/DeviceControl/services/input/InputRouter";
import { makeRtcStub } from "./__tests__/rtcStub";
import { useDataChannels } from "./useDataChannels";

const move = { command: "mouse.move", payload: { X: 1, Y: 2 } };

function setup(failing?: string) {
  const relay = vi.fn(() => true);
  const router = new InputRouter({ relay, onAnswer: () => {} });
  const { result } = renderHook(() => useDataChannels(router));
  const pc = makeRtcStub();
  const create = pc.createDataChannel;
  pc.createDataChannel = (label) => {
    if (label === failing) throw new Error("no channel");
    return create(label);
  };
  act(() => result.current.setupDataChannels(pc as never));
  return { result, pc, router, relay };
}

describe("useDataChannels", () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("gives the router the input channel until the cleanup", () => {
    const { result, pc, router, relay } = setup();
    act(() => {
      pc.channels.input.emitOpen();
      pc.channels.input.emitMessage({ command: "input.ready" });
    });
    router.send(move);
    expect(pc.channels.input.send).toHaveBeenCalledOnce();

    act(() => result.current.cleanupDataChannels());
    router.send(move);
    expect(pc.channels.input.send).toHaveBeenCalledOnce();
    expect(relay).toHaveBeenCalledExactlyOnceWith(move);
  });

  it("keeps files and clipboard when the input channel cannot be created", () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const { result, pc, router, relay } = setup("input");
    act(() => {
      pc.channels["files-ctl"].emitOpen();
      pc.channels.clipboard.emitOpen();
    });

    expect(result.current.filesCtlOpen).toBe(true);
    expect(result.current.clipboardCtlOpen).toBe(true);
    router.send(move);
    expect(relay).toHaveBeenCalledOnce();
  });

  it("keeps the input channel when another one cannot be created", () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    expect(setup("files-ctl").pc.channels.input).toBeDefined();
  });
});
