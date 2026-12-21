import { useEffect, useRef, useState } from "react";
import { useTranslation } from "react-i18next";
import { ChevronDownIcon } from "src/pages/DeviceControl/components/icons/icons";
import type { AudioIndicator, AudioIndicatorState } from "src/pages/DeviceControl/types";
import { SpeakerIcon, SpeakerMutedIcon, SpeakerOffIcon } from "./icons";

export interface AudioControlProps {
  enabled: boolean;
  /** Must stay a direct click handler: playback starts inside the gesture. */
  onToggle: () => void;
  volume: number;
  onVolumeChange: (v: number) => void;
  muted: boolean;
  onToggleMute: () => void;
  indicator: AudioIndicator;
  disabled?: boolean;
}

// Per-state dot treatment (semantic tokens only — this folder is not hex-exempt).
const DOT_CLASS: Record<Exclude<AudioIndicatorState, "off">, string> = {
  starting: "bg-warning animate-pulse",
  live: "bg-success",
  silent: "bg-transparent ring-1 ring-muted-foreground",
  failed: "bg-destructive",
};

/**
 * TopBar audio control (Phase 47, D47-01): an on/off toggle with a state dot,
 * plus — while on — a popover holding mute, volume and a status line.
 * Popover mechanics mirror QualityPopover (outside mousedown / Escape close).
 */
function AudioControl({
  enabled,
  onToggle,
  volume,
  onVolumeChange,
  muted,
  onToggleMute,
  indicator,
  disabled,
}: AudioControlProps) {
  const { t } = useTranslation("deviceControl");
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!enabled) setOpen(false);
  }, [enabled]);

  useEffect(() => {
    if (!open) return;
    const onPointerDown = (e: MouseEvent) => {
      if (ref.current && !ref.current.contains(e.target as Node)) setOpen(false);
    };
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") setOpen(false);
    };
    document.addEventListener("mousedown", onPointerDown);
    document.addEventListener("keydown", onKeyDown);
    return () => {
      document.removeEventListener("mousedown", onPointerDown);
      document.removeEventListener("keydown", onKeyDown);
    };
  }, [open]);

  const { state, reasonKey } = indicator;
  const statusText = reasonKey
    ? `${t(`audio.state.${state}`)} — ${t(`audio.reason.${reasonKey}`)}`
    : t(`audio.state.${state}`);
  const toggleLabel = `${enabled ? t("audio.toggleOff") : t("audio.toggleOn")} — ${statusText}`;
  const percent = Math.round(volume * 100);

  const SpeakerGlyph = !enabled ? SpeakerOffIcon : muted ? SpeakerMutedIcon : SpeakerIcon;

  return (
    <div className="relative" ref={ref}>
      <div className="border-border bg-surface flex items-center rounded-md border">
        <button
          type="button"
          data-testid="audio-toggle"
          onClick={onToggle}
          disabled={disabled}
          aria-pressed={enabled}
          aria-label={toggleLabel}
          title={toggleLabel}
          className={`hover:bg-primary/8 flex items-center gap-1.5 rounded-md px-2.5 py-1 text-body font-medium transition-colors duration-150 disabled:cursor-not-allowed disabled:opacity-60 ${
            enabled ? "text-foreground" : "text-muted-foreground"
          }`}
        >
          <SpeakerGlyph className="h-4 w-4" />
          {state !== "off" && (
            <span
              data-testid="audio-dot"
              aria-hidden="true"
              className={`h-2 w-2 shrink-0 rounded-full ${DOT_CLASS[state]}`}
            />
          )}
          <span>{t("audio.label")}</span>
        </button>
        {enabled && (
          <button
            type="button"
            data-testid="audio-options"
            onClick={() => setOpen((o) => !o)}
            aria-haspopup="dialog"
            aria-expanded={open}
            aria-label={t("audio.options")}
            title={t("audio.options")}
            className="text-muted-foreground hover:text-foreground hover:bg-primary/8 border-border flex h-full items-center rounded-r-md border-l px-1.5 py-1.5 transition-colors duration-150"
          >
            <ChevronDownIcon
              className={`h-3.5 w-3.5 transition-transform ${open ? "rotate-180" : ""}`}
            />
          </button>
        )}
      </div>

      {open && enabled && (
        <div
          role="dialog"
          aria-label={t("audio.popoverTitle")}
          className="border-border bg-surface absolute top-full right-0 z-50 mt-2 w-64 rounded-lg border p-3 shadow-overlay"
        >
          <h3 className="text-muted-foreground mb-2 text-caption font-semibold tracking-wide uppercase">
            {t("audio.popoverTitle")}
          </h3>
          <div className="flex items-center gap-2">
            <button
              type="button"
              data-testid="audio-mute"
              onClick={onToggleMute}
              aria-pressed={muted}
              aria-label={muted ? t("audio.unmute") : t("audio.mute")}
              title={muted ? t("audio.unmute") : t("audio.mute")}
              className={`rounded-md p-1.5 transition-colors duration-150 ${
                muted
                  ? "bg-primary/10 text-foreground"
                  : "text-muted-foreground hover:text-foreground hover:bg-primary/8"
              }`}
            >
              {muted ? (
                <SpeakerMutedIcon className="h-4 w-4" />
              ) : (
                <SpeakerIcon className="h-4 w-4" />
              )}
            </button>
            <input
              type="range"
              min={0}
              max={100}
              step={1}
              value={percent}
              onChange={(e) => onVolumeChange(Number(e.target.value) / 100)}
              aria-label={t("audio.volume")}
              aria-valuetext={`${percent}%`}
              className="accent-primary min-w-0 flex-1"
            />
            <span className="text-muted-foreground w-10 text-right font-mono text-caption">
              {`${percent}%`}
            </span>
          </div>
          <p
            role="status"
            aria-live="polite"
            className={`mt-2 text-caption ${state === "failed" ? "text-destructive" : "text-muted-foreground"}`}
          >
            {statusText}
          </p>
        </div>
      )}
    </div>
  );
}

export default AudioControl;
