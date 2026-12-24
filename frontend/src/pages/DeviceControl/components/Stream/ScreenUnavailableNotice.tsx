import { useTranslation } from "react-i18next";
import Button from "src/components/ui/Button";
import { screenReasonKey } from "src/pages/DeviceControl/utils/displayReason";

export interface ScreenUnavailableNoticeProps {
  /** Reason from `webrtc.display_status`. */
  reason?: string;
  /** Whether mouse and keyboard do not work either. */
  inputUnavailable: boolean;
  /** Wakes the device's monitor. Left out when that is not possible. */
  onWake?: () => void;
}

/** Explains why the device cannot show its screen; covers input too when that is also unavailable. */
export default function ScreenUnavailableNotice({
  reason,
  inputUnavailable,
  onWake,
}: ScreenUnavailableNoticeProps) {
  const { t } = useTranslation("deviceControl");

  return (
    <div
      role="status"
      data-testid="screen-unavailable"
      className="mx-auto max-w-md px-4 text-center text-white"
    >
      <p className="text-heading font-medium">
        {t(
          inputUnavailable
            ? "stream.screenUnavailable.titleWithInput"
            : "stream.screenUnavailable.title",
        )}
      </p>
      <p className="mt-2 text-body text-white/70">
        {t(`stream.screenUnavailable.reason.${screenReasonKey(reason)}`)}
      </p>
      {onWake && (
        <Button className="mt-4" onClick={onWake}>
          {t("stream.screenUnavailable.wake")}
        </Button>
      )}
    </div>
  );
}
