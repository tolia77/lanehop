import { useCallback, useRef } from "react";
import type React from "react";
import { frontendLogger } from "src/utils/logger";
import type { AudioStatus, CapabilityStatus, DisplayStatus } from "src/pages/DeviceControl/types";

/**
 * Handles incoming WebRTC signaling messages (webrtc.answer, webrtc.ice_candidate).
 * Internal to useWebRtc. Takes the pcRef owned by usePeerConnection so it
 * operates on the live RTCPeerConnection without needing to own it.
 */

interface UseWebRtcSignalingOptions {
  pcRef: React.RefObject<RTCPeerConnection | null>;
  /** Receives desktop audio capture status (`webrtc.audio_status`). */
  onAudioStatus?: (status: AudioStatus) => void;
  /** Receives whether the device's screen and input work (`webrtc.display_status`). */
  onDisplayStatus?: (status: DisplayStatus) => void;
  /** Receives whether the device's clipboard works (`webrtc.clipboard_status`). */
  onClipboardStatus?: (status: CapabilityStatus) => void;
}

const AUDIO_STATES: ReadonlyArray<AudioStatus["state"]> = ["off", "capturing", "unavailable"];

/** Validates a `webrtc.audio_status` payload; unknown states become unavailable/error. */
function parseAudioStatus(payload: Record<string, unknown>): AudioStatus {
  const state = payload.state;
  if (typeof state !== "string" || !AUDIO_STATES.includes(state as AudioStatus["state"])) {
    return { state: "unavailable", reason: "error" };
  }
  if (state === "unavailable") {
    const reason = typeof payload.reason === "string" ? payload.reason : "error";
    return { state, reason };
  }
  return { state: state as AudioStatus["state"] };
}

/** Validates one capability status; null when unreadable. */
function parseCapabilityStatus(value: unknown): CapabilityStatus | null {
  if (!value || typeof value !== "object") return null;
  const { state, reason } = value as Record<string, unknown>;
  if (state === "available") return { state };
  if (state === "unavailable") {
    return { state, reason: typeof reason === "string" ? reason : "error" };
  }
  return null;
}

/** Validates a `webrtc.display_status` payload; null when either part is unreadable. */
function parseDisplayStatus(payload: Record<string, unknown>): DisplayStatus | null {
  const screen = parseCapabilityStatus(payload.screen);
  const input = parseCapabilityStatus(payload.input);
  return screen && input ? { screen, input } : null;
}

export interface UseWebRtcSignalingReturn {
  handleSignalingMessage: (
    command: string,
    payload: Record<string, unknown>,
  ) => void;
}

export function useWebRtcSignaling({
  pcRef,
  onAudioStatus,
  onDisplayStatus,
  onClipboardStatus,
}: UseWebRtcSignalingOptions): UseWebRtcSignalingReturn {
  // Latest callback via ref so handleSignalingMessage can keep its stable identity.
  const onAudioStatusRef = useRef(onAudioStatus);
  onAudioStatusRef.current = onAudioStatus;
  const onDisplayStatusRef = useRef(onDisplayStatus);
  onDisplayStatusRef.current = onDisplayStatus;
  const onClipboardStatusRef = useRef(onClipboardStatus);
  onClipboardStatusRef.current = onClipboardStatus;

  // Remote ICE candidates can arrive BEFORE the remote description is set (the
  // desktop trickles a local candidate ~60ms before it sends the answer, and
  // the slow ~1.49s offer handling widens the window). Calling addIceCandidate
  // with a null remoteDescription throws "InvalidStateError: The remote
  // description was null". Buffer candidates until setRemoteDescription(answer)
  // resolves, then flush them — mirroring the desktop's own ICE-candidate
  // buffering.
  const pendingCandidatesRef = useRef<RTCIceCandidateInit[]>([]);

  const handleSignalingMessage = useCallback(
    (command: string, payload: Record<string, unknown>) => {
      // Audio status is session state, not peer-connection state: handle it even
      // when no RTCPeerConnection exists (e.g. it arrives during a reconnect).
      if (command === "webrtc.audio_status") {
        const status = parseAudioStatus(payload);
        frontendLogger.log('info', 'webrtc', 'audio_status', { state: status.state, reason: status.reason });
        onAudioStatusRef.current?.(status);
        return;
      }

      // Also session state: it is sent before the answer and must survive a failed connection.
      if (command === "webrtc.display_status") {
        const status = parseDisplayStatus(payload);
        if (!status) {
          frontendLogger.log('warn', 'webrtc', 'display_status_unreadable', {});
          return;
        }
        frontendLogger.log('info', 'webrtc', 'display_status', {
          screen: status.screen.reason ?? status.screen.state,
          input: status.input.reason ?? status.input.state,
        });
        onDisplayStatusRef.current?.(status);
        return;
      }

      // Session state as well: it arrives before the clipboard channel opens.
      if (command === "webrtc.clipboard_status") {
        const status = parseCapabilityStatus(payload);
        if (!status) {
          frontendLogger.log('warn', 'webrtc', 'clipboard_status_unreadable', {});
          return;
        }
        frontendLogger.log('info', 'webrtc', 'clipboard_status', { state: status.reason ?? status.state });
        onClipboardStatusRef.current?.(status);
        return;
      }

      const pc = pcRef.current;
      if (!pc) return;

      // Log command name + safe structural ICE fields only (no SDP body, no raw candidate string).
      frontendLogger.log('info', 'webrtc', command, {
        sdpMid: payload.sdpMid as string | undefined,
        sdpMLineIndex: payload.sdpMLineIndex as number | undefined,
      });

      if (command === "webrtc.answer") {
        // Only an offerer awaiting an answer can accept one. A duplicate answer
        // (e.g. a desktop client that dispatched the same offer twice) arrives
        // when signalingState is already "stable"; applying it throws
        // InvalidStateError, which previously killed the whole connection and
        // left the session retrying forever. Ignore it instead — the first
        // answer already established the session.
        if (pc.signalingState !== "have-local-offer") {
          frontendLogger.log("info", "webrtc", "answer_ignored_wrong_state", {
            signalingState: pc.signalingState,
          });
          return;
        }

        const sdp = payload.sdp as string;
        pc.setRemoteDescription(new RTCSessionDescription({ type: "answer", sdp }))
          .then(() => {
            // Remote description is applied — flush any candidates that arrived first.
            const pending = pendingCandidatesRef.current;
            pendingCandidatesRef.current = [];
            for (const init of pending) {
              pc.addIceCandidate(new RTCIceCandidate(init)).catch((err) => {
                console.error("[webrtc] buffered addIceCandidate failed:", err);
                frontendLogger.log('error', 'webrtc', 'ice_candidate_flush_failed', { err: String(err) });
              });
            }
          })
          .catch((err) => {
            console.error("[webrtc] setRemoteDescription failed:", err);
            frontendLogger.log('error', 'webrtc', `${command}_failed`, { err: String(err) });
          });
      } else if (command === "webrtc.ice_candidate") {
        // SIPSorcery (desktop) emits the bare candidate-attribute WITHOUT the
        // spec-required "candidate:" prefix (e.g. "122548911 1 udp ... typ
        // host"). Chrome rejects the prefix-less form with `OperationError:
        // Error processing ICE candidate`, so every trickled remote candidate
        // would be dropped — the connection only survives when the answer SDP
        // happens to carry a usable inline candidate (LAN), and fails off-LAN.
        // Normalize by prepending the prefix.
        const rawCandidate = payload.candidate as string;
        const candidate =
          rawCandidate && !rawCandidate.startsWith("candidate:")
            ? `candidate:${rawCandidate}`
            : rawCandidate;
        const sdpMid = (payload.sdpMid as string) || "0";
        const sdpMLineIndex = (payload.sdpMLineIndex as number) || 0;
        const init: RTCIceCandidateInit = { candidate, sdpMid, sdpMLineIndex };

        // Apply immediately only once the remote description exists; otherwise buffer.
        if (pc.remoteDescription) {
          pc.addIceCandidate(new RTCIceCandidate(init)).catch((err) => {
            console.error("[webrtc] addIceCandidate failed:", err);
            frontendLogger.log('error', 'webrtc', `${command}_failed`, { err: String(err) });
          });
        } else {
          pendingCandidatesRef.current.push(init);
          frontendLogger.log('info', 'webrtc', 'ice_candidate_buffered', { sdpMid, sdpMLineIndex });
        }
      }
    },
    // pcRef and pendingCandidatesRef are ref objects — stable; empty deps is correct
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [],
  );

  return { handleSignalingMessage };
}
