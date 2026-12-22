/**
 * What the operator sees for each `webrtc.display_status`, from the socket message to the text.
 * Uses the real router, hooks and translations; only the socket and the peer connection are fake.
 */
import { act, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { I18nextProvider } from "react-i18next";

vi.mock("src/services/backend/turnService", () => ({
  turnService: {
    getCredentials: vi.fn(() =>
      Promise.resolve({ ice_servers: [{ urls: "stun:stub.stun.test" }] }),
    ),
  },
}));

vi.mock("src/utils/logger", () => ({
  frontendLogger: { log: vi.fn(), timing: vi.fn() },
}));

import i18n from "i18next";
import "src/i18n";
import { useDeviceSocket } from "src/pages/DeviceControl/hooks/realtime/useDeviceSocket";
import { useWebRtc } from "src/pages/DeviceControl/hooks/realtime/useWebRtc";
import {
  makeMockConsumer,
  type MockConsumer,
} from "src/pages/DeviceControl/hooks/realtime/__tests__/mockConsumer";
import {
  installRtcGlobals,
  lastStub,
  restoreRtcGlobals,
} from "src/pages/DeviceControl/hooks/realtime/__tests__/rtcStub";
import MainContent from "./MainContent";

const noop = () => {};
const sendMessage = vi.fn();
let rtc: ReturnType<typeof useWebRtc>;

function Harness({ consumer, isMobile }: { consumer: MockConsumer; isMobile: boolean }) {
  rtc = useWebRtc({ sendMessage });
  useDeviceSocket(consumer as never, {
    onSignaling: rtc.handleSignalingMessage,
    onTerminalOutput: noop,
    onCommandResult: noop,
    onProcessList: noop,
  });
  return (
    <MainContent
      disabled={false}
      addAction={noop}
      activeMode="interactive"
      videoRef={rtc.videoRef}
      setVideoNode={rtc.setVideoNode}
      connectionState={rtc.connectionState}
      hasReceivedFrame={rtc.hasReceivedFrame}
      retryWebRtc={rtc.retryWebRtc}
      displayStatus={rtc.displayStatus}
      isMobile={isMobile}
    />
  );
}

const AVAILABLE = { state: "available" };
const unavailable = (reason?: string) => ({ state: "unavailable", reason });

const video = () => document.querySelector("video");
const screenNotice = () => screen.queryByTestId("screen-unavailable");
/** The notice's opaque layer over the whole video, with no input layer left active. */
const expectVideoCovered = () => {
  const cover = screenNotice()!.parentElement!;
  expect(cover.className).toMatch(/\babsolute inset-0 z-20\b.*\bbg-\[#\w+\](?!\/)/);
  // Same frame as the video's container, which fills it.
  expect(cover.parentElement).toBe(video()!.parentElement!.parentElement);
  expect(document.querySelector(".overlay")).toBeNull();
};
const inputNotice = () => screen.queryByTestId("input-unavailable");

describe.each([
  ["desktop", false],
  ["mobile", true],
])("display status on %s", (_layout, isMobile) => {
  let consumer: MockConsumer;

  const report = (payload: unknown) =>
    act(() =>
      consumer.emitReceived("CommandChannel", {
        command: "webrtc.display_status",
        payload,
      }),
    );

  const connect = async () => {
    await act(async () => {
      rtc.startWebRtc();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    act(() => lastStub()!.emitConnectionState("connected"));
  };

  beforeEach(async () => {
    installRtcGlobals();
    await i18n.changeLanguage("en");
    consumer = makeMockConsumer();
    render(
      <I18nextProvider i18n={i18n}>
        <Harness consumer={consumer} isMobile={isMobile} />
      </I18nextProvider>,
    );
  });

  afterEach(() => {
    act(() => rtc.stopWebRtc());
    restoreRtcGlobals();
  });

  it("shows only the video when the desktop reports nothing", async () => {
    await connect();
    expect(video()).not.toBeNull();
    expect(screen.queryByRole("status")).toBeNull();
  });

  it("shows only the video when both parts work", async () => {
    await connect();
    const node = video();
    report({ screen: AVAILABLE, input: AVAILABLE });
    expect(video()).toBe(node);
    expect(screen.queryByRole("status")).toBeNull();
  });

  it("covers the video and says Wayland is not supported yet, in both languages", async () => {
    // Arrives before the connection is up, as in a real session.
    report({
      screen: unavailable("unsupported_session"),
      input: unavailable("unsupported_session"),
    });
    await connect();

    expectVideoCovered();
    expect(inputNotice()).toBeNull();
    expect(screenNotice()?.textContent).toContain("can't be viewed or controlled");
    expect(screenNotice()?.textContent).toContain("Wayland is not supported yet");

    await act(async () => {
      await i18n.changeLanguage("uk");
    });
    expect(screenNotice()?.textContent).toContain("керувати ним неможливо");
    expect(screenNotice()?.textContent).toContain("Wayland поки що не підтримується");
  });

  it("uncovers the same video when the screen returns", async () => {
    report({ screen: unavailable("error"), input: AVAILABLE });
    await connect();
    const node = video();
    expectVideoCovered();
    // The first-frame listener is attached at connect, notice or not.
    act(() => void node!.dispatchEvent(new Event("playing")));
    expect(rtc.hasReceivedFrame).toBe(true);

    report({ screen: AVAILABLE, input: AVAILABLE });

    expect(screenNotice()).toBeNull();
    expect(video()).toBe(node);
    expect(document.querySelector(".overlay")).not.toBeNull();
  });

  it("does not claim control is lost when only the screen is unavailable", async () => {
    await connect();
    report({ screen: unavailable("error"), input: AVAILABLE });
    expect(screenNotice()?.textContent).toContain("can't be viewed");
    expect(screenNotice()?.textContent).not.toContain("controlled");

    await act(async () => {
      await i18n.changeLanguage("uk");
    });
    expect(screenNotice()?.textContent).toContain("Переглядати екран");
    expect(screenNotice()?.textContent).not.toContain("керувати");
  });

  it("explains the screen next to the failure when the connection fails", async () => {
    await act(async () => {
      rtc.startWebRtc();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    report({ screen: unavailable("no_display"), input: unavailable("no_display") });
    act(() => lastStub()!.emitConnectionState("failed"));

    expect(screen.getByText("Connection failed")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Retry Connection" })).toBeTruthy();
    expect(screenNotice()?.textContent).toContain("No display was found");
  });

  it("keeps the same video and says control does not work, in both languages", async () => {
    await connect();
    const node = video();
    report({ screen: AVAILABLE, input: unavailable("error") });

    expect(video()).toBe(node);
    expect(screenNotice()).toBeNull();
    expect(inputNotice()?.textContent).toContain("control doesn't work");

    await act(async () => {
      await i18n.changeLanguage("uk");
    });
    expect(inputNotice()?.textContent).toContain("не працює");
  });

  it("shows the general text for an unknown or missing reason", async () => {
    await connect();
    for (const reason of ["gpu_on_fire", undefined]) {
      report({ screen: unavailable(reason), input: AVAILABLE });
      expect(screenNotice()?.textContent).toContain("Something went wrong with the screen");

      report({ screen: AVAILABLE, input: unavailable(reason) });
      expect(inputNotice()?.textContent).toContain("Something went wrong with mouse and keyboard");
    }
  });

  it("forgets the status when the stream is stopped", async () => {
    await connect();
    report({ screen: unavailable("no_display"), input: unavailable("no_display") });
    expect(screenNotice()).not.toBeNull();

    act(() => rtc.stopWebRtc());
    await connect();

    expect(screenNotice()).toBeNull();
    expect(video()).not.toBeNull();
  });
});
