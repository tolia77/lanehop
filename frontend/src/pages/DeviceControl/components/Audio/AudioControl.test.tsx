import { describe, it, expect, vi } from "vitest";
import { render, screen, fireEvent } from "@testing-library/react";

vi.mock("react-i18next", () => ({
  useTranslation: () => ({ t: (key: string) => key }),
}));

import AudioControl, { type AudioControlProps } from "./AudioControl";

function renderControl(over: Partial<AudioControlProps> = {}) {
  const props: AudioControlProps = {
    enabled: false,
    onToggle: vi.fn(),
    volume: 0.4,
    onVolumeChange: vi.fn(),
    muted: false,
    onToggleMute: vi.fn(),
    indicator: { state: "off" },
    ...over,
  };
  render(<AudioControl {...props} />);
  return props;
}

const toggleButton = () => screen.getByTestId("audio-toggle");
const openPopover = () => fireEvent.click(screen.getByTestId("audio-options"));

describe("AudioControl", () => {
  it("toggle reflects enabled via aria-pressed and calls onToggle", () => {
    const props = renderControl();
    expect(toggleButton().getAttribute("aria-pressed")).toBe("false");
    expect(toggleButton().getAttribute("aria-label")).toContain("audio.toggleOn");
    fireEvent.click(toggleButton());
    expect(props.onToggle).toHaveBeenCalledTimes(1);
  });

  it("aria-pressed is true and the label offers turning off when enabled", () => {
    renderControl({ enabled: true, indicator: { state: "live" } });
    expect(toggleButton().getAttribute("aria-pressed")).toBe("true");
    expect(toggleButton().getAttribute("aria-label")).toContain("audio.toggleOff");
    expect(toggleButton().getAttribute("aria-label")).toContain("audio.state.live");
  });

  it("shows the options chevron only when enabled", () => {
    renderControl();
    expect(screen.queryByTestId("audio-options")).toBeNull();
  });

  it("popover holds a 0–100 slider bound to the volume", () => {
    const props = renderControl({ enabled: true, indicator: { state: "live" } });
    openPopover();
    expect(screen.getByRole("dialog")).toBeTruthy();
    const slider = screen.getByRole("slider") as HTMLInputElement;
    expect(slider.min).toBe("0");
    expect(slider.max).toBe("100");
    expect(slider.value).toBe("40");
    expect(slider.getAttribute("aria-valuetext")).toBe("40%");

    fireEvent.change(slider, { target: { value: "60" } });
    expect(props.onVolumeChange).toHaveBeenCalledWith(0.6);
  });

  it("mute button reflects muted and calls onToggleMute", () => {
    const props = renderControl({ enabled: true, muted: true, indicator: { state: "live" } });
    openPopover();
    const mute = screen.getByTestId("audio-mute");
    expect(mute.getAttribute("aria-pressed")).toBe("true");
    fireEvent.click(mute);
    expect(props.onToggleMute).toHaveBeenCalledTimes(1);
  });

  it("Escape and an outside mousedown close the popover", () => {
    renderControl({ enabled: true, indicator: { state: "live" } });
    openPopover();
    fireEvent.keyDown(document, { key: "Escape" });
    expect(screen.queryByRole("dialog")).toBeNull();

    openPopover();
    fireEvent.mouseDown(document.body);
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("status line shows the state, and the reason when failed", () => {
    renderControl({
      enabled: true,
      indicator: { state: "failed", reasonKey: "no_device" },
    });
    openPopover();
    const status = screen.getByRole("status");
    expect(status.textContent).toContain("audio.state.failed");
    expect(status.textContent).toContain("audio.reason.no_device");
  });

  it("a blocked failure is visible on the toggle even when disabled", () => {
    renderControl({ enabled: false, indicator: { state: "failed", reasonKey: "blocked" } });
    expect(toggleButton().getAttribute("title")).toContain("audio.reason.blocked");
    expect(screen.getByTestId("audio-dot").className).toContain("bg-destructive");
  });

  it.each([
    ["live", "bg-success"],
    ["starting", "bg-warning"],
    ["failed", "bg-destructive"],
    ["silent", "ring-muted-foreground"],
  ] as const)("state %s renders dot class %s", (state, cls) => {
    renderControl({ enabled: true, indicator: { state } });
    expect(screen.getByTestId("audio-dot").className).toContain(cls);
  });

  it("no dot while off", () => {
    renderControl();
    expect(screen.queryByTestId("audio-dot")).toBeNull();
  });
});
