import type React from "react";
import type { IconProps } from "src/pages/DeviceControl/types";

const Svg: React.FC<IconProps & { children: React.ReactNode }> = ({
  className = "h-4 w-4",
  children,
}) => (
  <svg
    xmlns="http://www.w3.org/2000/svg"
    width="24"
    height="24"
    viewBox="0 0 24 24"
    fill="none"
    stroke="currentColor"
    strokeWidth="2"
    strokeLinecap="round"
    strokeLinejoin="round"
    className={className}
    aria-hidden="true"
  >
    {children}
  </svg>
);

const Cone = () => <path d="M11 5 6 9H2v6h4l5 4V5z" />;

/** Speaker with sound waves — audio on. */
export const SpeakerIcon: React.FC<IconProps> = ({ className }) => (
  <Svg className={className}>
    <Cone />
    <path d="M15.54 8.46a5 5 0 0 1 0 7.07" />
    <path d="M19.07 4.93a10 10 0 0 1 0 14.14" />
  </Svg>
);

/** Speaker with a cross — muted locally. */
export const SpeakerMutedIcon: React.FC<IconProps> = ({ className }) => (
  <Svg className={className}>
    <Cone />
    <line x1="22" y1="9" x2="16" y2="15" />
    <line x1="16" y1="9" x2="22" y2="15" />
  </Svg>
);

/** Speaker with a slash — audio off. */
export const SpeakerOffIcon: React.FC<IconProps> = ({ className }) => (
  <Svg className={className}>
    <Cone />
    <line x1="2" y1="2" x2="22" y2="22" />
  </Svg>
);
