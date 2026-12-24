import { useCallback, useLayoutEffect, useRef } from "react";
import type { CommandAction } from "src/pages/DeviceControl/types";

export interface UseHeldInputOptions {
  /** Sends one action. Returns false when it was not sent. */
  send: (action: CommandAction) => boolean;
  /** Whether the device reports that there is no picture. */
  screenUnavailable: boolean;
}

/**
 * Remembers the keys and mouse buttons held on the device and releases them when the picture is
 * lost: the input layer goes away then, so their own release never comes. The device releases them
 * too, but a key that repeats can be pressed again after that. This release follows the last press
 * on the same ordered channel.
 *
 * Returns `send` with the remembering added. All input has to go through it.
 */
export function useHeldInput({
  send,
  screenUnavailable,
}: UseHeldInputOptions): (action: CommandAction) => void {
  const keysRef = useRef<Set<unknown>>(new Set());
  const buttonsRef = useRef<Set<unknown>>(new Set());
  const sendRef = useRef(send);
  useLayoutEffect(() => {
    sendRef.current = send;
  });

  // A layout effect: the input layer went away in the same commit, so no press comes in between.
  useLayoutEffect(() => {
    if (!screenUnavailable) return;
    const keys = [...keysRef.current];
    const buttons = [...buttonsRef.current];
    keysRef.current.clear();
    buttonsRef.current.clear();
    for (const Key of keys) sendRef.current({ type: "keyboard.keyUp", payload: { Key } });
    for (const Button of buttons) sendRef.current({ type: "mouse.up", payload: { Button } });
  }, [screenUnavailable]);

  return useCallback(
    (action: CommandAction) => {
      if (!send(action)) return;
      switch (action.type) {
        case "keyboard.keyDown":
          keysRef.current.add(action.payload?.Key);
          break;
        case "keyboard.keyUp":
          keysRef.current.delete(action.payload?.Key);
          break;
        case "mouse.down":
          buttonsRef.current.add(action.payload?.Button);
          break;
        case "mouse.up":
          buttonsRef.current.delete(action.payload?.Button);
          break;
      }
    },
    [send],
  );
}
