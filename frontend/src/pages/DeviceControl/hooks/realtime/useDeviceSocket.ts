import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { ProcessInfo } from "src/pages/DeviceControl/hooks/state/useTerminalSession";
import type { CableConsumerLike } from "./useCableConsumer";
import type { InputAnswer } from "src/pages/DeviceControl/services/input/InputRouter";
import { frontendLogger } from "src/utils/logger";

function stringifyResult(val: unknown): string {
  try {
    if (val === null || val === undefined) return String(val);
    if (typeof val === "string") return val;
    if (typeof val === "object") return JSON.stringify(val, null, 2);
    return String(val);
  } catch {
    try {
      return String(val);
    } catch {
      return "";
    }
  }
}

interface InnerMessage {
  id?: string;
  command?: string;
  payload?: Record<string, unknown>;
  status?: string;
  result?: string | number | boolean | null | Record<string, unknown> | Array<unknown>;
  /** Sent instead of `result` when `status` is "error". */
  error?: unknown;
}

interface CommandSubscription {
  /** ActionCable returns false when the connection is closed. */
  send: (data: object) => boolean | void;
  unsubscribe: () => void;
}

export interface UseDeviceSocketCallbacks {
  onSignaling: (command: string, payload: Record<string, unknown>) => void;
  onTerminalOutput: (chunk: string, sessionId: string, stream: string) => void;
  /**
   * `result` holds the error text when `status` is "error". `command` is the command this page sent
   * under that id, or undefined when it sent none (every tab of the owner gets every reply).
   */
  onCommandResult: (
    id: string,
    status: string,
    result: string,
    command: string | undefined,
  ) => void;
  onProcessList: (procs: ProcessInfo[], id: string) => void;
  /** Every answer that arrives over the WebSocket, also one without a result. */
  onAnswer: (id: string) => void;
  /** Every time the subscription is confirmed, also when no loss was reported before. */
  onConnected: () => void;
}

export interface UseDeviceSocketReturn {
  connected: boolean;
  sendMessage: (command: string, payload: Record<string, unknown>) => void;
  /** Returns false when it was not sent, because there is no connection. */
  sendMessagePayload: (payloadObj: unknown) => boolean;
  registerPendingCommand: (id: string, type: string) => void;
  /** Handles an answer that arrived on another way than the WebSocket. */
  handleAnswer: (answer: InputAnswer) => void;
}

/**
 * Owns the CommandChannel subscription over the shared ActionCable consumer:
 * the inbound message router (signaling / terminal output / command results /
 * process list), the 15s app-level heartbeat (drives the device "used" presence
 * TTL on the backend), and outbound command dispatch. Connection lifecycle and
 * token refresh live in useCableConsumer.
 */
export function useDeviceSocket(
  consumer: CableConsumerLike | null,
  callbacks: UseDeviceSocketCallbacks,
): UseDeviceSocketReturn {
  const { onSignaling, onTerminalOutput, onCommandResult, onProcessList, onAnswer, onConnected } =
    callbacks;

  // Stale-closure ref mirrors so the router always calls the latest callbacks
  // without re-subscribing.
  const onSignalingRef = useRef(onSignaling);
  useEffect(() => { onSignalingRef.current = onSignaling; }, [onSignaling]);
  const onTerminalOutputRef = useRef(onTerminalOutput);
  useEffect(() => { onTerminalOutputRef.current = onTerminalOutput; }, [onTerminalOutput]);
  const onCommandResultRef = useRef(onCommandResult);
  useEffect(() => { onCommandResultRef.current = onCommandResult; }, [onCommandResult]);
  const onProcessListRef = useRef(onProcessList);
  useEffect(() => { onProcessListRef.current = onProcessList; }, [onProcessList]);

  const onAnswerRef = useRef(onAnswer);
  useEffect(() => { onAnswerRef.current = onAnswer; }, [onAnswer]);

  const onConnectedRef = useRef(onConnected);
  useEffect(() => { onConnectedRef.current = onConnected; }, [onConnected]);

  // From a refused message until the subscription is confirmed again. The socket opens earlier, but
  // the backend drops what arrives before that.
  const refusedRef = useRef(false);
  const pendingCommandsRef = useRef<Map<string, string>>(new Map());
  const subRef = useRef<CommandSubscription | null>(null);
  const heartbeatInterval = useRef<ReturnType<typeof setInterval> | null>(null);
  const [connected, setConnected] = useState(false);

  const routeMessage = useCallback((inner: unknown) => {
    try {
      if (!inner || typeof inner !== "object") return;
      const msg = inner as InnerMessage;
      // Log command type only — never the message body/params (may carry clipboard/terminal/file data).
      frontendLogger.log('info', 'command', 'message_received', { command: msg.command });
      const cmd = msg.command;
      const payload = msg.payload ?? {};
      const originalCmd = msg.id ? pendingCommandsRef.current.get(msg.id) : undefined;

      if (
        cmd === "webrtc.answer" ||
        cmd === "webrtc.ice_candidate" ||
        cmd === "webrtc.audio_status" ||
        cmd === "webrtc.display_status" ||
        cmd === "webrtc.clipboard_status"
      ) {
        onSignalingRef.current(cmd, payload);
        return;
      }

      if (cmd === "terminal.output") {
        const p = payload as Record<string, unknown>;
        const chunk = p.data as string;
        const sessionId = p.sessionId as string;
        const stream = (p.stream as string) || "stdout";
        if (chunk) onTerminalOutputRef.current(chunk, sessionId || "stream", stream);
        return;
      }

      if (!msg.status || !msg.id) return;
      // Before the check below: a command without a result is answered without a `result` key.
      pendingCommandsRef.current.delete(msg.id);

      const failed = msg.status === "error";
      if (failed || Object.prototype.hasOwnProperty.call(msg, "result")) {
        const text = stringifyResult(failed ? (msg.error ?? msg.result ?? "") : msg.result);
        onCommandResultRef.current(msg.id, msg.status, text, originalCmd);
        const isProc = (r: unknown): r is ProcessInfo =>
          !!r &&
          typeof r === "object" &&
          "Pid" in (r as Record<string, unknown>) &&
          "Name" in (r as Record<string, unknown>);
        if (originalCmd === "terminal.listProcesses") {
          if (Array.isArray(msg.result)) {
            onProcessListRef.current(msg.result.filter(isProc), msg.id);
          } else {
            onProcessListRef.current([], msg.id);
          }
        }
      }
    } catch (e) {
      console.warn("Failed to process inner message", e);
    }
  }, []);

  useEffect(() => {
    if (!consumer) return;

    const sub = consumer.subscriptions.create(
      { channel: "CommandChannel" },
      {
        connected: () => {
          setConnected(true);
          refusedRef.current = false;
          onConnectedRef.current();
          frontendLogger.log('info', 'command', 'socket_connected', {});
          // App-level heartbeat: backend derives the device "used" status from a
          // TTL'd cache entry refreshed by these. ActionCable's own ping does
          // not trigger it.
          if (heartbeatInterval.current) clearInterval(heartbeatInterval.current);
          heartbeatInterval.current = setInterval(() => {
            subRef.current?.send({ command: "heartbeat" });
          }, 15000);
        },
        disconnected: () => {
          setConnected(false);
          frontendLogger.log('info', 'command', 'socket_disconnected', {});
          if (heartbeatInterval.current) {
            clearInterval(heartbeatInterval.current);
            heartbeatInterval.current = null;
          }
        },
        received: (data: unknown) => {
          routeMessage(data);
          const { id, status } = (data ?? {}) as InnerMessage;
          if (id && status) onAnswerRef.current(id);
        },
      },
    ) as CommandSubscription;
    subRef.current = sub;

    return () => {
      sub.unsubscribe();
      subRef.current = null;
      if (heartbeatInterval.current) {
        clearInterval(heartbeatInterval.current);
        heartbeatInterval.current = null;
      }
      setConnected(false);
    };
  }, [consumer, routeMessage]);

  const sendMessagePayload = useCallback((payloadObj: unknown) => {
    if (refusedRef.current) return false;
    const sent = subRef.current ? subRef.current.send(payloadObj as object) !== false : false;
    refusedRef.current = !sent;
    return sent;
  }, []);

  const sendMessage = useCallback(
    (command: string, payload: Record<string, unknown>) => {
      subRef.current?.send({ command, payload });
    },
    [],
  );

  const registerPendingCommand = useCallback((id: string, type: string) => {
    pendingCommandsRef.current.set(id, type);
    // Bound the map so a long session issuing commands that never get a
    // response cannot grow it without limit (parity with the original hook).
    if (pendingCommandsRef.current.size > 200) {
      const firstKey = pendingCommandsRef.current.keys().next().value as
        | string
        | undefined;
      if (firstKey) pendingCommandsRef.current.delete(firstKey);
    }
  }, []);

  return useMemo(
    () => ({
      connected,
      sendMessage,
      sendMessagePayload,
      registerPendingCommand,
      handleAnswer: routeMessage,
    }),
    [connected, sendMessage, sendMessagePayload, registerPendingCommand, routeMessage],
  );
}
