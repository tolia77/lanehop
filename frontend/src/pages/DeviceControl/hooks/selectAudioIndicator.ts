import type { AudioIndicator, AudioStatus } from "src/pages/DeviceControl/types";

/**
 * Thresholds for the operator audio indicator (Phase 47 R47-04). Kept in one
 * place so Phase 48 hardening can retune them.
 */
export const AUDIO_STATS_POLL_MS = 1000;
/** Receiver `audioLevel` (0..1) at or above this counts as sound (≈ −40 dBFS). */
export const SOUND_LEVEL_THRESHOLD = 0.01;
/** Stay "live" this long after the last sound so speech pauses don't flicker. */
export const SOUND_HOLD_MS = 3000;
/** No capturing/unavailable status this long after enabling → no_response. */
export const START_TIMEOUT_MS = 5000;
/** Capturing, but the packet counter frozen this long → stalled. */
export const STALL_MS = 5000;

/** Desktop reasons the UI has strings for (contracts/audio-commands.md). */
const KNOWN_DESKTOP_REASONS = new Set([
  "no_device",
  "audio_service_unavailable",
  "device_lost",
  "unsupported_format",
  "start_timeout",
  "not_supported",
  "error",
]);

export interface SelectAudioIndicatorInput {
  enabled: boolean;
  enabledAt: number | null;
  playbackBlocked: boolean;
  status: AudioStatus;
  lastPacketChangeAt: number;
  lastSoundAt: number | null;
  levelSupported: boolean;
  /** Injected current time so tests can pin time deterministically. */
  now: number;
}

/**
 * Pure selector for the audio indicator. Precedence ladder — first match wins
 * (data-model.md § Phase 47):
 *  1. playback blocked by the browser   → failed / blocked
 *  2. audio not enabled                 → off
 *  3. desktop reports unavailable       → failed / <desktop reason>
 *  4. not capturing yet, within timeout → starting
 *  5. not capturing after timeout       → failed / no_response
 *  6. packet counter frozen             → failed / stalled
 *  7. level not measurable              → live
 *  8. sound within the hold window      → live
 *  9. otherwise                         → silent
 */
export function selectAudioIndicator(i: SelectAudioIndicatorInput): AudioIndicator {
  if (i.playbackBlocked) return { state: "failed", reasonKey: "blocked" };
  if (!i.enabled) return { state: "off" };

  if (i.status.state === "unavailable") {
    const reason = i.status.reason;
    return {
      state: "failed",
      reasonKey: reason && KNOWN_DESKTOP_REASONS.has(reason) ? reason : "error",
    };
  }

  if (i.status.state !== "capturing") {
    const since = i.enabledAt ?? i.now;
    return i.now - since < START_TIMEOUT_MS
      ? { state: "starting" }
      : { state: "failed", reasonKey: "no_response" };
  }

  if (i.now - i.lastPacketChangeAt >= STALL_MS) {
    return { state: "failed", reasonKey: "stalled" };
  }

  if (!i.levelSupported) return { state: "live" };

  if (i.lastSoundAt != null && i.now - i.lastSoundAt < SOUND_HOLD_MS) {
    return { state: "live" };
  }
  return { state: "silent" };
}
