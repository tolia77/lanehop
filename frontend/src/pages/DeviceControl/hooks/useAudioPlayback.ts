import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type React from "react";
import type { AudioIndicator, AudioStatus } from "src/pages/DeviceControl/types";
import type { WebRtcConnectionState } from "src/pages/DeviceControl/hooks/realtime/useWebRtc";
import {
  AUDIO_STATS_POLL_MS,
  SOUND_LEVEL_THRESHOLD,
  selectAudioIndicator,
} from "src/pages/DeviceControl/hooks/selectAudioIndicator";
import { frontendLogger } from "src/utils/logger";

export type AudioCommand = "audio.start" | "audio.stop";

export interface UseAudioPlaybackOptions {
  /** Sends an audio command over CommandChannel (wraps webRtcSend(cmd, {})). */
  send: (command: AudioCommand) => void;
  audioRef: React.RefObject<HTMLAudioElement | null>;
  setAudioNode: (node: HTMLAudioElement | null) => void;
  pcRef: React.RefObject<RTCPeerConnection | null>;
  connectionState: WebRtcConnectionState;
  audioStatus: AudioStatus;
  resetAudioStatus: () => void;
  /** Injectable clock for tests; defaults to Date.now. */
  now?: () => number;
}

export interface UseAudioPlaybackReturn {
  /** Ref callback for the single <audio> element. */
  bindAudioNode: (node: HTMLAudioElement | null) => void;
  enabled: boolean;
  /** MUST be called directly from a click handler — play() needs the gesture. */
  toggle: () => void;
  volume: number;
  setVolume: (v: number) => void;
  muted: boolean;
  toggleMute: () => void;
  indicator: AudioIndicator;
  /** Call before startWebRtc() on a fresh stream start (not retry/reconnect). */
  beforeFreshStart: () => void;
}

interface Prefs {
  volume: number;
  muted: boolean;
}

/** Phase 48 (R48-09): how often the audio jitter summary is logged. */
const JITTER_LOG_MS = 60_000;

interface JitterSample {
  delay: number;
  emitted: number;
  concealed: number;
  received: number;
}

function readJitter(s: Record<string, unknown>): JitterSample | null {
  const { jitterBufferDelay, jitterBufferEmittedCount, concealedSamples, totalSamplesReceived } = s;
  if (
    typeof jitterBufferDelay !== "number" ||
    typeof jitterBufferEmittedCount !== "number" ||
    typeof concealedSamples !== "number" ||
    typeof totalSamplesReceived !== "number"
  ) {
    return null;
  }
  return {
    delay: jitterBufferDelay,
    emitted: jitterBufferEmittedCount,
    concealed: concealedSamples,
    received: totalSamplesReceived,
  };
}

interface Health {
  lastPacketChangeAt: number;
  lastSoundAt: number | null;
  levelSupported: boolean;
  prevPackets: number | null;
  prevEnergy: number | null;
  prevDuration: number | null;
}

const UNMUTE_FALLBACK_VOLUME = 0.5;

const clamp01 = (v: number) => (Number.isFinite(v) ? Math.min(1, Math.max(0, v)) : 1);

const errorName = (err: unknown) =>
  typeof err === "object" && err !== null && "name" in err ? String(err.name) : "";

/**
 * Operator audio playback (Phase 47, US3): on/off intent, client-side volume
 * and mute, the off/starting/live/silent/failed indicator, reconnect resume,
 * and the session-exit stop that clears the desktop's remembered enable flag.
 *
 * Design: specs/001-audio-streaming/research.md R47-02..R47-13.
 */
export function useAudioPlayback(opts: UseAudioPlaybackOptions): UseAudioPlaybackReturn {
  const { audioRef, setAudioNode, pcRef, connectionState, audioStatus } = opts;

  const [enabled, setEnabled] = useState(false);
  const [enabledAt, setEnabledAt] = useState<number | null>(null);
  const [playbackBlocked, setPlaybackBlocked] = useState(false);
  const [prefs, setPrefs] = useState<Prefs>({ volume: 1, muted: false });
  const [indicator, setIndicator] = useState<AudioIndicator>({ state: "off" });

  // Latest-value refs: event handlers, the stats interval and the unmount
  // cleanup must see current values without re-subscribing.
  const sendRef = useRef(opts.send);
  const resetStatusRef = useRef(opts.resetAudioStatus);
  const nowRef = useRef(opts.now);
  useEffect(() => {
    sendRef.current = opts.send;
    resetStatusRef.current = opts.resetAudioStatus;
    nowRef.current = opts.now;
  });
  const now = useCallback(() => (nowRef.current ? nowRef.current() : Date.now()), []);

  const enabledRef = useRef(false);
  const prefsRef = useRef(prefs);
  const indicatorRef = useRef(indicator);
  const latestRef = useRef({
    enabled,
    enabledAt,
    playbackBlocked,
    status: audioStatus,
  });
  const healthRef = useRef<Health>({
    lastPacketChangeAt: 0,
    lastSoundAt: null,
    levelSupported: true,
    prevPackets: null,
    prevEnergy: null,
    prevDuration: null,
  });

  const resetHealth = useCallback((t: number) => {
    healthRef.current = {
      lastPacketChangeAt: t,
      lastSoundAt: null,
      levelSupported: healthRef.current.levelSupported,
      prevPackets: null,
      prevEnergy: null,
      prevDuration: null,
    };
  }, []);

  // Re-derive the indicator from the latest inputs; only re-render on change.
  const recompute = useCallback(() => {
    const l = latestRef.current;
    const h = healthRef.current;
    const next = selectAudioIndicator({
      enabled: l.enabled,
      enabledAt: l.enabledAt,
      playbackBlocked: l.playbackBlocked,
      status: l.status,
      lastPacketChangeAt: h.lastPacketChangeAt,
      lastSoundAt: h.lastSoundAt,
      levelSupported: h.levelSupported,
      now: now(),
    });
    const prev = indicatorRef.current;
    if (prev.state === next.state && prev.reasonKey === next.reasonKey) return;
    indicatorRef.current = next;
    setIndicator(next);
    frontendLogger.timing("audio", "indicator", {
      state: next.state,
      reason: next.reasonKey ?? null,
    });
  }, [now]);

  useEffect(() => {
    latestRef.current = { enabled, enabledAt, playbackBlocked, status: audioStatus };
    recompute();
  }, [enabled, enabledAt, playbackBlocked, audioStatus, recompute]);

  const disable = useCallback(() => {
    enabledRef.current = false;
    setEnabled(false);
    setEnabledAt(null);
  }, []);

  const handlePlayError = useCallback(
    (err: unknown) => {
      const name = errorName(err);
      // AbortError: srcObject was swapped mid-play (reconnect re-attach) — harmless.
      if (name === "AbortError") return;
      if (name === "NotAllowedError") {
        if (enabledRef.current) sendRef.current("audio.stop");
        disable();
        setPlaybackBlocked(true);
        frontendLogger.timing("audio", "play_blocked", {});
        return;
      }
      frontendLogger.timing("audio", "play_error", { name });
    },
    [disable],
  );

  const startPlayback = useCallback(
    (el: HTMLAudioElement | null) => {
      if (!el) return;
      let p: Promise<void> | undefined;
      try {
        p = el.play();
      } catch (err) {
        handlePlayError(err);
        return;
      }
      if (p && typeof p.catch === "function") p.catch(handlePlayError);
    },
    [handlePlayError],
  );

  // Everything up to play() runs synchronously inside the click (autoplay
  // policy, R47-02); audio.start is sent after play() has been called.
  const toggle = useCallback(() => {
    if (enabledRef.current) {
      // Silence locally at once: audio.stop needs a round trip through the backend to
      // the desktop, and packets already in flight plus the jitter buffer would keep
      // playing for a second or two. srcObject stays attached, so the next enable's
      // play() resumes the live stream with no backlog.
      try {
        audioRef.current?.pause();
      } catch {
        // ignore — element may already be detached
      }
      sendRef.current("audio.stop");
      disable();
      frontendLogger.timing("audio", "disable", {});
      return;
    }
    setPlaybackBlocked(false);
    resetStatusRef.current();
    const el = audioRef.current;
    if (el) {
      el.volume = prefsRef.current.volume;
      el.muted = prefsRef.current.muted;
    }
    startPlayback(el);
    sendRef.current("audio.start");
    const t = now();
    resetHealth(t);
    enabledRef.current = true;
    setEnabled(true);
    setEnabledAt(t);
    frontendLogger.timing("audio", "enable", {});
  }, [audioRef, disable, now, resetHealth, startPlayback]);

  // --- Volume / mute: client-side only, never touches srcObject or play() ---
  useEffect(() => {
    prefsRef.current = prefs;
    const el = audioRef.current;
    if (el) {
      el.volume = prefs.volume;
      el.muted = prefs.muted;
    }
  }, [prefs, audioRef]);

  const setVolume = useCallback((v: number) => {
    const volume = clamp01(v);
    setPrefs((p) => (p.volume === volume ? p : { ...p, volume }));
  }, []);

  const toggleMute = useCallback(() => {
    setPrefs((p) =>
      p.muted
        ? { muted: false, volume: p.volume === 0 ? UNMUTE_FALLBACK_VOLUME : p.volume }
        : { ...p, muted: true },
    );
  }, []);

  // The element can remount (isMobile flip); re-apply prefs on every bind (US3-3).
  const bindAudioNode = useCallback(
    (node: HTMLAudioElement | null) => {
      setAudioNode(node);
      if (node) {
        node.volume = prefsRef.current.volume;
        node.muted = prefsRef.current.muted;
      }
    },
    [setAudioNode],
  );

  // --- Connection lifecycle: reconnect resume (R47-07), Stop reset ---
  const prevConnRef = useRef(connectionState);
  useEffect(() => {
    const prev = prevConnRef.current;
    prevConnRef.current = connectionState;
    if (prev === connectionState) return;

    if (connectionState === "idle") {
      // Stop already sent webrtc.stop, which clears the desktop flag too.
      if (enabledRef.current) {
        disable();
        frontendLogger.timing("audio", "disable", { cause: "stream_stopped" });
      }
      return;
    }

    if (connectionState === "connected" && enabledRef.current) {
      // Idempotent on the desktop; covers a desktop that restarted mid-session.
      sendRef.current("audio.start");
      resetHealth(now());
      startPlayback(audioRef.current);
      recompute();
    }
  }, [connectionState, audioRef, disable, now, recompute, resetHealth, startPlayback]);

  // --- Receiver health poll (R47-03): only while on and connected ---
  useEffect(() => {
    if (!enabled || connectionState !== "connected") return;
    let cancelled = false;
    // Phase 48 (R48-09): jitter telemetry window, local to this effect so it resets on
    // every disable/reconnect. One timing line per JITTER_LOG_MS, never per poll.
    let jitterBase: JitterSample | null = null;
    let jitterBaseAt = 0;

    const applyJitter = (s: Record<string, unknown>, t: number) => {
      const sample = readJitter(s);
      if (!sample) return;
      if (!jitterBase) {
        jitterBase = sample;
        jitterBaseAt = t;
        return;
      }
      if (t - jitterBaseAt < JITTER_LOG_MS) return;
      const dDelay = sample.delay - jitterBase.delay;
      const dEmitted = sample.emitted - jitterBase.emitted;
      const dConcealed = sample.concealed - jitterBase.concealed;
      const dReceived = sample.received - jitterBase.received;
      jitterBase = sample;
      jitterBaseAt = t;
      // A delta <= 0 means a new peer connection reset the counters: skip this window.
      if (dEmitted <= 0 || dDelay < 0 || dReceived <= 0 || dConcealed < 0) return;
      frontendLogger.timing("audio", "jitter", {
        avgDelayMs: Math.round((dDelay / dEmitted) * 1000),
        concealedPct: Math.round((dConcealed / dReceived) * 1000) / 10,
      });
    };

    const applyStats = (report: RTCStatsReport) => {
      const t = now();
      const h = healthRef.current;
      report.forEach((raw) => {
        const s = raw as Record<string, unknown>;
        if (s.type !== "inbound-rtp" || s.kind !== "audio") return;
        applyJitter(s, t);

        const packets = s.packetsReceived;
        if (typeof packets === "number") {
          // Any change counts — a drop means a new peer connection.
          if (h.prevPackets === null || packets !== h.prevPackets) h.lastPacketChangeAt = t;
          h.prevPackets = packets;
        }

        const level = s.audioLevel;
        const energy = s.totalAudioEnergy;
        const duration = s.totalSamplesDuration;
        if (typeof level === "number") {
          h.levelSupported = true;
          if (level >= SOUND_LEVEL_THRESHOLD) h.lastSoundAt = t;
        } else if (typeof energy === "number" && typeof duration === "number") {
          h.levelSupported = true;
          if (h.prevEnergy !== null && h.prevDuration !== null) {
            const dD = duration - h.prevDuration;
            const dE = energy - h.prevEnergy;
            if (dD > 0 && Math.sqrt(Math.max(dE, 0) / dD) >= SOUND_LEVEL_THRESHOLD) {
              h.lastSoundAt = t;
            }
          }
          h.prevEnergy = energy;
          h.prevDuration = duration;
        } else {
          h.levelSupported = false;
        }
      });
    };

    const id = setInterval(() => {
      void (async () => {
        const pc = pcRef.current;
        if (pc) {
          try {
            const report = await pc.getStats();
            if (!cancelled) applyStats(report);
          } catch {
            // PC closed between the check and getStats — next tick retries.
          }
        }
        if (!cancelled) recompute();
      })();
    }, AUDIO_STATS_POLL_MS);

    return () => {
      cancelled = true;
      clearInterval(id);
    };
  }, [enabled, connectionState, pcRef, now, recompute]);

  // --- Session exit (R47-08) ---
  // Layout-effect cleanup runs in the commit mutation phase, before every
  // passive-effect cleanup — so audio.stop goes out before useDeviceSocket's
  // useEffect cleanup unsubscribes from CommandChannel.
  useLayoutEffect(() => {
    const el = audioRef;
    return () => {
      if (!enabledRef.current) return;
      sendRef.current("audio.stop");
      enabledRef.current = false;
      frontendLogger.timing("audio", "unmount_stop", {});
      const node = el.current;
      if (node) {
        try {
          node.pause();
        } catch {
          // ignore — element may already be detached
        }
        node.srcObject = null;
      }
    };
  }, [audioRef]);

  // Tab close / navigation away from the document. pageshow from the
  // back/forward cache re-arms the desktop if audio was on.
  useEffect(() => {
    const onHide = () => {
      if (enabledRef.current) sendRef.current("audio.stop");
    };
    const onShow = (e: PageTransitionEvent) => {
      if (e.persisted && enabledRef.current) sendRef.current("audio.start");
    };
    window.addEventListener("pagehide", onHide);
    window.addEventListener("pageshow", onShow);
    return () => {
      window.removeEventListener("pagehide", onHide);
      window.removeEventListener("pageshow", onShow);
    };
  }, []);

  // Fresh-session guard: clears a desktop flag left armed by a crashed tab.
  const beforeFreshStart = useCallback(() => {
    if (!enabledRef.current) sendRef.current("audio.stop");
  }, []);

  return useMemo(
    () => ({
      bindAudioNode,
      enabled,
      toggle,
      volume: prefs.volume,
      setVolume,
      muted: prefs.muted,
      toggleMute,
      indicator,
      beforeFreshStart,
    }),
    [bindAudioNode, enabled, toggle, prefs, setVolume, toggleMute, indicator, beforeFreshStart],
  );
}
