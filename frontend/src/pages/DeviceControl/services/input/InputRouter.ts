import type { CommandAction } from "src/pages/DeviceControl/types";
import { frontendLogger } from "src/utils/logger";
import { generateUUID } from "src/utils/uuid";

/** One command as it goes out, on either path. */
export interface InputMessage {
  id?: string;
  command: string;
  payload: Record<string, unknown>;
}

/** The device's answer to a command with an id. `result` is left out when there is none. */
export interface InputAnswer {
  id: string;
  status: string;
  result?: unknown;
  error?: unknown;
}

export interface InputRouterOptions {
  /** Sends one command over the WebSocket. Returns false when there is no connection. */
  relay: (message: InputMessage) => boolean;
  /** Gets the answers that arrive on the data channel. */
  onAnswer: (answer: InputAnswer) => void;
  /** Called with the releases that the router sent by itself, because it left the channel. */
  onReleased?: (releases: CommandAction[]) => void;
  /** Called when the channel becomes usable, and when it no longer is. */
  onUsable?: (usable: boolean) => void;
}

/** How long to wait for the proof that relayed input ran. */
const RELAY_ANSWER_TIMEOUT_MS = 2000;

/**
 * Longest text in one message, in UTF-16 units. A data channel message holds at most 262,144 bytes,
 * and JSON can turn one unit into 6 bytes.
 */
const MAX_TEXT_LENGTH = 16_000;

const LOST_STATES: RTCPeerConnectionState[] = ["disconnected", "failed", "closed"];

export function isInput(action: CommandAction): boolean {
  return /^(mouse|keyboard)\./.test(action.type);
}

/** The key or button a command presses or releases; null for any other command. */
function heldItem({ command, payload }: InputMessage): { item: string; down: boolean } | null {
  switch (command) {
    case "keyboard.keyDown":
    case "keyboard.keyUp":
      return { item: `key ${payload.Key}`, down: command === "keyboard.keyDown" };
    case "mouse.down":
    case "mouse.up":
      return { item: `button ${payload.Button}`, down: command === "mouse.down" };
    default:
      return null;
  }
}

/** Splits text into parts that fit in a message, never inside a surrogate pair. */
export function splitText(text: string): string[] {
  const parts: string[] = [];
  for (let start = 0; start < text.length; ) {
    let end = start + MAX_TEXT_LENGTH;
    if (end < text.length && /^[\uD800-\uDBFF][\uDC00-\uDFFF]$/.test(text.slice(end - 1, end + 1))) {
      end -= 1;
    }
    parts.push(text.slice(start, end));
    start = end;
  }
  return parts;
}

/** The command that releases what `press` pressed. */
function releaseOf({ command, payload }: InputMessage): InputMessage {
  return command === "mouse.down"
    ? { command: "mouse.up", payload: { Button: payload.Button } }
    : { command: "keyboard.keyUp", payload: { Key: payload.Key } };
}

/**
 * Chooses the path of every mouse and keyboard command: straight to the device over the `input` data
 * channel, or over the WebSocket. The channel is used once the device has confirmed that it handles
 * input there; older desktops never do. A channel that failed is not used again: the next connection
 * brings a new one.
 *
 * Never logs a message: it can be what somebody types.
 */
export class InputRouter {
  private channel: RTCDataChannel | null = null;
  private stopListening: (() => void) | null = null;
  private confirmed = false;
  private direct = false;
  /** The last command sent over the WebSocket, until its answer proves that it ran. */
  private lastRelayed: { id?: string; at: number } | null = null;
  /** Keys and buttons pressed over the WebSocket. Their release has to follow on the same path. */
  private readonly relayedHeld = new Set<string>();
  /** Keys and buttons pressed on the channel, with the command that releases each. */
  private readonly directHeld = new Map<string, InputMessage>();
  /** The WebSocket refused the last command and has not come back since. */
  private relayDown = false;
  /** Releases that could not be sent, by key or button. They go out once either path works. */
  private readonly owedReleases = new Map<string, InputMessage>();
  /** Input kept back until the last relayed command ran; it then goes over the channel. */
  private waiting: InputMessage[] = [];
  private waitTimer: ReturnType<typeof setTimeout> | null = null;
  /** Answers still expected on the channel, by id. A split text gets one for each part. */
  private readonly expected = new Map<string, number>();
  private readonly options: InputRouterOptions;

  constructor(options: InputRouterOptions) {
    this.options = options;
  }

  /** Takes over the channel of a new connection. */
  attach(channel: RTCDataChannel, pc: RTCPeerConnection): void {
    this.detach();
    const onMessage = (event: MessageEvent) => this.receive(event.data);
    const onClose = () => this.detach();
    const onStateChange = () => {
      if (LOST_STATES.includes(pc.connectionState)) this.detach();
    };
    channel.addEventListener("message", onMessage);
    channel.addEventListener("close", onClose);
    pc.addEventListener("connectionstatechange", onStateChange);
    this.channel = channel;
    this.stopListening = () => {
      channel.removeEventListener("message", onMessage);
      channel.removeEventListener("close", onClose);
      pc.removeEventListener("connectionstatechange", onStateChange);
    };
  }

  /**
   * Stops using the channel. The next command goes over the WebSocket, after the release of whatever
   * was held on the channel: its own release may have been lost with it.
   */
  detach(): void {
    if (this.direct) frontendLogger.log("info", "webrtc", "input_path", { path: "websocket" });
    this.stopListening?.();
    this.stopListening = null;
    this.channel = null;
    if (this.confirmed) this.options.onUsable?.(false);
    this.confirmed = false;
    this.direct = false;
    this.expected.clear();
    const releases = [...this.directHeld.values()];
    this.directHeld.clear();
    // With an id, so that the answer lets the next channel take over without a wait.
    for (const release of releases) this.relay({ id: generateUUID(), ...release });
    if (releases.length > 0) {
      this.options.onReleased?.(releases.map(({ command, payload }) => ({ type: command, payload })));
    }
    for (const message of this.takeWaiting()) this.relay(message);
  }

  /** Sends one command. */
  send(message: InputMessage): void {
    // First, so that leaving the channel does not release it a second time.
    const held = heldItem(message);
    if (held && !held.down) this.directHeld.delete(held.item);
    if (this.channel && this.confirmed && this.channel.readyState !== "open") this.detach();

    if (this.direct) {
      const unsent = this.sendDirect(message);
      if (unsent) this.relay(unsent);
      else if (held?.down) this.directHeld.set(held.item, releaseOf(message));
      else if (held) this.relayedHeld.delete(held.item); // ends a press from either path
    } else if (!this.confirmed || (this.relayedHeld.size > 0 && !this.relayDown)) {
      this.relay(message);
    } else if (this.relayDown || !this.lastRelayed || this.timeLeft(this.lastRelayed.at) <= 0) {
      this.goDirect();
      this.send(message);
    } else if (this.lastRelayed.id) {
      // Relayed input takes longer, so on the channel this command could overtake it.
      this.waiting.push(message);
      this.waitTimer ??= setTimeout(() => this.goDirect(), this.timeLeft(this.lastRelayed.at));
    } else {
      // Gets an id, and its answer then proves that everything before it ran.
      this.relay(message);
    }
  }

  /** Call for every answer that arrives over the WebSocket. */
  relayedAnswer(id: string): void {
    if (this.lastRelayed?.id !== id) return;
    this.lastRelayed = null;
    if (this.waiting.length > 0) this.goDirect();
  }

  /** Call when the WebSocket is connected again. */
  relayConnected(): void {
    this.relayDown = false;
    if (!this.direct) for (const release of this.takeOwedReleases()) this.relay(release);
  }

  private takeOwedReleases(): InputMessage[] {
    const owed = [...this.owedReleases.values()];
    this.owedReleases.clear();
    return owed;
  }

  private timeLeft(since: number): number {
    return since + RELAY_ANSWER_TIMEOUT_MS - performance.now();
  }

  private goDirect(): void {
    this.lastRelayed = null;
    this.direct = true;
    frontendLogger.log("info", "webrtc", "input_path", { path: "direct" });
    for (const message of [...this.takeOwedReleases(), ...this.takeWaiting()]) this.send(message);
  }

  private takeWaiting(): InputMessage[] {
    if (this.waitTimer) clearTimeout(this.waitTimer);
    this.waitTimer = null;
    const waiting = this.waiting;
    this.waiting = [];
    return waiting;
  }

  private relay(message: InputMessage): void {
    // Without an id there is no answer, and the switch would have to wait for the time limit.
    const sent = this.confirmed && !message.id ? { ...message, id: generateUUID() } : message;
    const held = heldItem(message);
    if (this.options.relay(sent)) {
      this.lastRelayed = { id: sent.id, at: performance.now() };
      if (held?.down) this.relayedHeld.add(held.item);
      else if (held) this.relayedHeld.delete(held.item);
      if (held) this.owedReleases.delete(held.item);
      return;
    }

    // Nothing sent before can overtake this any more, so what is held does not keep input here.
    this.relayDown = true;
    if (this.confirmed) {
      this.goDirect();
      this.send(message);
    } else if (held && !held.down && this.relayedHeld.has(held.item)) {
      // Not for a press that was refused too: a lone release can open a menu.
      this.owedReleases.set(held.item, message);
    }
  }

  /** Returns what could not be sent, if anything. */
  private sendDirect(message: InputMessage): InputMessage | null {
    const text = message.command === "keyboard.typeText" ? message.payload.Text : undefined;
    const parts =
      typeof text === "string" && text.length > MAX_TEXT_LENGTH
        ? splitText(text).map((Text) => ({ ...message, payload: { ...message.payload, Text } }))
        : [message];
    if (message.id) this.expected.set(message.id, parts.length);

    for (const [index, part] of parts.entries()) {
      try {
        this.channel!.send(JSON.stringify(part));
      } catch {
        this.detach();
        if (index === 0) return message;
        const rest = splitText(text as string).slice(index).join("");
        return { ...message, payload: { ...message.payload, Text: rest } };
      }
    }
    return null;
  }

  private receive(data: unknown): void {
    let message: Partial<InputAnswer> & { command?: unknown };
    try {
      message = JSON.parse(data as string);
    } catch {
      return;
    }
    if (!message || typeof message !== "object") return;
    if (message.command === "input.ready") {
      this.confirmed = true;
      this.options.onUsable?.(true);
      if (this.owedReleases.size > 0) this.goDirect(); // the WebSocket is still gone
      return;
    }

    const { id, status, result, error } = message;
    if (typeof id !== "string" || typeof status !== "string") return;
    const left = this.expected.get(id);
    if (left === undefined) return; // a later part of a text that already failed
    if (status !== "error" && left > 1) {
      this.expected.set(id, left - 1);
      return;
    }
    this.expected.delete(id);
    // The backend drops an empty result; with one, the page would show it as terminal output.
    this.options.onAnswer({
      id,
      status,
      ...(result != null && { result }),
      ...(error != null && { error }),
    });
  }
}
