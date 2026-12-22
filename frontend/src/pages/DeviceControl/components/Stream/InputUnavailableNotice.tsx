import { useTranslation } from "react-i18next";
import { displayReasonKey } from "src/pages/DeviceControl/utils/displayReason";

export interface InputUnavailableNoticeProps {
  /** Reason from `webrtc.display_status`. */
  reason?: string;
}

/**
 * Lies over the top of the video while the device ignores mouse and keyboard.
 * Above the pointer overlays (z-10) but transparent to clicks.
 */
export default function InputUnavailableNotice({
  reason,
}: InputUnavailableNoticeProps) {
  const { t } = useTranslation("deviceControl");

  return (
    <div className="pointer-events-none absolute inset-x-0 top-2 z-[15] flex justify-center px-2">
      <div
        role="status"
        data-testid="input-unavailable"
        className="max-w-md rounded-md bg-black/80 px-3 py-2 text-center text-white"
      >
        <p className="text-body font-medium">
          {t("stream.inputUnavailable.title")}
        </p>
        <p className="text-caption text-white/70">
          {t(`stream.inputUnavailable.reason.${displayReasonKey(reason)}`)}
        </p>
      </div>
    </div>
  );
}
