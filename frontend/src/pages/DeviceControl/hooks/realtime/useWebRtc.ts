import { useCallback, useState } from "react";
import type React from "react";
import type { AudioStatus, CapabilityStatus, DisplayStatus } from "src/pages/DeviceControl/types";
import { FilesChannelClient } from "src/pages/DeviceControl/services/files/FilesChannelClient";
import { FilesDataChannel } from "src/pages/DeviceControl/services/files/FilesDataChannel";
import { ClipboardLoopGate } from "src/pages/DeviceControl/services/clipboard/clipboardLoopGate";
import type { InputRouter } from "src/pages/DeviceControl/services/input/InputRouter";
import { useDataChannels } from "./useDataChannels";
import { usePeerConnection, type UsePeerConnectionReturn } from "./usePeerConnection";
import { useWebRtcSignaling } from "./useWebRtcSignaling";

export type WebRtcConnectionState =
  | "idle"
  | "connecting"
  | "connected"
  | "reconnecting"
  | "failed";

interface UseWebRtcOptions {
  sendMessage: (command: string, payload: Record<string, unknown>) => void;
  /** Gets the `input` data channel of every connection. */
  inputRouter: InputRouter;
}

export interface UseWebRtcReturn {
  // --- Peer connection lifecycle (usePeerConnection) ---
  videoRef: React.RefObject<HTMLVideoElement | null>;
  setVideoNode: (node: HTMLVideoElement | null) => void;
  audioRef: React.RefObject<HTMLAudioElement | null>;
  setAudioNode: (node: HTMLAudioElement | null) => void;
  pcRef: React.RefObject<RTCPeerConnection | null>;
  startWebRtc: () => void;
  stopWebRtc: () => void;
  retryWebRtc: () => void;
  connectionState: WebRtcConnectionState;
  hasReceivedFrame: boolean;
  /**
   * Ref (not state) so stats-channel ticks don't trigger root re-renders.
   * useStreamStats reads this inside its 2s polling interval.
   */
  desktopStatsRef: UsePeerConnectionReturn["desktopStatsRef"];
  /**
   * Desktop audio capture status from `webrtc.audio_status`. "off" until the
   * desktop reports otherwise, and reset to "off" when the stream is stopped.
   */
  audioStatus: AudioStatus;
  /**
   * Sets audioStatus back to "off". Called when the operator enables audio so a
   * stale status from an earlier attempt (e.g. "unavailable") can't be shown as
   * the result of the new one (Phase 47 R47-10).
   */
  resetAudioStatus: () => void;
  /**
   * Whether the device's screen and input work, from `webrtc.display_status`.
   * Null until the desktop reports it (older ones never do), and again after the
   * stream is started, retried or stopped.
   */
  displayStatus: DisplayStatus | null;
  /**
   * Whether the device's clipboard works, from `webrtc.clipboard_status`. Null under the same
   * conditions as displayStatus.
   */
  clipboardStatus: CapabilityStatus | null;
  // --- Signaling (useWebRtcSignaling) ---
  handleSignalingMessage: (
    command: string,
    payload: Record<string, unknown>,
  ) => void;
  // --- Data channels — files + clipboard (useDataChannels) ---
  filesCtlRef: React.RefObject<RTCDataChannel | null>;
  filesDataRef: React.RefObject<RTCDataChannel | null>;
  filesClientRef: React.RefObject<FilesChannelClient | null>;
  /**
   * Live ref to the FilesDataChannel WRAPPER (not the raw RTCDataChannel).
   * runDownload reads this so it can call registerDownload /
   * unregisterDownload on the chunk router.
   */
  filesDataChannelRef: React.RefObject<FilesDataChannel | null>;
  filesCtlOpen: boolean;
  clipboardCtlRef: React.RefObject<RTCDataChannel | null>;
  clipboardOriginIdRef: React.RefObject<string | null>;
  clipboardLoopGate: ClipboardLoopGate;
  lastRemoteApplyTimeRef: React.MutableRefObject<number>;
  /**
   * Mirrors the clipboard RTCDataChannel readyState as React state so consumers
   * (useClipboardSync) can re-run effects when the channel actually opens. The
   * 'open' event fires AFTER pc.connectionState transitions to 'connected', so
   * a connectionState-only effect would miss the transition.
   */
  clipboardCtlOpen: boolean;
}

/**
 * Composer hook: composes usePeerConnection, useWebRtcSignaling, and
 * useDataChannels internally and returns a flat UseWebRtcReturn surface.
 * Consumers (useFilesChannel, useClipboardSync, useStreamStats, DeviceControl).
 *
 * Internal split:
 * - usePeerConnection: peer lifecycle, reconnect, video, stats
 * - useWebRtcSignaling: handleSignalingMessage
 * - useDataChannels: files + clipboard + input data-channel setup
 */
const AUDIO_OFF: AudioStatus = { state: "off" };

export function useWebRtc({ sendMessage, inputRouter }: UseWebRtcOptions): UseWebRtcReturn {
  // Data channels owned by useDataChannels; provides setup/cleanup callbacks
  // for usePeerConnection to call during createPeerConnection / cleanupPeerConnection.
  const dataChannels = useDataChannels(inputRouter);

  // Peer connection lifecycle; calls setupDataChannels(pc) before createOffer
  // and cleanupDataChannels() before pc.close().
  const peer = usePeerConnection({
    sendMessage,
    setupDataChannels: dataChannels.setupDataChannels,
    cleanupDataChannels: dataChannels.cleanupDataChannels,
  });

  const [audioStatus, setAudioStatus] = useState<AudioStatus>(AUDIO_OFF);
  const [displayStatus, setDisplayStatus] = useState<DisplayStatus | null>(null);
  const [clipboardStatus, setClipboardStatus] = useState<CapabilityStatus | null>(null);

  // Signaling handler; shares the same pcRef as usePeerConnection.
  const signaling = useWebRtcSignaling({
    pcRef: peer.pcRef,
    onAudioStatus: setAudioStatus,
    onDisplayStatus: setDisplayStatus,
    onClipboardStatus: setClipboardStatus,
  });

  const {
    startWebRtc: startPeer,
    stopWebRtc: stopPeer,
    retryWebRtc: retryPeer,
  } = peer;

  // The desktop reports both again on every offer. Until then an old report may be wrong.
  const forgetCapabilities = useCallback(() => {
    setDisplayStatus(null);
    setClipboardStatus(null);
  }, []);

  const startWebRtc = useCallback(() => {
    forgetCapabilities();
    startPeer();
  }, [forgetCapabilities, startPeer]);

  const retryWebRtc = useCallback(() => {
    forgetCapabilities();
    retryPeer();
  }, [forgetCapabilities, retryPeer]);

  // Leaving the stream ends the audio session too (the desktop also clears it on webrtc.stop).
  const stopWebRtc = useCallback(() => {
    stopPeer();
    setAudioStatus(AUDIO_OFF);
    forgetCapabilities();
  }, [stopPeer, forgetCapabilities]);

  const resetAudioStatus = useCallback(() => setAudioStatus(AUDIO_OFF), []);

  return {
    // --- Peer connection lifecycle (usePeerConnection) ---
    videoRef: peer.videoRef,
    setVideoNode: peer.setVideoNode,
    audioRef: peer.audioRef,
    setAudioNode: peer.setAudioNode,
    pcRef: peer.pcRef,
    startWebRtc,
    stopWebRtc,
    retryWebRtc,
    connectionState: peer.connectionState,
    hasReceivedFrame: peer.hasReceivedFrame,
    desktopStatsRef: peer.desktopStatsRef,
    audioStatus,
    resetAudioStatus,
    displayStatus,
    clipboardStatus,
    // --- Signaling (useWebRtcSignaling) ---
    handleSignalingMessage: signaling.handleSignalingMessage,
    // --- Data channels — files + clipboard (useDataChannels) ---
    filesCtlRef: dataChannels.filesCtlRef,
    filesDataRef: dataChannels.filesDataRef,
    filesClientRef: dataChannels.filesClientRef,
    filesDataChannelRef: dataChannels.filesDataChannelRef,
    filesCtlOpen: dataChannels.filesCtlOpen,
    // clipboardCtlRef is the internal clipboardRef (alias preserved)
    clipboardCtlRef: dataChannels.clipboardRef,
    clipboardOriginIdRef: dataChannels.clipboardOriginIdRef,
    clipboardLoopGate: dataChannels.clipboardLoopGateRef.current,
    lastRemoteApplyTimeRef: dataChannels.lastRemoteApplyTimeRef,
    clipboardCtlOpen: dataChannels.clipboardCtlOpen,
  };
}
