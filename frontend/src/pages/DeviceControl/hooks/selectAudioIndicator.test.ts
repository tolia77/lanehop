import { describe, expect, it } from "vitest";
import {
  selectAudioIndicator,
  AUDIO_STATS_POLL_MS,
  SOUND_LEVEL_THRESHOLD,
  SOUND_HOLD_MS,
  START_TIMEOUT_MS,
  STALL_MS,
  type SelectAudioIndicatorInput,
} from "./selectAudioIndicator";

const NOW = 100_000;

function input(over: Partial<SelectAudioIndicatorInput> = {}): SelectAudioIndicatorInput {
  return {
    enabled: true,
    enabledAt: NOW - 10_000,
    playbackBlocked: false,
    status: { state: "capturing" },
    lastPacketChangeAt: NOW,
    lastSoundAt: NOW,
    levelSupported: true,
    now: NOW,
    ...over,
  };
}

describe("selectAudioIndicator constants", () => {
  it("exports the R47-04 thresholds", () => {
    expect(AUDIO_STATS_POLL_MS).toBe(1000);
    expect(SOUND_LEVEL_THRESHOLD).toBe(0.01);
    expect(SOUND_HOLD_MS).toBe(3000);
    expect(START_TIMEOUT_MS).toBe(5000);
    expect(STALL_MS).toBe(5000);
  });
});

describe("selectAudioIndicator precedence ladder", () => {
  it("1. playback blocked beats everything, even when disabled", () => {
    expect(selectAudioIndicator(input({ playbackBlocked: true, enabled: false }))).toEqual({
      state: "failed",
      reasonKey: "blocked",
    });
    expect(
      selectAudioIndicator(
        input({ playbackBlocked: true, status: { state: "unavailable", reason: "no_device" } }),
      ),
    ).toEqual({ state: "failed", reasonKey: "blocked" });
  });

  it("2. disabled → off", () => {
    expect(
      selectAudioIndicator(input({ enabled: false, status: { state: "unavailable", reason: "no_device" } })),
    ).toEqual({ state: "off" });
  });

  it("3. desktop unavailable → failed with the desktop reason", () => {
    expect(
      selectAudioIndicator(input({ status: { state: "unavailable", reason: "no_device" } })),
    ).toEqual({ state: "failed", reasonKey: "no_device" });
    expect(
      selectAudioIndicator(input({ status: { state: "unavailable", reason: "not_supported" } })),
    ).toEqual({ state: "failed", reasonKey: "not_supported" });
  });

  it("3. unknown or missing reason maps to error", () => {
    expect(
      selectAudioIndicator(input({ status: { state: "unavailable", reason: "martian" } })),
    ).toEqual({ state: "failed", reasonKey: "error" });
    expect(selectAudioIndicator(input({ status: { state: "unavailable" } }))).toEqual({
      state: "failed",
      reasonKey: "error",
    });
  });

  it("4. not yet capturing within the start timeout → starting", () => {
    expect(
      selectAudioIndicator(input({ status: { state: "off" }, enabledAt: NOW - (START_TIMEOUT_MS - 1) })),
    ).toEqual({ state: "starting" });
  });

  it("5. not capturing after the start timeout → failed / no_response", () => {
    expect(
      selectAudioIndicator(input({ status: { state: "off" }, enabledAt: NOW - START_TIMEOUT_MS })),
    ).toEqual({ state: "failed", reasonKey: "no_response" });
  });

  it("6. capturing but packets frozen for STALL_MS → failed / stalled", () => {
    expect(selectAudioIndicator(input({ lastPacketChangeAt: NOW - STALL_MS }))).toEqual({
      state: "failed",
      reasonKey: "stalled",
    });
    expect(selectAudioIndicator(input({ lastPacketChangeAt: NOW - (STALL_MS - 1) })).state).toBe("live");
  });

  it("7. level unsupported → live", () => {
    expect(selectAudioIndicator(input({ levelSupported: false, lastSoundAt: null }))).toEqual({
      state: "live",
    });
  });

  it("8. sound within the hold window → live", () => {
    expect(selectAudioIndicator(input({ lastSoundAt: NOW - (SOUND_HOLD_MS - 1) }))).toEqual({
      state: "live",
    });
  });

  it("9. no sound in the hold window, or never → silent", () => {
    expect(selectAudioIndicator(input({ lastSoundAt: NOW - SOUND_HOLD_MS }))).toEqual({
      state: "silent",
    });
    expect(selectAudioIndicator(input({ lastSoundAt: null }))).toEqual({ state: "silent" });
  });
});
