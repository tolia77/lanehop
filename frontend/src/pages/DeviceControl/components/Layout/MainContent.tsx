import { useRef, useCallback, useLayoutEffect, useState } from "react";
import { useTranslation } from "react-i18next";
import type { MainContentProps } from "src/pages/DeviceControl/types";
import { computeRealImageCoords } from "src/pages/DeviceControl/utils/coords";
import {
  buttonName,
  pressedButtonsFromMask,
  normalizeWheelToClicks,
  mapButtonToBackend,
} from "src/pages/DeviceControl/utils/mouse";
import { mapToVirtualKey } from "src/pages/DeviceControl/utils/keyboard";
import ManualControls from "src/pages/DeviceControl/components/Manual/ManualControls";
import StreamStatsOverlay from "src/pages/DeviceControl/components/Stream/StreamStatsOverlay";
import InputUnavailableNotice from "src/pages/DeviceControl/components/Stream/InputUnavailableNotice";
import ScreenUnavailableNotice from "src/pages/DeviceControl/components/Stream/ScreenUnavailableNotice";
import Splitter from "src/pages/DeviceControl/components/FileManager/Splitter";
import { useTouchGestures } from "src/pages/DeviceControl/hooks/useTouchGestures";
import { useVirtualCursor } from "src/pages/DeviceControl/hooks/useVirtualCursor";
import VirtualCursorOverlay from "src/pages/DeviceControl/components/GestureEngine/VirtualCursorOverlay";

/**
 * Where "Wake screen" moves the pointer. Two places, so that one of them always moves it, and away
 * from the corners, which can have actions of their own. Without a picture the exact place is unknown.
 */
const WAKE_POINTS = [
  { X: 100, Y: 100 },
  { X: 110, Y: 110 },
];

/**
 * Main Content Area with WebRTC video stream
 */
const MainContent: React.FC<
  MainContentProps & { activeMode: "interactive" | "manual" }
> = ({
  disabled,
  inputDisabled,
  addAction,
  releaseHeld,
  activeMode,
  terminalResults,
  processes,
  processesLoading,
  requestListProcesses,
  killProcess,
  permissions,
  videoRef,
  setVideoNode,
  connectionState,
  hasReceivedFrame,
  retryWebRtc,
  displayStatus,
  streamStats,
  showStats,
  scalingMode = "fit",
  fileManagerNode,
  assistantPanelNode,
  scenariosPanelNode,
  splitRatio,
  setSplitRatio,
  isMobile = false,
  onStartStream,
}) => {
  const { t } = useTranslation("deviceControl");

  // overlay & container refs
  const overlayRef = useRef<HTMLDivElement | null>(null);
  const videoContainerRef = useRef<HTMLDivElement | null>(null);

  // --- Mobile gesture engine ---
  // cursorRef: threaded to both useVirtualCursor (to mutate style.transform) and
  // VirtualCursorOverlay (to attach the DOM ref). No React state — direct DOM writes.
  const cursorRef = useRef<HTMLDivElement | null>(null);

  const screenUnavailable = displayStatus?.screen.state === "unavailable";
  const inputUnavailable = displayStatus?.input.state === "unavailable";
  // Without a picture there is nothing to point at.
  const canPoint = !screenUnavailable && !inputUnavailable;
  // Whether pointing at the picture sends anything now.
  const pointing = connectionState === "connected" && canPoint && !inputDisabled;

  // Mobile has no manual mode.
  const isManual = activeMode === "manual" && !isMobile;

  const cursor = useVirtualCursor({ addAction, disabled: !pointing });

  // Coordinate accessors for the gesture hook (same wiring as getRealCoordsFromClient)
  const getRect = useCallback(
    () => videoContainerRef.current?.getBoundingClientRect() ?? null,
    [],
  );
  const getIntrinsic = useCallback(() => {
    const v = videoRef?.current;
    return v && v.videoWidth ? { nW: v.videoWidth, nH: v.videoHeight } : null;
  }, [videoRef]);

  const touchHandlers = useTouchGestures({
    addAction,
    disabled: inputDisabled,
    layerShown: canPoint,
    getRect,
    getIntrinsic,
    cursor,
  });

  const drawTouchCursor = useCallback(() => {
    if (cursorRef.current) {
      const rect = getRect();
      const intrinsic = getIntrinsic();
      if (rect && intrinsic) {
        const pos = cursor.getPos();
        // Convert from intrinsic remote px back to CSS px for the overlay.
        const scale = Math.min(rect.width / intrinsic.nW, rect.height / intrinsic.nH);
        // The video is centered inside videoContainerRef (object-contain).
        const displayW = intrinsic.nW * scale;
        const displayH = intrinsic.nH * scale;
        const offsetX = (rect.width - displayW) / 2;
        const offsetY = (rect.height - displayH) / 2;
        const cssX = offsetX + pos.x * scale;
        const cssY = offsetY + pos.y * scale;
        cursorRef.current.style.transform = `translate(${cssX}px, ${cssY}px) translate(-50%, -50%)`;
      }
    }
  }, [cursor, getRect, getIntrinsic]);

  // Wrapped pointer handlers: on top of touchHandlers, synchronously update
  // the cursor DOM element via direct DOM mutation (no re-render latency).
  // On first touch reveal the cursor (opacity 0 → 1); on each move update transform.
  const mobilePtrDown = useCallback(
    (e: React.PointerEvent<Element>) => {
      touchHandlers.onPointerDown(e);
      // Reveal cursor on first touch, where a tap without a drag clicks
      drawTouchCursor();
      if (cursorRef.current) {
        cursorRef.current.style.opacity = "1";
      }
    },
    [touchHandlers, drawTouchCursor],
  );

  const mobilePtrMove = useCallback(
    (e: React.PointerEvent<Element>) => {
      touchHandlers.onPointerMove(e);
      // After the hook has accumulated the new position, update the DOM cursor.
      drawTouchCursor();
    },
    [touchHandlers, drawTouchCursor],
  );

  const lastCoordsRef = useRef<{ x: number; y: number } | null>(null);
  // Latest pointer position awaiting send, coalesced to one send per animation
  // frame (~60Hz) so fast mouse motion stays smooth without flooding the wire.
  const pendingMoveRef = useRef<{ x: number; y: number } | null>(null);
  const moveRafRef = useRef<number | null>(null);
  // Where the device's pointer was last sent since pointing was last possible. Anywhere else a
  // click would land in the wrong place: a touch, for example, presses without moving first.
  const placedRef = useRef<{ x: number; y: number } | null>(null);
  // Where the mouse was last seen over the stream's frame. Recorded on the frame, because the input
  // layer goes away while input is not possible. A removed frame no longer says where the mouse is.
  const hoverRef = useRef<{ clientX: number; clientY: number; frame: Element } | null>(null);
  const recordHover = useCallback((e: React.PointerEvent) => {
    hoverRef.current = { clientX: e.clientX, clientY: e.clientY, frame: e.currentTarget };
  }, []);

  const getRealCoordsFromClient = useCallback(
    (clientX: number, clientY: number) => {
      if (videoRef?.current) {
        const video = videoRef.current;
        const container = videoContainerRef.current;
        if (!container) return null;
        const nW = video.videoWidth;
        const nH = video.videoHeight;
        if (!nW || !nH) return null;
        const rect = container.getBoundingClientRect();
        return computeRealImageCoords(rect, nW, nH, clientX, clientY);
      }
      return null;
    },
    [videoRef],
  );

  // Helper: check permission for mouse/keyboard/scroll events
  const hasMouse = !!permissions?.access_mouse;
  const hasKeyboard = !!permissions?.access_keyboard;

  const sendMove = useCallback(
    (coords: { x: number; y: number }) => {
      const point = { x: Math.round(coords.x), y: Math.round(coords.y) };
      placedRef.current = point;
      addAction({ type: "mouse.move", payload: { X: point.x, Y: point.y } });
    },
    [addAction],
  );

  const flushMove = useCallback(() => {
    if (moveRafRef.current == null) return;
    cancelAnimationFrame(moveRafRef.current);
    moveRafRef.current = null;
    const p = pendingMoveRef.current;
    pendingMoveRef.current = null;
    if (p && typeof addAction === "function" && !inputDisabled) {
      sendMove(p);
    }
  }, [addAction, sendMove, inputDisabled]);

  // Buttons and the wheel carry no position, so call this first with the point they are used at. It
  // replaces a move still waiting for its frame.
  const placePointer = useCallback(
    (coords: { x: number; y: number }) => {
      if (moveRafRef.current != null) cancelAnimationFrame(moveRafRef.current);
      moveRafRef.current = null;
      pendingMoveRef.current = null;
      const placed = placedRef.current;
      if (placed?.x !== Math.round(coords.x) || placed.y !== Math.round(coords.y)) sendMove(coords);
    },
    [sendMove],
  );

  const handlePointerEvent = useCallback(
    (e: React.PointerEvent, name: string) => {
      if (activeMode !== "interactive") return;
      // Disallow pointer actions without mouse permission
      if (!hasMouse) return;
      e.preventDefault?.();
      const coords = getRealCoordsFromClient(e.clientX, e.clientY);
      if (!coords) return;

      const btn = e.button;
      const btnName = buttonName(btn);
      const pressed = pressedButtonsFromMask(e.buttons);

      // Skip logging for pointermove: it fires at the raw event rate (60-120Hz)
      // and console.log at that frequency adds measurable jank.
      if (name !== "pointermove") {
        console.log(`[screen-canvas] ${name}`, {
          button: btn,
          buttonName: btnName,
          pressedButtonsMask: e.buttons,
          pressedButtons: pressed,
          x: Math.round(coords.x),
          y: Math.round(coords.y),
          debug: coords.debug,
        });
      }

      if (typeof addAction === "function" && !inputDisabled) {
        try {
          if (name === "pointerdown") {
            lastCoordsRef.current = {
              x: Math.round(coords.x),
              y: Math.round(coords.y),
            };
            placePointer(coords);
            addAction({
              type: "mouse.down",
              payload: { Button: mapButtonToBackend(btn) },
            });
          } else if (name === "pointerup") {
            placePointer(coords);
            addAction({
              type: "mouse.up",
              payload: { Button: mapButtonToBackend(btn) },
            });
            lastCoordsRef.current = null;
          } else if (name === "pointermove") {
            const curX = Math.round(coords.x);
            const curY = Math.round(coords.y);
            lastCoordsRef.current = { x: curX, y: curY };
            pendingMoveRef.current = { x: curX, y: curY };
            if (moveRafRef.current == null) {
              moveRafRef.current = requestAnimationFrame(flushMove);
            }
          }
        } catch (err) {
          console.warn("Failed to send mouse action", err);
        }
      }
    },
    [activeMode, getRealCoordsFromClient, addAction, inputDisabled, hasMouse, flushMove, placePointer],
  );

  // Drop a move still waiting to be sent when pointing stops, and place the pointer anew once it is
  // possible again. A layout effect, so that no frame runs in between.
  useLayoutEffect(
    () => () => {
      if (moveRafRef.current != null) cancelAnimationFrame(moveRafRef.current);
      moveRafRef.current = null;
      placedRef.current = null;
    },
    [pointing],
  );

  // The remote screen changed its size, or waking it moved the remote pointer. The video reports its
  // size by itself, so this counter only makes React render it and then run the effect below.
  const [pictureChanges, setPictureChanges] = useState(0);
  const handledChangesRef = useRef(0);

  // The same visible point is another remote position now, and a click carries no position: send
  // the new one, or the next click lands in the wrong place when the pointer has not moved.
  // A layout effect: the picture's frame already has its new shape, and no click came in between.
  useLayoutEffect(() => {
    if (handledChangesRef.current === pictureChanges) return;

    // A move still waiting to be sent is in pixels of the old picture.
    if (moveRafRef.current != null) cancelAnimationFrame(moveRafRef.current);
    moveRafRef.current = null;
    pendingMoveRef.current = null;

    const intrinsic = getIntrinsic();
    if (!intrinsic) return;
    const allowed = pointing && (isMobile || activeMode === "interactive") && hasMouse;
    if (isMobile) {
      cursor.resize(intrinsic.nW, intrinsic.nH, allowed);
      drawTouchCursor();
    }
    // Stays unhandled until input is allowed: the render that allows it runs this again.
    if (!allowed) return;
    handledChangesRef.current = pictureChanges;
    if (isMobile) return;

    const hover = hoverRef.current;
    const rect = getRect();
    if (!hover?.frame.isConnected || !rect) return;
    const overPicture =
      hover.clientX >= rect.left &&
      hover.clientX <= rect.right &&
      hover.clientY >= rect.top &&
      hover.clientY <= rect.bottom;
    if (!overPicture) return;
    const coords = getRealCoordsFromClient(hover.clientX, hover.clientY);
    if (coords) sendMove(coords);
  });

  const wakeScreen = () => {
    for (const payload of WAKE_POINTS) addAction({ type: "mouse.move", payload });
    // Once the picture is back, the pointer has to return to where the viewer sees it.
    setPictureChanges((n) => n + 1);
  };

  const handleKeyDown = useCallback(
    (e: React.KeyboardEvent) => {
      if (activeMode !== "interactive") return;
      // Disallow keyboard without permission
      if (!hasKeyboard) return;
      e.preventDefault();
      const vk = mapToVirtualKey(e);
      if (typeof addAction === "function" && !inputDisabled && vk) {
        addAction({ type: "keyboard.keyDown", payload: { Key: vk } });
      }
    },
    [activeMode, addAction, inputDisabled, hasKeyboard],
  );

  const handleKeyUp = useCallback(
    (e: React.KeyboardEvent) => {
      if (activeMode !== "interactive") return;
      if (!hasKeyboard) return;
      e.preventDefault();
      const vk = mapToVirtualKey(e);
      if (typeof addAction === "function" && !inputDisabled && vk) {
        // A Mac reports no release of a key that is let go while Cmd is held.
        if (vk === 91 || vk === 92) releaseHeld("ordinaryKeys");
        addAction({ type: "keyboard.keyUp", payload: { Key: vk } });
      }
    },
    [activeMode, addAction, releaseHeld, inputDisabled, hasKeyboard],
  );

  const handlePointerDown = useCallback(
    (e: React.PointerEvent) => {
      if (activeMode !== "interactive") return;
      if (!hasMouse) return;
      e.preventDefault();
      try {
        (e.target as Element).setPointerCapture(e.pointerId);
      } catch (err) {
        console.warn(err);
      }
      overlayRef.current?.focus();
      handlePointerEvent(e, "pointerdown");
    },
    [activeMode, handlePointerEvent, hasMouse],
  );

  const handlePointerMove = useCallback(
    (e: React.PointerEvent) => {
      handlePointerEvent(e, "pointermove");
    },
    [handlePointerEvent],
  );
  const handlePointerUp = useCallback(
    (e: React.PointerEvent) => {
      try {
        (e.target as Element).releasePointerCapture(e.pointerId);
      } catch (err) {
        console.warn(err);
      }
      handlePointerEvent(e, "pointerup");
    },
    [handlePointerEvent],
  );
  const handlePointerCancel = useCallback(
    (e: React.PointerEvent) => {
      handlePointerEvent(e, "pointercancel");
      // No pointer-up follows.
      releaseHeld("buttons");
    },
    [handlePointerEvent, releaseHeld],
  );

  const handleWheel = useCallback(
    (e: React.WheelEvent) => {
      if (activeMode !== "interactive") return;
      if (!hasMouse) return;
      e.preventDefault();
      e.stopPropagation?.();
      const coords = getRealCoordsFromClient(e.clientX, e.clientY);
      if (!coords) return;
      const clicks = normalizeWheelToClicks(e.deltaY, e.deltaMode);
      console.log("[screen-canvas] wheel", {
        deltaX: e.deltaX,
        deltaY: e.deltaY,
        deltaMode: e.deltaMode,
        clicks,
        x: Math.round(coords.x),
        y: Math.round(coords.y),
        debug: coords.debug,
      });
      if (typeof addAction === "function" && !inputDisabled && clicks !== 0) {
        try {
          placePointer(coords);
          addAction({ type: "mouse.scroll", payload: { Clicks: clicks } });
        } catch (err) {
          console.warn("Failed to send mouse.scroll", err);
        }
      }
    },
    [activeMode, getRealCoordsFromClient, addAction, inputDisabled, hasMouse, placePointer],
  );

  // Render the video stream with interactive overlay
  const renderVideoStream = (showOverlay: boolean) => {
    // aspectRatio is computed from the live video dimensions, so it is the
    // one value that can't be a static Tailwind utility — it stays inline.
    const aspectRatio =
      videoRef?.current?.videoWidth && videoRef?.current?.videoHeight
        ? `${videoRef.current.videoWidth}/${videoRef.current.videoHeight}`
        : "16/9";
    // At 1:1 the video can be larger than the frame and stick out from under the
    // screen notice.
    const pixelPerfect = scalingMode === "1:1" && !screenUnavailable;
    return (
      <div
        ref={videoContainerRef}
        className={`relative flex items-center justify-center bg-[#0a0d18] shadow-[inset_0_2px_4px_0_rgb(0_0_0/0.05)] ${pixelPerfect ? "w-full overflow-auto" : "h-full w-full overflow-hidden"}`}
        style={pixelPerfect ? { aspectRatio } : undefined}
      >
        <video
          ref={setVideoNode ?? videoRef}
          autoPlay
          playsInline
          muted
          onResize={() => setPictureChanges((n) => n + 1)}
          className={`pointer-events-none z-[1] bg-black ${pixelPerfect ? "static h-auto w-auto object-none" : "absolute inset-0 h-full w-full object-contain"}`}
        />
        <StreamStatsOverlay stats={streamStats ?? null} visible={!!showStats} />
        {showOverlay && (
          <div
            ref={overlayRef}
            className="overlay pointer-events-auto absolute inset-0 z-10 bg-transparent outline-none"
            onPointerDown={inputDisabled ? undefined : handlePointerDown}
            onPointerMove={inputDisabled ? undefined : handlePointerMove}
            onPointerUp={inputDisabled ? undefined : handlePointerUp}
            onPointerCancel={inputDisabled ? undefined : handlePointerCancel}
            onWheel={inputDisabled ? undefined : handleWheel}
            onContextMenu={(e) => {
              e.preventDefault();
            }}
            tabIndex={0}
            onKeyDown={inputDisabled ? undefined : handleKeyDown}
            onKeyUp={inputDisabled ? undefined : handleKeyUp}
            // The release of a key goes to whatever has the focus.
            onBlur={() => releaseHeld("keys")}
          />
        )}
      </div>
    );
  };

  // Dark 16:9 stage for the idle / connecting / failed / reconnecting states.
  const renderStage = (children: React.ReactNode) => (
    <div className="relative flex aspect-video max-h-full w-full items-center justify-center overflow-hidden bg-[#0a0d18] shadow-[inset_0_2px_4px_0_rgb(0_0_0/0.05)]">
      {children}
    </div>
  );

  // Fills the stage in both dimensions; the video fits inside via object-contain
  // (see renderVideoStream), so the picture scales to whichever dimension binds.
  const streamFrame = (children: React.ReactNode) => (
    <div className="relative flex min-h-0 w-full flex-1 items-center justify-center">
      {children}
    </div>
  );

  const canWake =
    displayStatus?.screen.reason === "no_picture" &&
    connectionState === "connected" &&
    !inputUnavailable &&
    hasMouse &&
    !inputDisabled;

  const screenNotice = screenUnavailable && (
    <ScreenUnavailableNotice
      reason={displayStatus.screen.reason}
      inputUnavailable={inputUnavailable}
      onWake={canWake ? wakeScreen : undefined}
    />
  );

  // Render stream content based on connection state
  const renderStreamContent = () => {
    if (connectionState === "idle") {
      return streamFrame(
        renderStage(
          <div className="relative z-[3] text-center text-[#D1D5DB]">
            <svg
              className="mx-auto mb-3 h-12 w-12 opacity-40"
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              strokeWidth={1.5}
            >
              <path
                strokeLinecap="round"
                strokeLinejoin="round"
                d="M9 17.25v1.007a3 3 0 0 1-.879 2.122L7.5 21h9l-.621-.621A3 3 0 0 1 15 18.257V17.25m6-12V15a2.25 2.25 0 0 1-2.25 2.25H5.25A2.25 2.25 0 0 1 3 15V5.25A2.25 2.25 0 0 1 5.25 3h13.5A2.25 2.25 0 0 1 21 5.25Z"
              />
            </svg>
            {isMobile ? (
              <button
                onClick={onStartStream}
                className="bg-primary rounded-md px-4 py-2 text-body font-medium text-white transition-colors duration-150 hover:bg-primary-hover"
              >
                {t("manual.quick.startStream")}
              </button>
            ) : (
              <span className="text-lg font-medium">{t("stream.idle")}</span>
            )}
          </div>,
        ),
      );
    }

    if (connectionState === "connecting") {
      return streamFrame(
        renderStage(
          <div className="relative z-[3] text-center text-[#D1D5DB]">
            <div className="mx-auto mb-3 h-8 w-8 animate-spin rounded-full border-2 border-[#9ca3af] border-t-primary" />
            <span className="text-lg font-medium">
              {t("stream.connecting")}
            </span>
          </div>,
        ),
      );
    }

    if (connectionState === "connected") {
      // The notice covers the video instead of replacing it: a remounted <video>
      // stays black until the next frame, and a still screen sends none.
      return streamFrame(
        <>
          {renderVideoStream(!isMobile && !isManual && canPoint)}
          {screenNotice && (
            <div className="absolute inset-0 z-20 flex items-center justify-center bg-[#0a0d18]">
              {screenNotice}
            </div>
          )}
          {inputUnavailable && !screenUnavailable && (
            <InputUnavailableNotice reason={displayStatus.input.reason} />
          )}
        </>,
      );
    }

    if (connectionState === "reconnecting") {
      return streamFrame(
        hasReceivedFrame && videoRef ? (
          <div className="relative h-full w-full">
            {renderVideoStream(false)}
            <div className="absolute inset-0 z-20 flex items-center justify-center rounded-[inherit] bg-black/60">
              <div className="text-center text-[#D1D5DB]">
                <div className="mx-auto mb-3 h-8 w-8 animate-spin rounded-full border-2 border-[#9ca3af] border-t-primary" />
                <span className="text-lg font-medium">
                  {t("stream.reconnecting")}
                </span>
              </div>
            </div>
          </div>
        ) : (
          renderStage(
            <div className="relative z-[3] text-center text-[#D1D5DB]">
              <div className="mx-auto mb-3 h-8 w-8 animate-spin rounded-full border-2 border-[#9ca3af] border-t-primary" />
              <span className="text-lg font-medium">Reconnecting...</span>
            </div>,
          )
        ),
      );
    }

    if (connectionState === "failed") {
      return streamFrame(
        renderStage(
          <div className="relative z-[3] text-center text-[#D1D5DB]">
            <svg
              className="mx-auto mb-3 h-12 w-12 text-[#f87171]"
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              strokeWidth={1.5}
            >
              <path
                strokeLinecap="round"
                strokeLinejoin="round"
                d="M12 9v3.75m-9.303 3.376c-.866 1.5.217 3.374 1.948 3.374h14.71c1.73 0 2.813-1.874 1.948-3.374L13.949 3.378c-.866-1.5-3.032-1.5-3.898 0L2.697 16.126ZM12 15.75h.007v.008H12v-.008Z"
              />
            </svg>
            <span className="mb-4 block text-lg font-medium">
              {t("stream.failed")}
            </span>
            {screenNotice && <div className="mb-4">{screenNotice}</div>}
            <button
              onClick={retryWebRtc}
              className="bg-primary rounded-md px-4 py-2 text-body font-medium text-white transition-colors duration-150 hover:bg-primary-hover"
            >
              {t("stream.retryConnection")}
            </button>
          </div>,
        ),
      );
    }

    return null;
  };

  // Mutex: at most one of fileManagerNode / assistantPanelNode /
  // scenariosPanelNode is non-null at any time (enforced upstream by
  // rightPaneActive in useFileManagerState). Pick whichever is present so the
  // Splitter's right slot renders the active panel.
  const rightNode = fileManagerNode ?? assistantPanelNode ?? scenariosPanelNode;

  // Mobile branch:
  // Render the SAME renderStreamContent() output (which contains the ONE <video>
  // node via renderVideoStream) at a stable tree position. The gesture overlay
  // and VirtualCursorOverlay are siblings in the wrapper; the <video> is NEVER
  // duplicated into a second ternary branch.
  // Desktop stats overlay is NOT surfaced on mobile.
  if (isMobile) {
    return (
      <div className="relative flex h-full w-full flex-col bg-[#0a0d18]">
        {/* Stream content — the single <video> lives here via renderStreamContent */}
        {renderStreamContent()}
        {/* Gesture overlay: only active when stream is live; idle/failed states must
            remain tappable so "Start stream" and "Retry" CTAs are reachable. */}
        {connectionState === "connected" && canPoint && (
          <div
            className="overlay absolute inset-0 z-10 bg-transparent outline-none"
            style={{ touchAction: "none" }}
            onPointerDown={inputDisabled ? undefined : mobilePtrDown}
            onPointerMove={inputDisabled ? undefined : mobilePtrMove}
            onPointerUp={inputDisabled ? undefined : touchHandlers.onPointerUp}
            onPointerCancel={inputDisabled ? undefined : touchHandlers.onPointerCancel}
            onContextMenu={(e) => e.preventDefault()}
            tabIndex={-1}
          />
        )}
        {/* Virtual cursor overlay — z-20 sibling, positioned by direct DOM mutation */}
        {canPoint && <VirtualCursorOverlay cursorRef={cursorRef} />}
      </div>
    );
  }

  // ALWAYS render the stream through the Splitter, whether or not a panel is
  // open, and hide it behind the controls in manual mode. Toggling a panel only
  // adds/removes the Splitter's right pane; the left pane (and the live <video>
  // inside it) keeps a stable position in the tree, so React never remounts the
  // video element. Remounting it would drop the painted frame and black out the
  // stream until the next frame arrives — and the desktop sends no frames while
  // the screen is static.
  const showPanel = !!rightNode && !isManual;

  return (
    <div className="bg-surface relative flex min-h-0 flex-1 flex-col">
      {/* Not display: none, which would let the browser drop the painted frame. */}
      <div className={isManual ? "invisible absolute inset-0" : "min-h-0 flex-1"}>
        <Splitter
          initialRatio={splitRatio ?? 0.5}
          onRatioChange={setSplitRatio ?? (() => {})}
          left={
            <div
              className={
                showPanel
                  ? "flex h-full w-full items-stretch justify-center overflow-auto bg-[#0a0d18] p-2"
                  : "flex h-full w-full flex-col items-center justify-center overflow-hidden bg-[#0a0d18] p-2"
              }
              onPointerDown={recordHover}
              onPointerMove={recordHover}
              onPointerLeave={() => {
                hoverRef.current = null;
              }}
            >
              {renderStreamContent()}
            </div>
          }
          right={
            showPanel ? <div className="h-full w-full">{rightNode}</div> : null
          }
        />
      </div>
      {isManual && (
        <div className="flex min-h-0 flex-1 flex-col items-center overflow-auto bg-surface-muted p-2">
          <ManualControls
            disabled={disabled}
            addAction={addAction}
            results={terminalResults}
            processes={processes}
            processesLoading={processesLoading}
            requestListProcesses={requestListProcesses}
            killProcess={killProcess}
            permissions={permissions}
            inputStatus={displayStatus?.input}
          />
        </div>
      )}
    </div>
  );
};

export default MainContent;
