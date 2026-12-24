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
  /** Sends one command over the WebSocket. */
  relay: (message: InputMessage) => void;
  /** Gets the answers that arrive on the data channel. */
  onAnswer: (answer: InputAnswer) => void;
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

  /** Stops using the channel. The next command goes over the WebSocket. */
  detach(): void {
    if (this.direct) frontendLogger.log("info", "webrtc", "input_path", { path: "websocket" });
    this.stopListening?.();
    this.stopListening = null;
    this.channel = null;
    this.confirmed = false;
    this.direct = false;
    this.expected.clear();
    for (const message of this.takeWaiting()) this.relay(message);
  }

  /** Sends one command. */
  send(message: InputMessage): void {
    if (this.channel && this.confirmed && this.channel.readyState !== "open") this.detach();

    if (this.direct) {
      const unsent = this.sendDirect(message);
      if (unsent) this.relay(unsent);
    } else if (!this.confirmed || this.relayedHeld.size > 0) {
      this.relay(message);
    } else if (!this.lastRelayed || this.timeLeft(this.lastRelayed.at) <= 0) {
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

  private timeLeft(since: number): number {
    return since + RELAY_ANSWER_TIMEOUT_MS - performance.now();
  }

  private goDirect(): void {
    this.lastRelayed = null;
    this.direct = true;
    frontendLogger.log("info", "webrtc", "input_path", { path: "direct" });
    for (const message of this.takeWaiting()) this.send(message);
  }

  private takeWaiting(): InputMessage[] {
    if (this.waitTimer) clearTimeout(this.waitTimer);
    this.waitTimer = null;
    const waiting = this.waiting;
    this.waiting = [];
    return waiting;
  }

  private relay(message: InputMessage): void {
    this.rememberHeld(message);
    // Without an id there is no answer, and the switch would have to wait for the time limit.
    const sent = this.confirmed && !message.id ? { ...message, id: generateUUID() } : message;
    this.lastRelayed = { id: sent.id, at: performance.now() };
    this.options.relay(sent);
  }

  private rememberHeld({ command, payload }: InputMessage): void {
    if (command === "keyboard.keyDown") this.relayedHeld.add(`key ${payload.Key}`);
    else if (command === "keyboard.keyUp") this.relayedHeld.delete(`key ${payload.Key}`);
    else if (command === "mouse.down") this.relayedHeld.add(`button ${payload.Button}`);
    else if (command === "mouse.up") this.relayedHeld.delete(`button ${payload.Button}`);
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
