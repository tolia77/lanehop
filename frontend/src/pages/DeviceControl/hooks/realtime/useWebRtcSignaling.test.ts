/**
 * Tests for useWebRtcSignaling — answer application, candidate buffering,
 * SIPSorcery prefix normalization, null-pc guard, and rejection handling.
 *
 * The hook is injected with a pcRef pointing to an RtcStub; no real
 * RTCPeerConnection is needed. WebRTC globals are installed for the
 * RTCSessionDescription / RTCIceCandidate constructors that the hook calls.
 */

import { renderHook, act, cleanup } from "@testing-library/react";
import {
  afterEach,
  beforeEach,
  describe,
  expect,
  it,
  vi,
} from "vitest";
import { useRef } from "react";
import {
  makeRtcStub,
  installRtcGlobals,
  restoreRtcGlobals,
  type RtcStub,
} from "./__tests__/rtcStub";

// -----------------------------------------------------------------------
// Module mocks
// -----------------------------------------------------------------------

vi.mock("src/utils/logger", () => ({
  frontendLogger: {
    log: vi.fn(),
    timing: vi.fn(),
  },
}));

import { useWebRtcSignaling } from "./useWebRtcSignaling";

// -----------------------------------------------------------------------
// Helpers
// -----------------------------------------------------------------------

/**
 * Render the hook with a pcRef pointing to the given stub.
 * Returns the hook result and the stub for driving events.
 */
function setup(stub: RtcStub | null = makeRtcStub()) {
  let hook: ReturnType<typeof renderHook<ReturnType<typeof useWebRtcSignaling>, unknown>>;

  if (stub === null) {
    // null pc: pcRef.current is null from the start
    hook = renderHook(() => {
      const pcRef = useRef<RTCPeerConnection | null>(null);
      return useWebRtcSignaling({ pcRef });
    });
  } else {
    hook = renderHook(() => {
      const pcRef = useRef<RTCPeerConnection | null>(stub as unknown as RTCPeerConnection);
      return useWebRtcSignaling({ pcRef });
    });
  }

  return { hook, stub };
}

// -----------------------------------------------------------------------
// Suite
// -----------------------------------------------------------------------

describe("useWebRtcSignaling", () => {
  beforeEach(() => {
    installRtcGlobals();
  });

  afterEach(() => {
    cleanup();
    vi.restoreAllMocks();
    restoreRtcGlobals();
  });

  // ---------------------------------------------------------------------
  // 1. applies remote description on webrtc.answer
  // ---------------------------------------------------------------------
  it("applies remote desc on webrtc.answer", async () => {
    const stub = makeRtcStub();
    const { hook } = setup(stub);

    await act(async () => {
      hook.result.current.handleSignalingMessage("webrtc.answer", {
        sdp: "v=0\r\n...",
      });
      await Promise.resolve();
    });

    expect(stub.setRemoteDescription).toHaveBeenCalledTimes(1);
    const arg = stub.setRemoteDescription.mock.calls[0][0] as {
      type: string;
      sdp: string;
    };
    expect(arg.type).toBe("answer");
    expect(arg.sdp).toBe("v=0\r\n...");
  });

  // ---------------------------------------------------------------------
  // 1b. ignores a DUPLICATE answer instead of poisoning the connection
  //
  // Regression: a desktop client with two attached MessageReceived handlers
  // dispatched one webrtc.offer twice and sent two answers. The browser applied
  // the first (signalingState -> "stable") and threw InvalidStateError on the
  // second, killing the session into an endless reconnect loop.
  // ---------------------------------------------------------------------
  it("ignores a duplicate webrtc.answer once signalingState is stable", async () => {
    const stub = makeRtcStub();
    const { hook } = setup(stub);

    // First answer: pc is awaiting one, so it applies.
    await act(async () => {
      hook.result.current.handleSignalingMessage("webrtc.answer", {
        sdp: "v=0\r\nfirst",
      });
      await Promise.resolve();
    });
    expect(stub.setRemoteDescription).toHaveBeenCalledTimes(1);

    // The applied answer moves a real pc to "stable".
    stub.signalingState = "stable";

    // Second (duplicate) answer must be dropped, not applied.
    await act(async () => {
      hook.result.current.handleSignalingMessage("webrtc.answer", {
        sdp: "v=0\r\nsecond",
      });
      await Promise.resolve();
    });

    expect(stub.setRemoteDescription).toHaveBeenCalledTimes(1);
  });

  // ---------------------------------------------------------------------
  // 2. buffers a candidate that arrives before remote desc
  // ---------------------------------------------------------------------
  it("buffers a candidate that arrives before remote desc", async () => {
    const stub = makeRtcStub();
    // remoteDescription is null (default)
    const { hook } = setup(stub);

    await act(async () => {
      hook.result.current.handleSignalingMessage("webrtc.ice_candidate", {
        candidate: "candidate:123 1 udp 2122260223 192.168.1.1 60000 typ host",
        sdpMid: "0",
        sdpMLineIndex: 0,
      });
      await Promise.resolve();
    });

    // NOT applied immediately — remoteDescription is null
    expect(stub.addIceCandidate).not.toHaveBeenCalled();
  });

  // ---------------------------------------------------------------------
  // 3. flushes buffered candidates after answer resolves
  // ---------------------------------------------------------------------
  it("flushes buffered candidates after answer resolves", async () => {
    const stub = makeRtcStub();
    // remoteDescription starts null → candidates buffered
    const { hook } = setup(stub);

    // Send two candidates before the answer
    await act(async () => {
      hook.result.current.handleSignalingMessage("webrtc.ice_candidate", {
        candidate: "candidate:111 1 udp 2122260223 10.0.0.1 50001 typ host",
        sdpMid: "0",
        sdpMLineIndex: 0,
      });
      hook.result.current.handleSignalingMessage("webrtc.ice_candidate", {
        candidate: "candidate:222 1 udp 2122260223 10.0.0.2 50002 typ host",
        sdpMid: "1",
        sdpMLineIndex: 1,
      });
      await Promise.resolve();
    });

    expect(stub.addIceCandidate).not.toHaveBeenCalled();

    // Now send the answer — setRemoteDescription resolves, triggering flush
    await act(async () => {
      hook.result.current.handleSignalingMessage("webrtc.answer", {
        sdp: "v=0\r\n...",
      });
      // Wait for setRemoteDescription's promise + flush loop
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(stub.addIceCandidate).toHaveBeenCalledTimes(2);
  });

  // ---------------------------------------------------------------------
  // 4. normalizes a prefix-less SIPSorcery candidate
  // ---------------------------------------------------------------------
  it("normalizes a prefix-less SIPSorcery candidate", async () => {
    const stub = makeRtcStub();
    // Set remoteDescription so the candidate is applied immediately
    stub.remoteDescription = { type: "answer", sdp: "" } as RTCSessionDescription;
    const { hook } = setup(stub);

    const rawWithoutPrefix =
      "122548911 1 udp 2122260223 192.168.1.100 56789 typ host generation 0 ufrag abc network-id 1";

    await act(async () => {
      hook.result.current.handleSignalingMessage("webrtc.ice_candidate", {
        candidate: rawWithoutPrefix,
        sdpMid: "0",
        sdpMLineIndex: 0,
      });
      await Promise.resolve();
    });

    expect(stub.addIceCandidate).toHaveBeenCalledTimes(1);
    const receivedInit = stub.addIceCandidate.mock.calls[0][0] as {
      candidate: string;
    };
    // Must have been prefixed with "candidate:"
    expect(receivedInit.candidate).toMatch(/^candidate:/);
    expect(receivedInit.candidate).toBe(`candidate:${rawWithoutPrefix}`);
  });

  // ---------------------------------------------------------------------
  // 5. passes a prefixed candidate through unchanged
  // ---------------------------------------------------------------------
  it("passes a prefixed candidate through unchanged", async () => {
    const stub = makeRtcStub();
    stub.remoteDescription = { type: "answer", sdp: "" } as RTCSessionDescription;
    const { hook } = setup(stub);

    const alreadyPrefixed =
      "candidate:122548911 1 udp 2122260223 192.168.1.100 56789 typ host";

    await act(async () => {
      hook.result.current.handleSignalingMessage("webrtc.ice_candidate", {
        candidate: alreadyPrefixed,
        sdpMid: "0",
        sdpMLineIndex: 0,
      });
      await Promise.resolve();
    });

    const receivedInit = stub.addIceCandidate.mock.calls[0][0] as {
      candidate: string;
    };
    expect(receivedInit.candidate).toBe(alreadyPrefixed);
  });

  // ---------------------------------------------------------------------
  // 6. early-returns on null pc (no throw)
  // ---------------------------------------------------------------------
  it("early-returns on null pc without throwing", () => {
    const { hook } = setup(null);

    expect(() => {
      act(() => {
        hook.result.current.handleSignalingMessage("webrtc.answer", {
          sdp: "v=0\r\n...",
        });
      });
    }).not.toThrow();
  });

  // ---------------------------------------------------------------------
  // 7. catches addIceCandidate rejection (no unhandled rejection)
  // ---------------------------------------------------------------------
  it("catches addIceCandidate rejection without throwing", async () => {
    const stub = makeRtcStub();
    stub.remoteDescription = { type: "answer", sdp: "" } as RTCSessionDescription;
    // Make addIceCandidate reject
    stub.addIceCandidate.mockRejectedValueOnce(
      new Error("OperationError: Error processing ICE candidate"),
    );
    const { hook } = setup(stub);

    // Should not throw or produce an unhandled rejection
    await act(async () => {
      hook.result.current.handleSignalingMessage("webrtc.ice_candidate", {
        candidate: "candidate:123 1 udp 2122260223 10.0.0.1 50001 typ host",
        sdpMid: "0",
        sdpMLineIndex: 0,
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    // addIceCandidate was called and rejected; no unhandled rejection surfaced
    expect(stub.addIceCandidate).toHaveBeenCalledTimes(1);
  });

  describe("webrtc.audio_status", () => {
    function setupWithStatus(withPc: boolean) {
      const onAudioStatus = vi.fn();
      const stub = makeRtcStub();
      const hook = renderHook(() => {
        const pcRef = useRef<RTCPeerConnection | null>(
          withPc ? (stub as unknown as RTCPeerConnection) : null,
        );
        return useWebRtcSignaling({ pcRef, onAudioStatus });
      });
      return { hook, stub, onAudioStatus };
    }

    it.each([
      [{ state: "capturing" }, { state: "capturing" }],
      [
        { state: "unavailable", reason: "no_device" },
        { state: "unavailable", reason: "no_device" },
      ],
      [{ state: "off" }, { state: "off" }],
    ])("forwards %j to onAudioStatus", (payload, expected) => {
      const { hook, onAudioStatus } = setupWithStatus(true);

      act(() => {
        hook.result.current.handleSignalingMessage("webrtc.audio_status", payload);
      });

      expect(onAudioStatus).toHaveBeenCalledWith(expected);
    });

    it("normalises an unknown state to unavailable/error", () => {
      const { hook, onAudioStatus } = setupWithStatus(true);

      act(() => {
        hook.result.current.handleSignalingMessage("webrtc.audio_status", {
          state: "exploded",
        });
      });

      expect(onAudioStatus).toHaveBeenCalledWith({
        state: "unavailable",
        reason: "error",
      });
    });

    it("is handled even when there is no peer connection", () => {
      const { hook, onAudioStatus } = setupWithStatus(false);

      act(() => {
        hook.result.current.handleSignalingMessage("webrtc.audio_status", {
          state: "unavailable",
          reason: "not_supported",
        });
      });

      expect(onAudioStatus).toHaveBeenCalledWith({
        state: "unavailable",
        reason: "not_supported",
      });
    });

    it("does not touch the peer connection", () => {
      const { hook, stub } = setupWithStatus(true);

      act(() => {
        hook.result.current.handleSignalingMessage("webrtc.audio_status", {
          state: "capturing",
        });
      });

      expect(stub.setRemoteDescription).not.toHaveBeenCalled();
      expect(stub.addIceCandidate).not.toHaveBeenCalled();
    });
  });

  // ---------------------------------------------------------------------
  // webrtc.display_status
  // ---------------------------------------------------------------------
  it.each([
    [
      "both parts",
      { screen: { state: "available" }, input: { state: "unavailable", reason: "no_display" } },
      { screen: { state: "available" }, input: { state: "unavailable", reason: "no_display" } },
    ],
    [
      "a missing reason",
      { screen: { state: "unavailable" }, input: { state: "available" } },
      { screen: { state: "unavailable", reason: "error" }, input: { state: "available" } },
    ],
  ])("passes on display status with %s, without a peer connection", (_name, payload, expected) => {
    const onDisplayStatus = vi.fn();
    const { result } = renderHook(() =>
      useWebRtcSignaling({ pcRef: { current: null }, onDisplayStatus }),
    );

    act(() => result.current.handleSignalingMessage("webrtc.display_status", payload));

    expect(onDisplayStatus).toHaveBeenCalledExactlyOnceWith(expected);
  });

  it.each([
    ["empty", {}],
    ["half", { screen: { state: "available" } }],
    ["unknown state", { screen: { state: "dim" }, input: { state: "available" } }],
    ["wrong types", { screen: "available", input: null }],
  ])("ignores an unreadable display status: %s", (_name, payload) => {
    const onDisplayStatus = vi.fn();
    const { result } = renderHook(() =>
      useWebRtcSignaling({ pcRef: { current: null }, onDisplayStatus }),
    );

    act(() => result.current.handleSignalingMessage("webrtc.display_status", payload));

    expect(onDisplayStatus).not.toHaveBeenCalled();
  });

  // ---------------------------------------------------------------------
  // webrtc.clipboard_status
  // ---------------------------------------------------------------------
  it.each([
    [{ state: "available" }, { state: "available" }],
    [
      { state: "unavailable", reason: "unsupported_session" },
      { state: "unavailable", reason: "unsupported_session" },
    ],
    [{ state: "unavailable" }, { state: "unavailable", reason: "error" }],
  ])("passes on clipboard status %j, without a peer connection", (payload, expected) => {
    const onClipboardStatus = vi.fn();
    const { result } = renderHook(() =>
      useWebRtcSignaling({ pcRef: { current: null }, onClipboardStatus }),
    );

    act(() => result.current.handleSignalingMessage("webrtc.clipboard_status", payload));

    expect(onClipboardStatus).toHaveBeenCalledExactlyOnceWith(expected);
  });

  it.each([[{}], [{ state: "dim" }], [{ state: 1, reason: "error" }]])(
    "ignores an unreadable clipboard status %j",
    (payload) => {
      const onClipboardStatus = vi.fn();
      const { result } = renderHook(() =>
        useWebRtcSignaling({ pcRef: { current: null }, onClipboardStatus }),
      );

      act(() => result.current.handleSignalingMessage("webrtc.clipboard_status", payload));

      expect(onClipboardStatus).not.toHaveBeenCalled();
    },
  );
});
