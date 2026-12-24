import { useRef, useLayoutEffect } from "react";
import type { CommandAction } from "src/pages/DeviceControl/types";

export interface VirtualCursorOptions {
  addAction: (action: CommandAction) => void;
  /** While true nothing is sent. Once it ends, the device's pointer counts as being elsewhere. */
  disabled: boolean;
}

/** Clamp v to the inclusive range [min, max]. */
function clamp(v: number, min: number, max: number): number {
  return Math.max(min, Math.min(max, v));
}

/**
 * Pure helper: given a current accumulated position, a previous pointer client
 * position, and new pointer client coordinates, compute the next accumulated
 * position (clamped to [0,nW]×[0,nH]) and the new prev value.
 *
 * The object-contain scale factor (displayed-px per remote-px) is:
 *   scale = Math.min(rect.width / nW, rect.height / nH)
 *
 * A finger delta measured in displayed CSS px must be DIVIDED by scale to
 * produce the equivalent remote-px delta. This means dragging the finger
 * across the full displayed video width/height moves the cursor by exactly
 * the full remote dimension — an absolute-touchpad feel.
 *
 * If scale is zero or negative (container not yet laid out), the position is
 * returned unchanged to avoid NaN/Infinity emission.
 *
 * Exported so it can be unit-tested independently of the React hook.
 */
export function accumulate(
  pos: { x: number; y: number },
  prev: { x: number; y: number },
  clientX: number,
  clientY: number,
  rect: Pick<DOMRect, "width" | "height">,
  nW: number,
  nH: number,
): { nextPos: { x: number; y: number }; nextPrev: { x: number; y: number } } {
  const scale = Math.min(rect.width / nW, rect.height / nH);
  const nextPrev = { x: clientX, y: clientY };
  if (scale <= 0) {
    return { nextPos: pos, nextPrev };
  }
  const dx = clientX - prev.x;
  const dy = clientY - prev.y;
  return {
    nextPos: {
      x: clamp(pos.x + dx / scale, 0, nW),
      y: clamp(pos.y + dy / scale, 0, nH),
    },
    nextPrev,
  };
}

/**
 * useVirtualCursor
 *
 * Translates one-finger pointer deltas into a clamped absolute remote cursor
 * position and emits rAF-coalesced mouse.move actions through the injected
 * addAction (which enforces the canSend permission gate).
 *
 * The cursor starts at the remote screen center ({nW/2, nH/2}) and accumulates
 * finger deltas. Each delta in displayed CSS px is divided by the object-contain
 * scale factor (Math.min(rect.width/nW, rect.height/nH)), so dragging across the
 * full displayed video width/height moves the cursor by the full remote dimension
 * (absolute-touchpad feel).
 *
 * Usage:
 *   const cursor = useVirtualCursor({ addAction, disabled });
 *   cursor.begin(e.clientX, e.clientY);      // on pointerdown
 *   cursor.move(e.clientX, e.clientY, rect, nW, nH);  // on pointermove
 *   cursor.flush();                          // before a button or scroll
 *   cursor.end();                            // on pointerup / pointercancel
 *   cursor.resize(nW, nH);                   // on the video's resize
 *   cursor.getPos();                         // read current absolute position
 */
export function useVirtualCursor({ addAction, disabled }: VirtualCursorOptions) {
  // Accumulated absolute position in intrinsic remote pixels.
  // Initialized lazily to {nW/2, nH/2} on first begin() call or can be reset.
  const posRef = useRef<{ x: number; y: number }>({ x: 0, y: 0 });

  // Size of the picture posRef is measured in; null until the position is seeded.
  const sizeRef = useRef<{ nW: number; nH: number } | null>(null);

  // Previous pointer client position (null when finger is not down).
  const prevRef = useRef<{ x: number; y: number } | null>(null);

  // Set while a move waits for its animation frame (one send per frame, as in MainContent).
  const moveRafRef = useRef<number | null>(null);

  // Whether the device's pointer was sent to posRef since input was last allowed. Until then a
  // button would click wherever the pointer happens to be.
  const placedRef = useRef(false);

  // Cancel any pending rAF on unmount and whenever `disabled` changes (mirrors MainContent).
  // A layout effect, so that no frame runs in between.
  useLayoutEffect(
    () => () => {
      if (moveRafRef.current != null) {
        cancelAnimationFrame(moveRafRef.current);
        moveRafRef.current = null;
      }
      placedRef.current = false;
    },
    [disabled],
  );

  /** Keep the cursor on the same visible point when the picture has another size now. */
  function rescale(nW: number, nH: number): void {
    const size = sizeRef.current;
    if (size && size.nW > 0 && size.nH > 0) {
      posRef.current = {
        x: (posRef.current.x * nW) / size.nW,
        y: (posRef.current.y * nH) / size.nH,
      };
    }
    sizeRef.current = { nW, nH };
  }

  /** Call on pointerdown: set the starting reference point. */
  function begin(clientX: number, clientY: number, nW?: number, nH?: number): void {
    if (!sizeRef.current && nW != null && nH != null) {
      posRef.current = { x: nW / 2, y: nH / 2 };
      sizeRef.current = { nW, nH };
    }
    prevRef.current = { x: clientX, y: clientY };
  }

  /**
   * Call on pointermove: compute delta, accumulate into pos, clamp,
   * then schedule one rAF-coalesced mouse.move per animation frame.
   */
  function move(
    clientX: number,
    clientY: number,
    rect: Pick<DOMRect, "width" | "height">,
    nW: number,
    nH: number,
  ): void {
    if (!prevRef.current) return;
    rescale(nW, nH);
    const { nextPos, nextPrev } = accumulate(
      posRef.current,
      prevRef.current,
      clientX,
      clientY,
      rect,
      nW,
      nH,
    );
    posRef.current = nextPos;
    prevRef.current = nextPrev;

    // Schedule one rAF-coalesced send, as in MainContent.
    if (moveRafRef.current == null) {
      moveRafRef.current = requestAnimationFrame(flush);
    }
  }

  function sendPosition(): void {
    placedRef.current = true;
    const { x, y } = posRef.current;
    addAction({ type: "mouse.move", payload: { X: Math.round(x), Y: Math.round(y) } });
  }

  /**
   * Send the position if the device does not have it yet: a move still waits for its frame, or
   * none was sent since input was allowed. Call before a button or scroll, which carry no position.
   */
  function flush(): void {
    const waiting = moveRafRef.current != null;
    if (moveRafRef.current != null) cancelAnimationFrame(moveRafRef.current);
    moveRafRef.current = null;
    if (disabled || !sizeRef.current) return;
    if (waiting || !placedRef.current) sendPosition();
  }

  /** Call on pointerup / pointercancel: clear the reference point. */
  function end(): void {
    prevRef.current = null;
  }

  /** Read the current accumulated position (used by VirtualCursorOverlay). */
  function getPos(): { x: number; y: number } {
    return posRef.current;
  }

  /**
   * Call when the picture has a new size: keeps the cursor on the same visible point and sends
   * its position again, because a tap clicks without a move. Does nothing before the first touch.
   * Pass `send: false` while input is not allowed, and call again once it is.
   */
  function resize(nW: number, nH: number, send = true): void {
    if (!sizeRef.current) return;
    rescale(nW, nH);
    // A move still waiting to be sent is in pixels of the old picture.
    if (moveRafRef.current != null) cancelAnimationFrame(moveRafRef.current);
    moveRafRef.current = null;
    if (disabled || !send) return;
    sendPosition();
  }

  /**
   * Reset the cursor to remote center, for example when reconnecting.
   */
  function reset(nW: number, nH: number): void {
    posRef.current = { x: nW / 2, y: nH / 2 };
    sizeRef.current = { nW, nH };
    prevRef.current = null;
  }

  return { begin, move, flush, end, getPos, resize, reset };
}
