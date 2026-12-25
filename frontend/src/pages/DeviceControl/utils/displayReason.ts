/**
 * Reasons with their own text, under `stream.*Unavailable.reason` for screen and input and
 * `pill.tooltip.unavailable` for the clipboard.
 */
const COMMON_REASONS = ["unsupported_session", "no_display", "error"] as const;
const INPUT_REASONS = [
  ...COMMON_REASONS,
  "helper_missing",
  "permission_required",
  "no_picture",
] as const;
const SCREEN_REASONS = [...INPUT_REASONS, "gpu_unsupported"] as const;
const CLIPBOARD_REASONS = [...COMMON_REASONS, "login_screen"] as const;

export type InputReasonKey = (typeof INPUT_REASONS)[number];
export type ScreenReasonKey = (typeof SCREEN_REASONS)[number];
export type ClipboardReasonKey = (typeof CLIPBOARD_REASONS)[number];

/** Translation key for a reason sent by the desktop; a missing or unknown one gets the general text. */
function reasonKey<T extends string>(known: readonly T[], reason: string | undefined): T | "error" {
  return known.find((key) => key === reason) ?? "error";
}

export function inputReasonKey(reason: string | undefined): InputReasonKey {
  return reasonKey(INPUT_REASONS, reason);
}

/** The screen alone can be on graphics that cannot be read. */
export function screenReasonKey(reason: string | undefined): ScreenReasonKey {
  return reasonKey(SCREEN_REASONS, reason);
}

/** The clipboard alone is withheld while nobody is signed in to the device. */
export function clipboardReasonKey(reason: string | undefined): ClipboardReasonKey {
  return reasonKey(CLIPBOARD_REASONS, reason);
}
