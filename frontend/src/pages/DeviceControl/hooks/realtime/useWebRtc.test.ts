/**
 * Smoke test for useWebRtc (composer hook).
 *
 * The composer's value lives in the leaf-hook tests (usePeerConnection,
 * useWebRtcSignaling). This test only verifies that the flat surface
 * returned by useWebRtc contains the keys documented in UseWebRtcReturn.
 * Internal sub-hook wiring is intentionally NOT asserted here.
 */

import { renderHook, act, cleanup } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { installRtcGlobals, restoreRtcGlobals } from "./__tests__/rtcStub";

// -----------------------------------------------------------------------
// Module mocks — required because sub-hooks call these modules
// -----------------------------------------------------------------------

vi.mock("src/services/backend/turnService", () => ({
  turnService: {
    getCredentials: vi.fn(() =>
      Promise.resolve({ ice_servers: [{ urls: "stun:stub.stun.test" }] }),
    ),
  },
}));

vi.mock("src/utils/logger", () => ({
  frontendLogger: {
    log: vi.fn(),
    timing: vi.fn(),
  },
}));

import { InputRouter } from "src/pages/DeviceControl/services/input/InputRouter";
import { useWebRtc } from "./useWebRtc";

const inputRouter = new InputRouter({ relay: () => true, onAnswer: () => {} });

// -----------------------------------------------------------------------
// Suite
// -----------------------------------------------------------------------

describe("useWebRtc (composer smoke test)", () => {
  beforeEach(() => {
    installRtcGlobals();
  });

  afterEach(() => {
    act(() => {});
    cleanup();
    vi.restoreAllMocks();
    restoreRtcGlobals();
  });

  it("returns the flat surface with all expected keys", () => {
    const sendMessage = vi.fn();
    const { result } = renderHook(() => useWebRtc({ sendMessage, inputRouter }));

    const surface = result.current;

    // Peer connection lifecycle (usePeerConnection)
    expect(surface.startWebRtc).toBeTypeOf("function");
    expect(surface.stopWebRtc).toBeTypeOf("function");
    expect(surface.retryWebRtc).toBeTypeOf("function");
    expect(surface.connectionState).toBeDefined();
    expect(surface.hasReceivedFrame).toBeDefined();
    expect(surface.videoRef).toBeDefined();
    expect(surface.setVideoNode).toBeTypeOf("function");
    expect(surface.pcRef).toBeDefined();
    expect(surface.desktopStatsRef).toBeDefined();

    // Signaling (useWebRtcSignaling)
    expect(surface.handleSignalingMessage).toBeTypeOf("function");

    // Data channels (useDataChannels)
    expect(surface.filesCtlRef).toBeDefined();
    expect(surface.filesCtlOpen).toBeDefined();
    expect(surface.clipboardCtlOpen).toBeDefined();
  });

  it("starts with audio off and reflects webrtc.audio_status", () => {
    const { result } = renderHook(() => useWebRtc({ sendMessage: vi.fn(), inputRouter }));

    expect(result.current.audioStatus).toEqual({ state: "off" });

    act(() => {
      result.current.handleSignalingMessage("webrtc.audio_status", {
        state: "unavailable",
        reason: "no_device",
      });
    });

    expect(result.current.audioStatus).toEqual({
      state: "unavailable",
      reason: "no_device",
    });
  });

  it("resets audioStatus to off when the stream is stopped", () => {
    const { result } = renderHook(() => useWebRtc({ sendMessage: vi.fn(), inputRouter }));

    act(() => {
      result.current.handleSignalingMessage("webrtc.audio_status", { state: "capturing" });
    });
    expect(result.current.audioStatus).toEqual({ state: "capturing" });

    act(() => {
      result.current.stopWebRtc();
    });

    expect(result.current.audioStatus).toEqual({ state: "off" });
  });

  it.each(["startWebRtc", "retryWebRtc"] as const)(
    "%s forgets what the device reported before, and keeps its identity",
    (method) => {
      const sendMessage = vi.fn();
      const { result } = renderHook(() => useWebRtc({ sendMessage, inputRouter }));
      const before = result.current[method];
      act(() => {
        result.current.handleSignalingMessage("webrtc.display_status", {
          screen: { state: "unavailable", reason: "no_display" },
          input: { state: "unavailable", reason: "no_display" },
        });
        result.current.handleSignalingMessage("webrtc.clipboard_status", {
          state: "unavailable",
          reason: "error",
        });
      });
      expect(result.current.displayStatus).not.toBeNull();
      expect(result.current.clipboardStatus).not.toBeNull();

      act(() => result.current[method]());

      expect(result.current.displayStatus).toBeNull();
      expect(result.current.clipboardStatus).toBeNull();
      expect(result.current[method]).toBe(before);
    },
  );

  it("resetAudioStatus clears a stale desktop status back to off", () => {
    const { result } = renderHook(() => useWebRtc({ sendMessage: vi.fn(), inputRouter }));

    act(() => {
      result.current.handleSignalingMessage("webrtc.audio_status", {
        state: "unavailable",
        reason: "no_device",
      });
    });
    expect(result.current.audioStatus.state).toBe("unavailable");

    act(() => {
      result.current.resetAudioStatus();
    });

    expect(result.current.audioStatus).toEqual({ state: "off" });
  });
});
