import { useEffect, useMemo, useRef, useState } from "react";
import { useTranslation } from "react-i18next";
import {
  selectPillState,
  type PillState,
  type PillStateResult,
} from "src/pages/DeviceControl/hooks/selectPillState";
import type {
  ClipboardCapabilitiesEnvelope,
  ClipboardRefusalReason,
} from "src/pages/DeviceControl/services/clipboard/clipboardProtocol.generated";
import type { CapabilityStatus } from "src/pages/DeviceControl/types";
import {
  PauseIcon,
  ArrowRightIcon,
  WarningIcon,
  SlashIcon,
  OfflineIcon,
  LockIcon,
  BrowserIcon,
} from "./ClipboardPill.icons";

export interface ClipboardPillProps {
  webRtcUp: boolean;
  /** Whether the desktop's clipboard works; null when the desktop has not said. */
  desktopStatus: CapabilityStatus | null;
  isPaused: boolean;
  togglePause: () => void;
  status: "idle" | "permission-required" | "unsupported" | "paused";
  cachedDesktopCaps: ClipboardCapabilitiesEnvelope | null;
  lastRefusal: {
    reason: ClipboardRefusalReason;
    at: number;
    source: "remote" | "local";
  } | null;
  lastSyncAt: number | null;
  browserCaps: {
    canRead: boolean;
    canWrite: boolean;
    isSecureContext: boolean;
  };
}

// Per-state background tokens (Tailwind, project palette).
const PILL_BG: Record<PillState, string> = {
  "connected-idle": "bg-success",
  pulsing: "bg-success",
  paused: "bg-warning",
  "read-only": "bg-warning",
  "refused-too-large": "bg-warning",
  disabled: "bg-primary",
  disconnected: "bg-destructive/60",
  unavailable: "bg-primary",
  "permission-required": "bg-destructive/60",
  "unsupported-browser": "bg-primary",
};

// i18n key suffix per PillState (matches en/clipboard.ts pill.state.*).
const STATE_TO_LABEL_KEY: Record<PillState, string> = {
  "connected-idle": "pill.state.idle",
  pulsing: "pill.state.pulsing",
  paused: "pill.state.paused",
  "read-only": "pill.state.readOnly",
  "refused-too-large": "pill.state.refusedTooLarge",
  disabled: "pill.state.disabled",
  disconnected: "pill.state.disconnected",
  unavailable: "pill.state.unavailable",
  "permission-required": "pill.state.permissionRequired",
  "unsupported-browser": "pill.state.unsupportedBrowser",
};

function StateIcon({
  state,
  className,
}: {
  state: PillState;
  className?: string;
}) {
  switch (state) {
    case "connected-idle":
    case "pulsing":
      return (
        <span
          className={`inline-block h-2 w-2 rounded-full bg-white ${className ?? ""}`.trim()}
          aria-hidden="true"
        />
      );
    case "paused":
      return <PauseIcon className={className} />;
    case "read-only":
      return <ArrowRightIcon className={className} />;
    case "refused-too-large":
      return <WarningIcon className={className} />;
    case "disabled":
    case "unavailable":
      return <SlashIcon className={className} />;
    case "disconnected":
      return <OfflineIcon className={className} />;
    case "permission-required":
      return <LockIcon className={className} />;
    case "unsupported-browser":
      return <BrowserIcon className={className} />;
  }
}

/**
 * Freshness windows for the hover tooltip:
 *   <2s          → "Just synced"
 *   2s – 59s     → "Last synced N seconds ago" (CLDR plural)
 *   60s – 4m59s  → "Last synced N minutes ago" (CLDR plural)
 *   ≥ 5min       → "Idle"
 *
 * Returns null if no sync has happened yet (the caller falls back to the
 * static tooltipKey from selectPillState).
 */
function computeFreshnessTooltip(
  lastSyncAt: number | null,
  now: number,
  // Accept the i18next TFunction loosely — only the (key, options) shape is
  // exercised here, and the `count` interpolation field is the only option
  // we ever pass.
  t: (key: string, opts?: { count: number }) => string,
): string | null {
  if (lastSyncAt == null || lastSyncAt === 0) return null;
  const ageMs = now - lastSyncAt;
  if (ageMs < 0) return null;
  if (ageMs < 2_000) return t("pill.tooltip.pulsingJustSynced");
  if (ageMs < 60_000) {
    const seconds = Math.max(1, Math.floor(ageMs / 1_000));
    return t("pill.tooltip.pulsingSecondsAgo", { count: seconds });
  }
  if (ageMs < 5 * 60_000) {
    const minutes = Math.max(1, Math.floor(ageMs / 60_000));
    return t("pill.tooltip.pulsingMinutesAgo", { count: minutes });
  }
  return t("pill.tooltip.idleStale");
}

function ClipboardPill(props: ClipboardPillProps) {
  const { t } = useTranslation("clipboard");

  // Session sync counter kept in a ClipboardPill-internal useRef so the
  // useClipboardSync hook's contract stays unchanged. Reset on a webRtcUp
  // false→true transition.
  const sessionCount = useRef(0);
  const prevSyncAt = useRef<number | null>(null);
  const prevWebRtcUp = useRef(props.webRtcUp);

  useEffect(() => {
    if (!prevWebRtcUp.current && props.webRtcUp) {
      sessionCount.current = 0;
      prevSyncAt.current = null;
    }
    prevWebRtcUp.current = props.webRtcUp;
  }, [props.webRtcUp]);

  if (props.lastSyncAt != null && props.lastSyncAt !== prevSyncAt.current) {
    sessionCount.current += 1;
    prevSyncAt.current = props.lastSyncAt;
  }

  // selectPillState reads `now` as input but the time-windowed rungs (pulsing,
  // refused-too-large) only resolve when a re-render happens after the window
  // closes. `tick` is bumped from a setTimeout so the pill doesn't get stuck
  // on "Syncing…" / "Too large" past the window's end.
  const [tick, setTick] = useState(0);

  const result: PillStateResult = useMemo(
    () =>
      selectPillState({
        webRtcUp: props.webRtcUp,
        desktopStatus: props.desktopStatus,
        browserCaps: props.browserCaps,
        cachedDesktopCaps: props.cachedDesktopCaps,
        lastRefusal: props.lastRefusal,
        isPaused: props.isPaused,
        lastSyncAt: props.lastSyncAt,
        hookStatus: props.status,
        now: Date.now(),
      }),
    [
      props.webRtcUp,
      props.desktopStatus,
      props.browserCaps,
      props.cachedDesktopCaps,
      props.lastRefusal,
      props.isPaused,
      props.lastSyncAt,
      props.status,
      tick,
    ],
  );

  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | null = null;
    const now = Date.now();
    if (result.state === "pulsing" && props.lastSyncAt != null) {
      const delay = Math.max(props.lastSyncAt + 400 - now + 1, 0);
      timer = setTimeout(() => setTick((t) => t + 1), delay);
    } else if (
      result.state === "refused-too-large" &&
      props.lastRefusal != null
    ) {
      const delay = Math.max(props.lastRefusal.at + 5_000 - now + 1, 0);
      timer = setTimeout(() => setTick((t) => t + 1), delay);
    }
    return () => {
      if (timer !== null) clearTimeout(timer);
    };
  }, [result.state, props.lastSyncAt, props.lastRefusal]);

  // Render nothing until the WebRTC peer connection is up.
  if (!props.webRtcUp) return null;

  const bg = PILL_BG[result.state];
  const isPulsing = result.state === "pulsing";
  const isUnavailable = result.state === "unavailable";

  // Prefer the freshness tooltip during pulsing/connected-idle (when a
  // recent sync exists); fall back to the static tooltipKey from
  // selectPillState in error / policy / degrade states.
  const freshness = computeFreshnessTooltip(props.lastSyncAt, Date.now(), t);
  const tooltip =
    (isPulsing || result.state === "connected-idle") && freshness
      ? freshness
      : t(result.tooltipKey);

  const label = t(STATE_TO_LABEL_KEY[result.state]);

  const className = [
    "mt-2 w-full rounded-md px-3 py-2 text-left text-body font-medium text-white transition-colors duration-150 hover:opacity-80",
    bg,
    isPulsing
      ? "animate-pulse [animation-duration:400ms] [animation-iteration-count:1] motion-reduce:animate-none motion-reduce:transition-opacity motion-reduce:duration-[400ms]"
      : "",
  ]
    .filter(Boolean)
    .join(" ");

  return (
    <button
      type="button"
      // Pausing would go unnoticed here and keep sync off once the clipboard returns.
      // aria-disabled, not disabled: the tooltip and keyboard focus must keep working.
      onClick={isUnavailable ? undefined : props.togglePause}
      aria-disabled={isUnavailable || undefined}
      aria-pressed={props.isPaused}
      title={tooltip}
      // The reason is the whole point of this state, so it belongs in the name too.
      aria-label={
        isUnavailable ? `${label}. ${tooltip}` : undefined
      }
      className={className}
      // Re-mount on each lastSyncAt change so the one-shot pulse animation
      // re-fires for each successful sync. Static key when not pulsing keeps
      // the button identity stable.
      key={isPulsing ? `pulse-${props.lastSyncAt}` : "static"}
    >
      <span className="flex items-center gap-2">
        <StateIcon state={result.state} className="h-4 w-4" />
        <span>{label}</span>
      </span>
    </button>
  );
}

export default ClipboardPill;
