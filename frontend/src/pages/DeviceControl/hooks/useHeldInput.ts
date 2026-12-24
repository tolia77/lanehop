import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react";
import type { CommandAction, HeldInput } from "src/pages/DeviceControl/types";

export interface UseHeldInputOptions {
  /** Sends one action. Returns false when it was not sent. */
  send: (action: CommandAction) => boolean;
  /** Whether the picture, and the input layer with it, is gone. */
  pictureLost: boolean;
}

export interface UseHeldInputReturn {
  /** `send` with the remembering added. All input has to go through it. */
  send: (action: CommandAction) => void;
  /** Releases what is held now. Does nothing for what is not. */
  release: (what: HeldInput) => void;
  /** Call with the releases that were already sent on another way. */
  forget: (released: CommandAction[]) => void;
  /** Changes whenever held keys were released all at once, so that no control shows one as held. */
  releases: number;
}

/** Shift, Ctrl, Alt and both Win keys, which are Cmd on a Mac. */
const MODIFIER_KEYS: unknown[] = [16, 17, 18, 91, 92];

/**
 * Remembers the keys and mouse buttons held on the device and releases them when their own release
 * may never come: the picture is lost and the input layer goes away, or the page loses the focus.
 * The device also releases them when the picture is lost, but a key that repeats can be pressed
 * again after that. This release follows the last press on the same ordered channel.
 */
export function useHeldInput({ send, pictureLost }: UseHeldInputOptions): UseHeldInputReturn {
  const keysRef = useRef<Set<unknown>>(new Set());
  const buttonsRef = useRef<Set<unknown>>(new Set());
  // What was released here while it was still pressed. Its own release may come after all, and a
  // second one is not harmless: on Windows it can open another context menu.
  const releasedEarlyRef = useRef<Set<string>>(new Set());
  const [releases, setReleases] = useState(0);
  const sendRef = useRef(send);
  useLayoutEffect(() => {
    sendRef.current = send;
  });

  const forgetItems = useCallback((keys: unknown[], buttons: unknown[]) => {
    for (const Key of keys) {
      if (keysRef.current.delete(Key)) releasedEarlyRef.current.add(`key ${Key}`);
    }
    for (const Button of buttons) {
      if (buttonsRef.current.delete(Button)) releasedEarlyRef.current.add(`button ${Button}`);
    }
  }, []);

  const release = useCallback(
    (what: HeldInput) => {
      const keys = [...keysRef.current].filter(
        (Key) => what !== "buttons" && (what !== "ordinaryKeys" || !MODIFIER_KEYS.includes(Key)),
      );
      const buttons = what === "all" || what === "buttons" ? [...buttonsRef.current] : [];
      if (what === "all" && keys.length > 0) setReleases((n) => n + 1);
      // Before sending, which can itself end in `forget`.
      forgetItems(keys, buttons);
      for (const Key of keys) sendRef.current({ type: "keyboard.keyUp", payload: { Key } });
      for (const Button of buttons) sendRef.current({ type: "mouse.up", payload: { Button } });
    },
    [forgetItems],
  );

  const forget = useCallback(
    (released: CommandAction[]) => {
      const keys = released.filter(({ type }) => type === "keyboard.keyUp").map((a) => a.payload?.Key);
      const buttons = released.filter(({ type }) => type === "mouse.up").map((a) => a.payload?.Button);
      if (keys.length > 0) setReleases((n) => n + 1);
      forgetItems(keys, buttons);
    },
    [forgetItems],
  );

  // A layout effect: the input layer went away in the same commit, so no press comes in between.
  useLayoutEffect(() => {
    if (pictureLost) release("all");
  }, [pictureLost, release]);

  useEffect(() => {
    const onBlur = () => release("all");
    // Switching apps on a phone hides the page without a blur.
    const onVisibilityChange = () => {
      if (document.visibilityState === "hidden") release("all");
    };
    window.addEventListener("blur", onBlur);
    document.addEventListener("visibilitychange", onVisibilityChange);
    return () => {
      window.removeEventListener("blur", onBlur);
      document.removeEventListener("visibilitychange", onVisibilityChange);
    };
  }, [release]);

  const sendAndRemember = useCallback(
    (action: CommandAction) => {
      const isKey = action.type.startsWith("keyboard.key");
      const item = isKey ? `key ${action.payload?.Key}` : `button ${action.payload?.Button}`;
      const isRelease = action.type === "keyboard.keyUp" || action.type === "mouse.up";
      if (isRelease && releasedEarlyRef.current.delete(item)) return;
      if (!send(action)) return;
      switch (action.type) {
        case "keyboard.keyDown":
          releasedEarlyRef.current.delete(item);
          keysRef.current.add(action.payload?.Key);
          break;
        case "keyboard.keyUp":
          keysRef.current.delete(action.payload?.Key);
          break;
        case "mouse.down":
          releasedEarlyRef.current.delete(item);
          buttonsRef.current.add(action.payload?.Button);
          break;
        case "mouse.up":
          buttonsRef.current.delete(action.payload?.Button);
          break;
      }
    },
    [send],
  );

  return { send: sendAndRemember, release, forget, releases };
}
