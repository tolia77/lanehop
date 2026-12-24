import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  makeChannelStub,
  makeRtcStub,
} from "src/pages/DeviceControl/hooks/realtime/__tests__/rtcStub";
import { frontendLogger } from "src/utils/logger";
import { InputRouter, isInput, splitText, type InputMessage } from "./InputRouter";

const READY = { command: "input.ready" };
const move = (X: number, id?: string): InputMessage => ({
  ...(id && { id }),
  command: "mouse.move",
  payload: { X, Y: 0 },
});
const text = (Text: string, id?: string): InputMessage => ({
  ...(id && { id }),
  command: "keyboard.typeText",
  payload: { Text },
});

function setup() {
  const relay = vi.fn<(message: InputMessage) => boolean>(() => true);
  const onAnswer = vi.fn();
  const onReleased = vi.fn();
  const router = new InputRouter({ relay, onAnswer, onReleased });
  /** Connects a new peer; its channel is open but not confirmed. */
  const connect = () => {
    const channel = makeChannelStub("input");
    const pc = makeRtcStub();
    router.attach(channel as never, pc as never);
    channel.emitOpen();
    return { channel, pc };
  };
  const connection = connect();
  const direct = (channel = connection.channel) =>
    channel.send.mock.calls.map(([data]) => JSON.parse(data) as InputMessage);
  const relayed = () => relay.mock.calls.map(([message]) => message);
  return { router, relay, onAnswer, onReleased, connect, ...connection, direct, relayed };
}

describe("InputRouter", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it("counts only mouse and keyboard commands as input", () => {
    const types = ["mouse.move", "keyboard.typeText", "terminal.execute", "webrtc.stop", "mouse"];
    expect(types.filter((type) => isInput({ type }))).toEqual(["mouse.move", "keyboard.typeText"]);
  });

  it("sends every kind of input once on the confirmed channel, unchanged", () => {
    const { router, channel, relay, direct } = setup();
    channel.emitMessage(READY);
    const messages: InputMessage[] = [
      move(1),
      { id: "c", command: "mouse.click", payload: { Button: 0 } },
      { command: "mouse.scroll", payload: { Clicks: 1 } },
      { command: "keyboard.keyDown", payload: { Key: 65 } },
      { command: "keyboard.keyUp", payload: { Key: 65 } },
      text("hi", "t"),
    ];
    messages.forEach((message) => router.send(message));

    expect(direct()).toEqual(messages);
    expect(relay).not.toHaveBeenCalled();
  });

  it("leaves input on the WebSocket, unchanged, until the device confirms", () => {
    const { router, channel, direct, relayed } = setup();
    router.send(move(1));
    channel.emitMessage({ command: "something.else" });
    channel.emitMessage("not JSON");
    channel.emitMessage("null");
    router.send(move(2));

    expect(relayed()).toEqual([move(1), move(2)]);
    expect(direct()).toEqual([]);
  });

  describe("changes to the channel", () => {
    it("once the last relayed input is answered, and keeps the order meanwhile", () => {
      const { router, channel, direct, relayed } = setup();
      router.send(move(1));
      channel.emitMessage(READY);
      router.send(move(2));
      const [, second] = relayed();
      expect(second).toEqual({ ...move(2), id: expect.any(String) });

      router.send(move(3));
      router.relayedAnswer("somebody else's");
      router.send(move(4));
      expect(direct()).toEqual([]);

      router.relayedAnswer(second.id!);
      router.send(move(5));
      expect(direct()).toEqual([move(3), move(4), move(5)]);
      expect(relayed()).toHaveLength(2);
    });

    it("also while the pointer never rests", () => {
      const { router, channel, direct, relayed } = setup();
      for (let i = 0; i < 100; i++) {
        if (i === 10) channel.emitMessage(READY);
        const { id } = relayed().at(-1) ?? {};
        if (i === 30) router.relayedAnswer(id!);
        router.send(move(i));
        vi.advanceTimersByTime(16);
      }
      expect(relayed().map((m) => m.payload.X)).toEqual([...Array(11).keys()]);
      expect(direct().map((m) => m.payload.X)).toEqual([...Array(100).keys()].slice(11));
    });

    it("at once when the last relayed input was answered before the confirmation", () => {
      const { router, channel, direct } = setup();
      router.send(move(1, "a"));
      router.relayedAnswer("a");
      channel.emitMessage(READY);
      router.send(move(2));
      expect(direct()).toEqual([move(2)]);
    });

    it("after 2 s without an answer", () => {
      const { router, channel, direct } = setup();
      router.send(move(1, "lost"));
      channel.emitMessage(READY);
      vi.advanceTimersByTime(500);
      router.send(move(2));
      vi.advanceTimersByTime(1499);
      router.send(move(3));
      expect(direct()).toEqual([]);
      vi.advanceTimersByTime(1);
      expect(direct()).toEqual([move(2), move(3)]);
    });

    it("sends what was kept back over the WebSocket when the channel closes first", () => {
      const { router, channel, direct, relayed } = setup();
      router.send(move(1, "a"));
      channel.emitMessage(READY);
      router.send(move(2));
      router.send(move(3));
      channel.emitClose();
      vi.advanceTimersByTime(5000);
      expect(relayed()).toEqual([move(1, "a"), move(2), move(3)]);
      expect(direct()).toEqual([]);
    });

    it("not while something pressed over the WebSocket is held", () => {
      const { router, channel, direct, relayed } = setup();
      const down = { command: "keyboard.keyDown", payload: { Key: 16 } };
      const up = { id: "up", command: "keyboard.keyUp", payload: { Key: 16 } };
      router.send(down);
      channel.emitMessage(READY);
      vi.advanceTimersByTime(5000);
      router.send(up);
      expect(relayed()).toEqual([down, up]);

      router.relayedAnswer("up");
      router.send(move(1));
      expect(direct()).toEqual([move(1)]);
    });
  });

  describe("goes back to the WebSocket", () => {
    const direct = () => {
      const kit = setup();
      kit.channel.emitMessage(READY);
      kit.router.send(move(1));
      expect(kit.direct()).toEqual([move(1)]);
      return kit;
    };

    it.each<[string, (kit: ReturnType<typeof direct>) => void]>([
      ["the channel closes", ({ channel }) => channel.emitClose()],
      ["the channel is closing", ({ channel }) => { channel.readyState = "closing"; }],
      ["the peer is disconnected", ({ pc }) => pc.emitConnectionState("disconnected")],
      ["the peer failed", ({ pc }) => pc.emitConnectionState("failed")],
      ["the connection is cleaned up", ({ router }) => router.detach()],
      ["sending throws", ({ channel }) => channel.send.mockImplementationOnce(() => { throw new Error("full"); })],
    ])("when %s, also with something held, and stays there", (_name, lose) => {
      const kit = direct();
      lose(kit);
      kit.channel.send.mockClear();
      kit.router.send(move(2, "x"));
      kit.pc.emitConnectionState("connected");
      kit.channel.emitMessage(READY);
      vi.advanceTimersByTime(5000);
      kit.router.send(move(3));

      expect(kit.relayed()).toEqual([move(2, "x"), move(3)]);
    });

    const shift = { command: "keyboard.keyDown", payload: { Key: 16 } };
    const left = { command: "mouse.down", payload: { Button: 0 } };
    const shiftUp = { command: "keyboard.keyUp", payload: { Key: 16 } };
    const leftUp = { command: "mouse.up", payload: { Button: 0 } };
    const withId = (message: InputMessage) => ({ ...message, id: expect.any(String) });

    it.each<[string, (kit: ReturnType<typeof direct>) => void]>([
      ["the peer is disconnected", ({ pc }) => pc.emitConnectionState("disconnected")],
      ["the channel closes", ({ channel }) => channel.emitClose()],
      ["the channel is closing", ({ channel }) => { channel.readyState = "closing"; }],
      ["sending throws", ({ channel }) => channel.send.mockImplementationOnce(() => { throw new Error("full"); })],
    ])("releasing what is held there once, before new input, when %s", (_name, lose) => {
      const kit = direct();
      [shift, shift, left].forEach((message) => kit.router.send(message));
      lose(kit);
      kit.router.send(move(2));
      kit.pc.emitConnectionState("failed");
      kit.router.detach();

      expect(kit.relayed()).toEqual([withId(shiftUp), withId(leftUp), move(2)]);
      expect(kit.onReleased).toHaveBeenCalledTimes(1);
    });

    it("releasing nothing that was already let go", () => {
      const kit = direct();
      [shift, left, leftUp, shiftUp].forEach((message) => kit.router.send(message));
      kit.channel.emitClose();
      expect(kit.relay).not.toHaveBeenCalled();
      expect(kit.onReleased).not.toHaveBeenCalled();
    });

    it("with one release when it is the release that cannot be sent", () => {
      const kit = direct();
      kit.router.send(shift);
      kit.channel.send.mockImplementationOnce(() => { throw new Error("full"); });
      kit.router.send(shiftUp);
      expect(kit.relayed()).toEqual([shiftUp]);
    });

    it("with a press that cannot be sent, and without a release for it", () => {
      const kit = direct();
      kit.channel.send.mockImplementationOnce(() => { throw new Error("full"); });
      kit.router.send(shift);
      expect(kit.relayed()).toEqual([shift]);
      expect(kit.onReleased).not.toHaveBeenCalled();
    });

    it("until a new connection is confirmed, whatever was held on the old channel", () => {
      const kit = direct();
      kit.router.send({ command: "keyboard.keyDown", payload: { Key: 67 } });
      kit.channel.emitClose();
      kit.router.relayedAnswer(kit.relayed()[0].id!);
      const next = kit.connect();
      next.channel.emitMessage(READY);
      kit.router.send(move(3));
      expect(kit.direct(next.channel)).toEqual([move(3)]);
    });

    it("until a new connection is confirmed", () => {
      const kit = direct();
      kit.channel.emitClose();
      const next = kit.connect();
      kit.router.send(move(2, "x"));
      kit.router.relayedAnswer("x");
      next.channel.emitMessage(READY);
      kit.router.send(move(3));
      expect(kit.direct(next.channel)).toEqual([move(3)]);
    });

    it("with the rest of a long text when sending fails in the middle", () => {
      const kit = direct();
      const long = "a".repeat(16_000) + "b".repeat(16_000) + "c";
      kit.channel.send.mockImplementationOnce(() => {}).mockImplementationOnce(() => { throw new Error("full"); });
      kit.router.send(text(long, "t"));
      expect(kit.relayed()).toEqual([text("b".repeat(16_000) + "c", "t")]);
    });
  });

  describe("answers from the channel", () => {
    it("are handed on without an empty result, and only with an id that was sent", () => {
      const { router, channel, onAnswer } = setup();
      channel.emitMessage(READY);
      router.send(move(1, "ok"));
      router.send(move(2, "bad"));
      channel.emitMessage({ id: "ok", status: "success", result: null });
      channel.emitMessage({ id: "bad", status: "error", error: "refused", command: "webrtc.answer" });
      channel.emitMessage({ id: "ok", status: "success", result: null });
      channel.emitMessage({ id: "unknown", status: "success" });
      channel.emitMessage({ command: "webrtc.answer", payload: {} });

      expect(onAnswer.mock.calls.map(([answer]) => answer)).toEqual([
        { id: "ok", status: "success" },
        { id: "bad", status: "error", error: "refused" },
      ]);
    });
  });

  describe("a long text", () => {
    const LONG = "я😀b".repeat(75_000); // 300,000 characters

    it("is split into messages the channel can hold, and nothing is lost", () => {
      const { router, channel, direct } = setup();
      channel.emitMessage(READY);
      router.send(text(LONG, "t"));
      router.send(text("\u0001".repeat(16_000)));

      const parts = direct().slice(0, -1);
      expect(LONG).toHaveLength(300_000);
      expect(parts.map((part) => part.payload.Text).join("") === LONG).toBe(true);
      expect(parts.every((part) => part.id === "t")).toBe(true);
      for (const [data] of channel.send.mock.calls) {
        expect(new TextEncoder().encode(data).length).toBeLessThan(262_144);
      }
    });

    it("never splits a surrogate pair", () => {
      const parts = splitText("a" + "😀".repeat(20_000));
      expect(parts[0]).toHaveLength(15_999);
      expect(parts.some((part) => /[\uD800-\uDBFF]$/.test(part))).toBe(false);
    });

    it.each([
      ["success after the last part", {}, { id: "t", status: "success" }],
      ["the first error", { 1: "first", 3: "second" }, { id: "t", status: "error", error: "first" }],
      ["an error of the last part", { 18: "late" }, { id: "t", status: "error", error: "late" }],
    ])("is answered once: %s", (_name, errors: Record<number, string>, expected) => {
      const { router, channel, direct, onAnswer } = setup();
      channel.emitMessage(READY);
      router.send(text(LONG, "t"));
      const count = direct().length;
      expect(count).toBe(19);
      for (let i = 0; i < count; i++) {
        if (i === count - 1 && !Object.keys(errors).length) expect(onAnswer).not.toHaveBeenCalled();
        channel.emitMessage(
          errors[i]
            ? { id: "t", status: "error", error: errors[i] }
            : { id: "t", status: "success", result: null },
        );
      }
      expect(onAnswer.mock.calls).toEqual([[expected]]);
    });
  });

  describe("without the WebSocket", () => {
    const shift = (dir: "Down" | "Up") => ({ command: `keyboard.key${dir}`, payload: { Key: 16 } });

    it("sends a release that got lost once the WebSocket is back, before anything newer", () => {
      const { router, relay, relayed } = setup();
      router.send(shift("Down"));
      relay.mockReturnValue(false);
      router.send(shift("Up"));
      router.send(move(1));
      relay.mockClear().mockReturnValue(true);

      router.relayConnected();
      router.relayConnected();
      router.send(move(2));
      expect(relayed()).toEqual([shift("Up"), move(2)]);
    });

    it("never sends the release of a press that was refused itself", () => {
      const { router, relay } = setup();
      relay.mockReturnValue(false);
      router.send(shift("Down"));
      router.send(shift("Up"));
      relay.mockClear();
      router.relayConnected();
      expect(relay).not.toHaveBeenCalled();
    });

    it("reports only its own releases when the channel is lost too", () => {
      const { router, channel, relay, onReleased } = setup();
      router.send(shift("Down"));
      channel.emitMessage(READY);
      relay.mockReturnValue(false);
      router.send({ command: "keyboard.keyDown", payload: { Key: 67 } });
      channel.emitClose();
      expect(onReleased.mock.calls).toEqual([[[{ type: "keyboard.keyUp", payload: { Key: 67 } }]]]);
      // Shift is still held, and its release still counts.
      router.send(shift("Up"));
      relay.mockClear().mockReturnValue(true);
      router.relayConnected();
      expect(relay.mock.calls.map(([m]) => m.payload.Key).sort()).toEqual([16]);
    });

    it("goes over to the confirmed channel at once, also with something held", () => {
      const { router, channel, relay, direct } = setup();
      router.send(shift("Down"));
      channel.emitMessage(READY);
      relay.mockReturnValue(false);
      router.send(move(1));
      router.send(shift("Up"));
      expect(direct().map((m) => m.command)).toEqual(["mouse.move", "keyboard.keyUp"]);
    });

    it("sends a release that got lost on a channel that is confirmed later", () => {
      const { router, channel, relay, direct } = setup();
      router.send(shift("Down"));
      relay.mockReturnValue(false);
      router.send(shift("Up"));
      channel.emitMessage(READY);
      expect(direct()).toEqual([shift("Up")]);
    });
  });

  it("logs no content on either path, also when sending fails", () => {
    const log = vi.spyOn(frontendLogger, "log");
    const spies = (["log", "info", "warn", "error"] as const).map((method) =>
      vi.spyOn(console, method).mockImplementation(() => {}),
    );
    const { router, channel } = setup();
    router.send(text("secret", "a"));
    router.relayedAnswer("a");
    channel.emitMessage(READY);
    router.send(text("secret", "b"));
    channel.emitMessage({ id: "b", status: "error", error: "secret" });
    channel.send.mockImplementationOnce(() => { throw new Error("secret"); });
    router.send(text("secret"));

    const logged = JSON.stringify([log, ...spies].map((spy) => spy.mock.calls));
    expect(logged).toContain("input_path");
    expect(logged).not.toContain("secret");
  });
});
