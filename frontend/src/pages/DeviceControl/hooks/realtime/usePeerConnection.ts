import { useCallback, useEffect, useRef, useState } from "react";
import { turnService } from "src/services/backend/turnService";
import { frontendLogger } from "src/utils/logger";
import type React from "react";
import type { WebRtcConnectionState } from "./useWebRtc";

/**
 * Owns the WebRTC peer connection lifecycle: pcRef, videoRef/setVideoNode,
 * start/stop/retryWebRtc, connectionState, hasReceivedFrame, desktopStats,
 * and the reconnect/backoff state machine. Internal to useWebRtc.
 *
 * Receives setupDataChannels(pc) and cleanupDataChannels() from useDataChannels
 * via the options object (callback injection pattern). cleanupPeerConnection
 * calls cleanupDataChannels() BEFORE pc.close(): dc.close() from this side does
 * not propagate to SIPSorcery, so pc.close() drives teardown.
 */

interface UsePeerConnectionOptions {
  sendMessage: (command: string, payload: Record<string, unknown>) => void;
  setupDataChannels: (pc: RTCPeerConnection) => void;
  cleanupDataChannels: () => void;
}

export interface UsePeerConnectionReturn {
  pcRef: React.RefObject<RTCPeerConnection | null>;
  videoRef: React.RefObject<HTMLVideoElement | null>;
  setVideoNode: (node: HTMLVideoElement | null) => void;
  audioRef: React.RefObject<HTMLAudioElement | null>;
  setAudioNode: (node: HTMLAudioElement | null) => void;
  startWebRtc: () => void;
  stopWebRtc: () => void;
  retryWebRtc: () => void;
  connectionState: WebRtcConnectionState;
  hasReceivedFrame: boolean;
  /**
   * desktopStats stored as a ref (not state) so per-stats-tick updates from
   * the desktop data channel do NOT trigger React re-renders in the
   * DeviceControl subtree. useStreamStats reads this ref inside its 2s
   * polling interval — no React update cycle involved.
   */
  desktopStatsRef: React.RefObject<{
    framesSkipped: number;
    encoder?: string;
    seq?: number;
    rtpTs?: number;
    captureUs?: number;
    encodeUs?: number;
    fps?: number;
    nulls?: number;
    sentBytes?: number;
  } | null>;
}

// STUN-only fallback. Used if the backend's /turn_credentials endpoint is
// unreachable (network outage, Cloudflare API hiccup, dev env without TURN env
// vars). Same-LAN peers still connect via host candidates; cross-NAT peers
// behind symmetric NATs will fail without TURN, which matches pre-TURN behavior.
const FALLBACK_ICE_SERVERS: RTCIceServer[] = [
  { urls: "stun:stun.l.google.com:19302" },
];

const MAX_BACKOFF_MS = 8000;
const TOTAL_TIMEOUT_MS = 45000;
// Per-attempt watchdog: if the newly created pc never reaches "connected" within
// this window (e.g. peer is offline, so no remote description is ever set and no
// ICE/connectionstatechange events ever fire -> pc.connectionState stays "new"
// forever), re-enter attemptReconnect so the 45s budget check fires even without
// a connectionstatechange event. Armed inside createPeerConnection itself (see
// armWatchdog) so EVERY attempt is covered -- the very first attempt from
// startWebRtc/retryWebRtc, not just automatic retries from attemptReconnect's
// backoff. Stored in the same reconnectTimerRef slot so clearReconnectTimer /
// stopWebRtc / connected-branch already cover cleanup with no extra code.
const WATCHDOG_MS = 9000;

// Cache the in-flight or resolved TURN credentials fetch so that
// prefetchIceServers() (called at component mount) and createPeerConnection()
// (called when the user starts the stream) share a single network request.
// The cache lives for the module lifetime — one cache per browser tab.
let iceServersCache: RTCIceServer[] | null = null;
let iceServersFetchInFlight: Promise<RTCIceServer[]> | null = null;

async function fetchIceServers(): Promise<RTCIceServer[]> {
  if (iceServersCache) return iceServersCache;
  if (iceServersFetchInFlight) return iceServersFetchInFlight;
  iceServersFetchInFlight = (async () => {
    try {
      const credentials = await turnService.getCredentials();
      if (credentials?.ice_servers?.length) {
        iceServersCache = credentials.ice_servers;
        return credentials.ice_servers;
      }
      console.warn(
        "[webrtc] /turn_credentials returned empty list, falling back to STUN-only",
      );
      return FALLBACK_ICE_SERVERS;
    } catch (err) {
      console.warn(
        "[webrtc] /turn_credentials failed, falling back to STUN-only:",
        err,
      );
      return FALLBACK_ICE_SERVERS;
    } finally {
      iceServersFetchInFlight = null;
    }
  })();
  return iceServersFetchInFlight;
}

/**
 * Warm the TURN credentials fetch at component mount time so the result
 * is cached before the user clicks "Start Stream". Call from the DeviceControl
 * init useEffect after deviceId is resolved to parallelise the fetch with
 * other startup work (permissions fetch, device metadata).
 */
export function prefetchIceServers(): void {
  if (!iceServersCache && !iceServersFetchInFlight) {
    void fetchIceServers();
  }
}

export function usePeerConnection({
  sendMessage,
  setupDataChannels,
  cleanupDataChannels,
}: UsePeerConnectionOptions): UsePeerConnectionReturn {
  const videoRef = useRef<HTMLVideoElement | null>(null);
  const audioRef = useRef<HTMLAudioElement | null>(null);
  const pcRef = useRef<RTCPeerConnection | null>(null);
  const streamRef = useRef<MediaStream | null>(null);
  const audioStreamRef = useRef<MediaStream | null>(null);

  // Reconnect tracking refs
  const reconnectTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const reconnectStartRef = useRef<number>(0);
  const retryCountRef = useRef<number>(0);
  const isReconnectingRef = useRef(false);
  const wasConnectedRef = useRef(false);
  // Holds the latest attemptReconnect closure so armWatchdog (defined before
  // attemptReconnect, and called from inside createPeerConnection which
  // attemptReconnect itself depends on) can invoke it without a circular
  // useCallback dependency. Kept in sync via the effect near attemptReconnect's
  // definition.
  const attemptReconnectRef = useRef<() => void>(() => {});

  // Generation counter so an in-flight TURN-credentials fetch from a superseded
  // createPeerConnection call (e.g. user clicked retry mid-fetch) is discarded
  // instead of clobbering the live peer connection.
  const pcGenRef = useRef(0);

  // requestVideoFrameCallback id — tracks the pending one-shot rvfc registration
  // so it can be cancelled in cleanupPeerConnection.
  const rvfcIdRef = useRef<number | null>(null);

  const [connectionState, setConnectionState] =
    useState<WebRtcConnectionState>("idle");
  const [hasReceivedFrame, setHasReceivedFrame] = useState(false);
  // desktopStats stored as a ref so data-channel message handlers update it
  // without triggering React re-renders. useStreamStats reads the ref inside
  // its 2s polling interval — no React state flush, no root re-render.
  const desktopStatsRef = useRef<{
    framesSkipped: number;
    encoder?: string;
    seq?: number;
    rtpTs?: number;
    captureUs?: number;
    encodeUs?: number;
    fps?: number;
    nulls?: number;
    sentBytes?: number;
  } | null>(null);

  // Whenever the video element mounts or the stream changes, attach it
  const attachStream = useCallback(() => {
    if (videoRef.current && streamRef.current) {
      videoRef.current.srcObject = streamRef.current;
    }
  }, []);

  // Audio equivalent of attachStream. No requestVideoFrameCallback analogue
  // exists for audio — this is intentionally simpler than attachStream.
  const attachAudioStream = useCallback(() => {
    if (audioRef.current && audioStreamRef.current) {
      audioRef.current.srcObject = audioStreamRef.current;
    }
  }, []);

  /**
   * Per-rendered-frame callback. Body is ONLY a logger enqueue + re-register;
   * no awaits, no DOM work, no JSON.stringify in this callback.
   * One-shot API — re-register at the end of each call.
   */
  const attachRvfc = useCallback((video: HTMLVideoElement) => {
    const onFrame = (
      now: DOMHighResTimeStamp,
      metadata: VideoFrameCallbackMetadata,
    ) => {
      frontendLogger.timing("webrtc", "frame_rendered", {
        rtpTimestamp: metadata.rtpTimestamp,
        captureTime: metadata.captureTime,
        receiveTime: metadata.receiveTime,
        presentationTime: metadata.presentationTime,
        paintTs: now,
        presentedFrames: metadata.presentedFrames,
      });
      // Re-register for next frame (rvfc is one-shot)
      rvfcIdRef.current = video.requestVideoFrameCallback(onFrame);
    };
    rvfcIdRef.current = video.requestVideoFrameCallback(onFrame);
  }, []);

  /**
   * Cancel the pending rvfc registration.
   * Must be called BEFORE pc.close() in cleanupPeerConnection.
   */
  const detachRvfc = useCallback((video: HTMLVideoElement) => {
    if (rvfcIdRef.current !== null) {
      video.cancelVideoFrameCallback(rvfcIdRef.current);
      rvfcIdRef.current = null;
    }
  }, []);

  // Callback ref: parent layout swaps (e.g. opening the file manager panel)
  // remount the <video> element. Re-attach srcObject every time the node
  // changes so the live MediaStream binds to the new DOM node.
  const setVideoNode = useCallback(
    (node: HTMLVideoElement | null) => {
      // Detach rvfc from the old node before switching
      if (videoRef.current && videoRef.current !== node) {
        detachRvfc(videoRef.current);
      }
      videoRef.current = node;
      if (node && streamRef.current) {
        node.srcObject = streamRef.current;
        // Attach rvfc to the new node now that it has a srcObject
        attachRvfc(node);
      }
    },
    [attachRvfc, detachRvfc],
  );

  // Callback ref for the <audio> element — mirrors setVideoNode minus the
  // rvfc attach/detach calls (audio has no requestVideoFrameCallback
  // equivalent).
  const setAudioNode = useCallback((node: HTMLAudioElement | null) => {
    audioRef.current = node;
    if (node && audioStreamRef.current) {
      node.srcObject = audioStreamRef.current;
    }
  }, []);

  const clearReconnectTimer = useCallback(() => {
    if (reconnectTimerRef.current) {
      clearTimeout(reconnectTimerRef.current);
      reconnectTimerRef.current = null;
    }
  }, []);

  const cleanupPeerConnection = useCallback(() => {
    // Invalidate any in-flight TURN-credentials fetch. A createPeerConnection
    // call awaiting fetchIceServers() captured a generation before this
    // teardown; bumping the counter here makes its gen !== pcGenRef.current
    // guard fail so it bails instead of resurrecting a pc (and re-sending
    // webrtc.offer) after stop / 45s-timeout / unmount.
    pcGenRef.current++;

    // Cancel any pending requestVideoFrameCallback BEFORE closing the PC —
    // rvfc must not fire after teardown.
    if (videoRef.current) {
      detachRvfc(videoRef.current);
    }

    // Dispose data-channel wrappers BEFORE closing the RTCPeerConnection:
    // cleanupDataChannels() runs first, then pc.close() below drives the
    // actual channel teardown on both sides.
    cleanupDataChannels();

    const pc = pcRef.current;
    if (pc) {
      pc.onicecandidate = null;
      pc.ontrack = null;
      pc.onconnectionstatechange = null;
      pc.ondatachannel = null;
      pc.close();
      pcRef.current = null;
    }
    streamRef.current = null;
    if (videoRef.current) {
      videoRef.current.srcObject = null;
    }
    audioStreamRef.current = null;
    if (audioRef.current) {
      audioRef.current.srcObject = null;
    }
  }, [cleanupDataChannels, detachRvfc]);

  // Arms the per-attempt watchdog (see WATCHDOG_MS comment above). Depends only
  // on refs, so this is stable for the lifetime of the component -- safe to
  // call from createPeerConnection without adding churn to its dependency
  // array on every render.
  const armWatchdog = useCallback(() => {
    reconnectTimerRef.current = setTimeout(() => {
      reconnectTimerRef.current = null;
      if (pcRef.current?.connectionState !== "connected") {
        attemptReconnectRef.current();
      }
    }, WATCHDOG_MS);
  }, []);

  const createPeerConnection = useCallback(async () => {
    cleanupPeerConnection();

    const gen = ++pcGenRef.current;
    const iceServers = await fetchIceServers();
    if (gen !== pcGenRef.current) {
      // A later createPeerConnection call superseded us while awaiting TURN
      // credentials. Drop this attempt; the newer one owns the lifecycle.
      return;
    }

    const pc = new RTCPeerConnection({ iceServers });
    pcRef.current = pc;

    // Arm the watchdog for THIS attempt (initial connect, manual retry, or
    // automatic reconnect -- createPeerConnection is the single choke point
    // for all three). Guarantees the 45s budget is re-evaluated on a timer
    // even if this pc never emits a connectionstatechange event at all.
    armWatchdog();

    pc.onicecandidate = (event) => {
      if (event.candidate) {
        sendMessage("webrtc.ice_candidate", {
          candidate: event.candidate.candidate,
          sdpMid: event.candidate.sdpMid,
          sdpMLineIndex: event.candidate.sdpMLineIndex,
        });
      }
    };

    pc.ontrack = (event) => {
      // The browser's jitter/playout buffer adds ~220ms (p95 278ms) of
      // receive->present latency — the dominant perceived lag for a
      // remote-control stream. Bias the receiver toward minimal buffering:
      // playoutDelayHint (Chromium, seconds; 0 = minimize) and the spec'd
      // jitterBufferTarget (ms). Wrapped in try/catch — non-Chromium browsers
      // don't implement these and would otherwise throw.
      try {
        const r = event.receiver as RTCRtpReceiver & {
          playoutDelayHint?: number;
          jitterBufferTarget?: number | null;
        };
        r.playoutDelayHint = 0;
        r.jitterBufferTarget = 0;
      } catch {
        // Receiver latency hints unsupported on this browser — ignore.
      }

      // SIPSorcery may not include MSID in SDP, so event.streams is expected
      // to be empty for BOTH the video and audio tracks. Each kind gets its
      // own independent fallback MediaStream — video and audio streams are
      // never merged, so a second track arriving can never overwrite the
      // first (see Pitfall 18 / T-44-12).
      if (event.track.kind === "video") {
        const stream = event.streams[0] ?? new MediaStream([event.track]);
        streamRef.current = stream;
        attachStream();
      } else if (event.track.kind === "audio") {
        const stream = event.streams[0] ?? new MediaStream([event.track]);
        audioStreamRef.current = stream;
        attachAudioStream();
      }
    };

    pc.onconnectionstatechange = () => {
      const state = pc.connectionState;

      if (state === "connected") {
        setConnectionState("connected");
        wasConnectedRef.current = true;
        isReconnectingRef.current = false;
        retryCountRef.current = 0;
        // Reset the 45s episode budget: each disconnect episode gets a fresh
        // TOTAL_TIMEOUT_MS window. Without this, the second disconnect of a
        // session measures elapsed time from the FIRST episode's start and
        // insta-fails with zero retries.
        reconnectStartRef.current = 0;
        clearReconnectTimer();
        // Video/audio elements may have just mounted -- try attaching the streams
        setTimeout(attachStream, 50);
        setTimeout(attachAudioStream, 50);
      } else if (
        state === "failed" ||
        state === "disconnected" ||
        state === "closed"
      ) {
        // first failure after a good connection: start a reconnect episode.
        // Once an episode is active, the per-attempt watchdog (armed inside
        // createPeerConnection for every attempt, including this one) drives
        // re-entry and the 45s budget check -- a pending timer always occupies
        // reconnectTimerRef during an episode (backoff timer while waiting to
        // retry, watchdog timer while a retry pc is live), so failure events
        // on the retry pc are intentionally not re-driven here (that path is
        // unreachable: reconnectTimerRef is re-armed synchronously in the same
        // tick every time it is cleared, so no event can observe a gap).
        if (wasConnectedRef.current && !isReconnectingRef.current) {
          attemptReconnect();
        } else if (!isReconnectingRef.current) {
          // Never connected and not reconnecting -> fail immediately
          setConnectionState("failed");
        }
      }
    };

    // Add a recvonly transceiver to receive video from the desktop client
    const transceiver = pc.addTransceiver("video", { direction: "recvonly" });

    // Prefer H.264 codec, VP8 fallback, preserve RTX/RED/FEC
    const capabilities = RTCRtpReceiver.getCapabilities("video");
    if (capabilities) {
      const h264Codecs = capabilities.codecs.filter(
        (c) => c.mimeType === "video/H264",
      );
      const vp8Codecs = capabilities.codecs.filter(
        (c) => c.mimeType === "video/VP8",
      );
      const otherCodecs = capabilities.codecs.filter(
        (c) => c.mimeType !== "video/H264" && c.mimeType !== "video/VP8",
      );
      transceiver.setCodecPreferences([
        ...h264Codecs,
        ...vp8Codecs,
        ...otherCodecs,
      ]);
    }

    // Add a recvonly audio transceiver so the audio m= section rides the
    // same single initial offer as video and the data channels — the
    // frontend is the sole offerer and the desktop has no path to initiate
    // a renegotiation, so this must be added before setupDataChannels/
    // createOffer below (D-03, ASTR-02). No codec-preference filtering: the
    // desktop only ever advertises Opus.
    pc.addTransceiver("audio", { direction: "recvonly" });

    pc.ondatachannel = (event) => {
      if (event.channel.label === "stats") {
        event.channel.onmessage = (msg) => {
          try {
            const data = JSON.parse(msg.data as string) as {
              skipped?: number;
              encoder?: string;
              resolution?: string;
              seq?: number;
              rtpTs?: number;
              captureUs?: number;
              encodeUs?: number;
              fps?: number;
              nulls?: number;
              sentBytes?: number;
            };

            // Log extended desktop stats for cross-side correlation
            frontendLogger.timing("webrtc", "desktop_stats", {
              skipped: data.skipped,
              encoder: data.encoder,
              resolution: data.resolution,
              seq: data.seq,
              rtpTs: data.rtpTs,
              captureUs: data.captureUs,
              encodeUs: data.encodeUs,
              fps: data.fps,
              nulls: data.nulls,
              sentBytes: data.sentBytes,
            });

            // Write to ref, not state — no React re-render triggered
            desktopStatsRef.current = {
              framesSkipped: data.skipped ?? 0,
              encoder: data.encoder,
              seq: data.seq,
              rtpTs: data.rtpTs,
              captureUs: data.captureUs,
              encodeUs: data.encodeUs,
              fps: data.fps,
              nulls: data.nulls,
              sentBytes: data.sentBytes,
            };
          } catch {
            /* ignore parse errors */
          }
        };
      }
    };

    // Set up data channels (files-ctl, files-data, clipboard) via the
    // callback injected by useDataChannels. Must happen BEFORE createOffer
    // so the channels appear in the initial SDP offer's single SCTP m-section.
    setupDataChannels(pc);

    pc.createOffer()
      .then((offer) => {
        return pc.setLocalDescription(offer).then(() => {
          sendMessage("webrtc.offer", { sdp: offer.sdp });
        });
      })
      .catch((err: unknown) => {
        // Without this, a rejection in createOffer/setLocalDescription dies as
        // an unhandled promise rejection and the UI stays stuck on 'connecting'
        // with no clue why.
        console.error("[webrtc] createOffer/setLocalDescription failed:", err);
        frontendLogger.log("error", "webrtc", "create_offer_failed", {
          err: String(err),
        });
        setConnectionState("failed");
      });
  }, [
    sendMessage,
    cleanupPeerConnection,
    attachStream,
    attachAudioStream,
    clearReconnectTimer,
    setupDataChannels,
    armWatchdog,
  ]);

  const attemptReconnect = useCallback(() => {
    // Check if we've exceeded the total timeout
    const now = Date.now();
    if (reconnectStartRef.current === 0) {
      reconnectStartRef.current = now;
    }

    const elapsed = now - reconnectStartRef.current;
    if (elapsed >= TOTAL_TIMEOUT_MS) {
      // Timeout reached -- go to failed
      setConnectionState("failed");
      isReconnectingRef.current = false;
      reconnectStartRef.current = 0;
      retryCountRef.current = 0;
      cleanupPeerConnection();
      return;
    }

    isReconnectingRef.current = true;
    setConnectionState("reconnecting");
    // At once and not after the pause: input still in its buffer could otherwise reach the device
    // after newer input that went over the WebSocket.
    cleanupPeerConnection();

    // Exponential backoff: 1s, 2s, 4s, 8s max
    const backoff = Math.min(
      1000 * Math.pow(2, retryCountRef.current),
      MAX_BACKOFF_MS,
    );
    retryCountRef.current += 1;

    clearReconnectTimer();
    reconnectTimerRef.current = setTimeout(() => {
      reconnectTimerRef.current = null;
      // Check timeout again before retrying
      const elapsedNow = Date.now() - reconnectStartRef.current;
      if (elapsedNow >= TOTAL_TIMEOUT_MS) {
        setConnectionState("failed");
        isReconnectingRef.current = false;
        reconnectStartRef.current = 0;
        retryCountRef.current = 0;
        cleanupPeerConnection();
        return;
      }
      // createPeerConnection arms its own per-attempt watchdog internally
      // (see armWatchdog) once the pc is created, so no manual re-arm is
      // needed here.
      void createPeerConnection();
    }, backoff);
  }, [cleanupPeerConnection, clearReconnectTimer, createPeerConnection]);

  // Keep attemptReconnectRef in sync so armWatchdog (defined before
  // attemptReconnect to avoid a circular useCallback dependency) always
  // invokes the latest closure.
  useEffect(() => {
    attemptReconnectRef.current = attemptReconnect;
  }, [attemptReconnect]);

  const startWebRtc = useCallback(() => {
    clearReconnectTimer();
    isReconnectingRef.current = false;
    wasConnectedRef.current = false;
    reconnectStartRef.current = 0;
    retryCountRef.current = 0;
    setHasReceivedFrame(false);
    desktopStatsRef.current = null;
    setConnectionState("connecting");
    void createPeerConnection();
  }, [createPeerConnection, clearReconnectTimer]);

  const stopWebRtc = useCallback(() => {
    clearReconnectTimer();
    isReconnectingRef.current = false;
    wasConnectedRef.current = false;
    reconnectStartRef.current = 0;
    retryCountRef.current = 0;
    sendMessage("webrtc.stop", {});
    cleanupPeerConnection();
    setConnectionState("idle");
    setHasReceivedFrame(false);
    desktopStatsRef.current = null;
  }, [sendMessage, cleanupPeerConnection, clearReconnectTimer]);

  const retryWebRtc = useCallback(() => {
    clearReconnectTimer();
    isReconnectingRef.current = false;
    wasConnectedRef.current = false;
    reconnectStartRef.current = 0;
    retryCountRef.current = 0;
    setConnectionState("connecting");
    void createPeerConnection();
  }, [createPeerConnection, clearReconnectTimer]);

  // Track first frame via video element events
  useEffect(() => {
    const video = videoRef.current;
    if (!video) return;

    const onPlaying = () => {
      setHasReceivedFrame(true);
    };

    video.addEventListener("playing", onPlaying);
    return () => {
      video.removeEventListener("playing", onPlaying);
    };
  }, [connectionState]);

  // Re-attach streams whenever connectionState becomes connected (video/audio elements may have just mounted)
  useEffect(() => {
    if (connectionState === "connected") {
      const timer = setTimeout(() => {
        attachStream();
        attachAudioStream();
      }, 100);
      return () => clearTimeout(timer);
    }
  }, [connectionState, attachStream, attachAudioStream]);

  // Cleanup on unmount
  useEffect(() => {
    return () => {
      clearReconnectTimer();
      cleanupPeerConnection();
    };
  }, [clearReconnectTimer, cleanupPeerConnection]);

  return {
    pcRef,
    videoRef,
    setVideoNode,
    audioRef,
    setAudioNode,
    startWebRtc,
    stopWebRtc,
    retryWebRtc,
    connectionState,
    hasReceivedFrame,
    desktopStatsRef,
  };
}
