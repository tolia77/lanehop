/**
 * Reasons with their own text, under `stream.*Unavailable.reason` for screen and input and
 * `pill.tooltip.unavailable` for the clipboard.
 */
const KNOWN_REASONS = ["unsupported_session", "no_display", "error"] as const;

export type DisplayReasonKey = (typeof KNOWN_REASONS)[number];

/** Translation key for a reason sent by the desktop; a missing or unknown one gets the general text. */
export function displayReasonKey(reason: string | undefined): DisplayReasonKey {
  return KNOWN_REASONS.find((known) => known === reason) ?? "error";
}

/** The same for the clipboard, which alone is withheld while nobody is signed in to the device. */
export function clipboardReasonKey(reason: string | undefined): DisplayReasonKey | "login_screen" {
  return reason === "login_screen" ? reason : displayReasonKey(reason);
}

/** The same for the screen, which alone can be without a picture for a while. */
export function screenReasonKey(reason: string | undefined): DisplayReasonKey | "no_picture" {
  return reason === "no_picture" ? reason : displayReasonKey(reason);
}
