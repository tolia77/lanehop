/** The picture while the viewer switches to manual mode and back. */
import { createRef, type ComponentProps } from "react";
import { render } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import "src/i18n";
import type { PermissionsSubset } from "src/types";
import MainContent from "./MainContent";

const videoRef = createRef<HTMLVideoElement | null>();
const element = (activeMode: "interactive" | "manual", panel?: string) => (
  <MainContent
    {...({
      disabled: false,
      inputDisabled: false,
      addAction: vi.fn(),
      releaseHeld: vi.fn(),
      activeMode,
      permissions: { access_mouse: true, access_keyboard: true } as PermissionsSubset,
      terminalResults: {},
      processes: [],
      videoRef,
      connectionState: "connected",
      hasReceivedFrame: true,
      fileManagerNode: panel ? <p>{panel}</p> : undefined,
    } as unknown as ComponentProps<typeof MainContent>)}
  />
);

const video = () => document.querySelector("video");

describe("switching to manual mode and back", () => {
  it.each([undefined, "files panel"])("keeps the video element (panel: %s)", (panel) => {
    const view = render(element("interactive", panel));
    const before = video();

    view.rerender(element("manual", panel));
    expect(video()).toBe(before);

    view.rerender(element("interactive", panel));
    expect(video()).toBe(before);
    expect(before).not.toBeNull();
  });

  it("hides the picture and takes no input on it in manual mode", () => {
    const { queryByText } = render(element("manual", "files panel"));

    expect(video()!.closest(".invisible")).not.toBeNull();
    expect(document.querySelector(".overlay")).toBeNull();
    expect(queryByText("files panel")).toBeNull();
  });
});
