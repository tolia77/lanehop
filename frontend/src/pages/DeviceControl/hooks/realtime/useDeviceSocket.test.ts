import { renderHook, act } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useDeviceSocket } from "./useDeviceSocket";
import { makeMockConsumer, type MockConsumer } from "./__tests__/mockConsumer";

function setup(c: MockConsumer | null) {
  const onSignaling = vi.fn();
  const onTerminalOutput = vi.fn();
  const onCommandResult = vi.fn();
  const onProcessList = vi.fn();
  const onAnswer = vi.fn();
  const onConnected = vi.fn();
  const hook = renderHook(() =>
    useDeviceSocket(c as never, {
      onSignaling,
      onTerminalOutput,
      onCommandResult,
      onProcessList,
      onAnswer,
      onConnected,
    }),
  );
  return { hook, onSignaling, onTerminalOutput, onCommandResult, onProcessList, onAnswer, onConnected };
}

describe("useDeviceSocket (consumer)", () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it("subscribes to CommandChannel and tracks connected", () => {
    const c = makeMockConsumer();
    const { hook } = setup(c);
    expect(c.records.map((r) => r.channel)).toContain("CommandChannel");
    expect(hook.result.current.connected).toBe(false);
    act(() => c.emitConnected("CommandChannel"));
    expect(hook.result.current.connected).toBe(true);
    act(() => c.emitDisconnected("CommandChannel", true));
    expect(hook.result.current.connected).toBe(false);
  });

  it("routes webrtc signaling to onSignaling", () => {
    const c = makeMockConsumer();
    const { onSignaling } = setup(c);
    act(() =>
      c.emitReceived("CommandChannel", { command: "webrtc.answer", payload: { sdp: "x" } }),
    );
    expect(onSignaling).toHaveBeenCalledWith("webrtc.answer", { sdp: "x" });
  });

  it("routes webrtc.audio_status to onSignaling", () => {
    const c = makeMockConsumer();
    const { onSignaling } = setup(c);
    act(() =>
      c.emitReceived("CommandChannel", {
        command: "webrtc.audio_status",
        payload: { state: "capturing" },
      }),
    );
    expect(onSignaling).toHaveBeenCalledWith("webrtc.audio_status", { state: "capturing" });
  });

  it("routes terminal.output to onTerminalOutput", () => {
    const c = makeMockConsumer();
    const { onTerminalOutput } = setup(c);
    act(() =>
      c.emitReceived("CommandChannel", {
        command: "terminal.output",
        payload: { data: "ls\n", sessionId: "s1", stream: "stdout" },
      }),
    );
    expect(onTerminalOutput).toHaveBeenCalledWith("ls\n", "s1", "stdout");
  });

  it("routes a process-list result to onProcessList when id was registered", () => {
    const c = makeMockConsumer();
    const { hook, onProcessList } = setup(c);
    act(() => hook.result.current.registerPendingCommand("cmd-1", "terminal.listProcesses"));
    act(() =>
      c.emitReceived("CommandChannel", {
        id: "cmd-1",
        status: "ok",
        result: [{ Pid: 1, Name: "init" }],
      }),
    );
    expect(onProcessList).toHaveBeenCalledWith([{ Pid: 1, Name: "init" }], "cmd-1");
  });

  it("passes an error reply on with its text and the command it answers", () => {
    const c = makeMockConsumer();
    const { hook, onCommandResult, onProcessList } = setup(c);
    act(() => hook.result.current.registerPendingCommand("cmd-1", "power.sleep"));
    act(() =>
      c.emitReceived("CommandChannel", { id: "cmd-1", status: "error", error: "not allowed" }),
    );
    expect(onCommandResult).toHaveBeenCalledExactlyOnceWith(
      "cmd-1", "error", "not allowed", "power.sleep",
    );
    expect(onProcessList).not.toHaveBeenCalled();
  });

  it("ends a failed process list with an empty one", () => {
    const c = makeMockConsumer();
    const { hook, onCommandResult, onProcessList } = setup(c);
    act(() => hook.result.current.registerPendingCommand("cmd-1", "terminal.listProcesses"));
    act(() => c.emitReceived("CommandChannel", { id: "cmd-1", status: "error", error: "denied" }));
    expect(onCommandResult).toHaveBeenCalledWith(
      "cmd-1", "error", "denied", "terminal.listProcesses",
    );
    expect(onProcessList).toHaveBeenCalledExactlyOnceWith([], "cmd-1");
  });

  it("forgets a command once it is answered, with or without a result", () => {
    const c = makeMockConsumer();
    const { hook, onCommandResult } = setup(c);
    act(() => {
      hook.result.current.registerPendingCommand("cmd-1", "power.lock");
      hook.result.current.registerPendingCommand("cmd-2", "power.lock");
    });
    act(() => {
      c.emitReceived("CommandChannel", { id: "cmd-1", status: "success", result: "ok" });
      // The backend drops an empty result.
      c.emitReceived("CommandChannel", { id: "cmd-2", status: "success" });
    });
    expect(onCommandResult).toHaveBeenCalledExactlyOnceWith("cmd-1", "success", "ok", "power.lock");

    for (const id of ["cmd-1", "cmd-2"]) {
      act(() => c.emitReceived("CommandChannel", { id, status: "error", error: "late" }));
      expect(onCommandResult).toHaveBeenLastCalledWith(id, "error", "late", undefined);
    }
  });

  it("reports every answer by its id, with or without a result", () => {
    const c = makeMockConsumer();
    const { onAnswer } = setup(c);
    act(() => {
      c.emitReceived("CommandChannel", { id: "a", status: "success" });
      c.emitReceived("CommandChannel", { id: "b", status: "error", error: "no" });
      c.emitReceived("CommandChannel", { command: "terminal.output", payload: { data: "x" } });
    });
    expect(onAnswer.mock.calls).toEqual([["a"], ["b"]]);
  });

  it("handles an answer from another way like one from the socket, without reporting it", () => {
    const { hook, onCommandResult, onAnswer } = setup(makeMockConsumer());
    act(() => hook.result.current.registerPendingCommand("cmd-1", "mouse.move"));
    act(() => hook.result.current.handleAnswer({ id: "cmd-1", status: "error", error: "refused" }));
    expect(onCommandResult).toHaveBeenCalledExactlyOnceWith("cmd-1", "error", "refused", "mouse.move");
    expect(onAnswer).not.toHaveBeenCalled();
  });

  it("sends heartbeat every 15s while connected", () => {
    const c = makeMockConsumer();
    setup(c);
    act(() => c.emitConnected("CommandChannel"));
    const sub = c.records.find((r) => r.channel === "CommandChannel")!.sub;
    act(() => vi.advanceTimersByTime(15_000));
    expect(sub.send).toHaveBeenCalledWith({ command: "heartbeat" });
  });

  it("sendMessagePayload forwards the object via subscription.send", () => {
    const c = makeMockConsumer();
    const { hook } = setup(c);
    act(() => hook.result.current.sendMessagePayload({ command: "mouse.move", payload: { x: 1 } }));
    const sub = c.records.find((r) => r.channel === "CommandChannel")!.sub;
    expect(sub.send).toHaveBeenCalledWith({ command: "mouse.move", payload: { x: 1 } });
  });

  it("counts nothing as sent from a refusal until the subscription is confirmed again", () => {
    const c = makeMockConsumer();
    const { hook, onConnected } = setup(c);
    const { sub } = c.records.find((r) => r.channel === "CommandChannel")!;
    const send = () => hook.result.current.sendMessagePayload({ command: "keyboard.keyUp" });
    act(() => c.emitConnected("CommandChannel"));
    expect(send()).toBe(true);
    sub.send.mockReturnValueOnce(false);
    expect(send()).toBe(false);
    // The socket is open again, but the backend does not listen yet.
    expect(send()).toBe(false);

    // A stale socket is replaced without a report of its loss.
    act(() => c.emitConnected("CommandChannel", true));
    expect(onConnected).toHaveBeenCalledTimes(2);
    expect(send()).toBe(true);
  });
});
