/**
 * Shared fakes for the useAudioPlayback test files: a minimal <audio> element
 * and an options builder. The fake element is a plain object so tests can
 * assert exactly which properties the hook writes.
 */
import { vi } from "vitest";
import type { AudioStatus } from "src/pages/DeviceControl/types";
import type { WebRtcConnectionState } from "src/pages/DeviceControl/hooks/realtime/useWebRtc";
import type { UseAudioPlaybackOptions } from "src/pages/DeviceControl/hooks/useAudioPlayback";

export interface FakeAudioElement {
  play: ReturnType<typeof vi.fn>;
  pause: ReturnType<typeof vi.fn>;
  volume: number;
  muted: boolean;
  srcObject: unknown;
  srcObjectWrites: number;
}

export function makeFakeAudio(
  play: () => Promise<void> = () => Promise.resolve(),
): FakeAudioElement {
  let src: unknown = { id: "remote-audio-stream" };
  const el = {
    play: vi.fn(play),
    pause: vi.fn(),
    volume: 1,
    muted: false,
    srcObjectWrites: 0,
  } as unknown as FakeAudioElement;
  Object.defineProperty(el, "srcObject", {
    get: () => src,
    set: (v: unknown) => {
      src = v;
      el.srcObjectWrites++;
    },
    enumerable: true,
  });
  return el;
}

export function asAudio(el: FakeAudioElement | null): HTMLAudioElement | null {
  return el as unknown as HTMLAudioElement | null;
}

export interface HarnessProps {
  connectionState: WebRtcConnectionState;
  audioStatus: AudioStatus;
}

export function makeOptions(el: FakeAudioElement | null) {
  const audioRef = { current: asAudio(el) };
  const pcRef = { current: null as RTCPeerConnection | null };
  const send = vi.fn<(c: "audio.start" | "audio.stop") => void>();
  const resetAudioStatus = vi.fn();
  const setAudioNode = vi.fn((node: HTMLAudioElement | null) => {
    audioRef.current = node;
  });
  const build = (p: HarnessProps): UseAudioPlaybackOptions => ({
    send,
    audioRef,
    setAudioNode,
    pcRef,
    connectionState: p.connectionState,
    audioStatus: p.audioStatus,
    resetAudioStatus,
  });
  return { audioRef, pcRef, send, resetAudioStatus, setAudioNode, build };
}

export const CONNECTED: HarnessProps = {
  connectionState: "connected",
  audioStatus: { state: "off" },
};
