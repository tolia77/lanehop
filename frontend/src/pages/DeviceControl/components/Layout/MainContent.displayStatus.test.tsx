/**
 * What the operator sees for each `webrtc.display_status`, from the socket message to the text.
 * Uses the real router, hooks and translations; only the socket and the peer connection are fake.
 */
import { act, fireEvent, render, screen } from "@testing-library/react";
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
import { InputRouter } from "src/pages/DeviceControl/services/input/InputRouter";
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
import type { PermissionsSubset } from "src/types";
import MainContent from "./MainContent";

const noop = () => {};
const inputRouter = new InputRouter({ relay: () => true, onAnswer: noop });
const sendMessage = vi.fn();
const addAction = vi.fn();
const PERMISSIONS = {
  access_mouse: true,
  access_keyboard: true,
  access_terminal: true,
  manage_power: true,
} as PermissionsSubset;
let rtc: ReturnType<typeof useWebRtc>;

function Harness({
  consumer,
  isMobile = false,
  activeMode = "interactive",
  permissions = PERMISSIONS,
}: {
  consumer: MockConsumer;
  isMobile?: boolean;
  activeMode?: "interactive" | "manual";
  permissions?: PermissionsSubset;
}) {
  rtc = useWebRtc({ sendMessage, inputRouter });
  useDeviceSocket(consumer as never, {
    onSignaling: rtc.handleSignalingMessage,
    onTerminalOutput: noop,
    onCommandResult: noop,
    onProcessList: noop,
    onAnswer: noop,
    onConnected: noop,
  });
  return (
    <MainContent
      disabled={false}
      inputDisabled={false}
      addAction={addAction}
      releaseHeld={noop}
      activeMode={activeMode}
      permissions={permissions}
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
const inputLayer = () => document.querySelector(".overlay");
/** Gives the video a size, so pointer events can be turned into remote coordinates. */
const sizeVideo = () => {
  const node = video()!;
  Object.defineProperty(node, "videoWidth", { configurable: true, value: 1920 });
  Object.defineProperty(node, "videoHeight", { configurable: true, value: 1080 });
  vi.spyOn(node.parentElement!, "getBoundingClientRect").mockReturnValue(
    new DOMRect(0, 0, 1920, 1080),
  );
};
/** Longer than the long press that turns a touch into a held button. */
const settle = () => act(() => new Promise((resolve) => setTimeout(resolve, 450)));

describe.each([
  ["desktop", false],
  ["mobile", true],
])("display status on %s", (_layout, isMobile) => {
  let consumer: MockConsumer;
  let view: ReturnType<typeof render>;
  const tree = (permissions = PERMISSIONS) => (
    <I18nextProvider i18n={i18n}>
      <Harness consumer={consumer} isMobile={isMobile} permissions={permissions} />
    </I18nextProvider>
  );

  const report = (payload: unknown) =>
    act(() =>
      consumer.emitReceived("CommandChannel", {
        command: "webrtc.display_status",
        payload,
      }),
    );

  const start = () =>
    act(async () => {
      rtc.startWebRtc();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
  /** The desktop reports after the offer and before the connection is up. */
  const connect = async (status?: unknown) => {
    await start();
    if (status) report(status);
    act(() => lastStub()!.emitConnectionState("connected"));
  };

  beforeEach(async () => {
    addAction.mockClear();
    installRtcGlobals();
    await i18n.changeLanguage("en");
    consumer = makeMockConsumer();
    view = render(tree());
  });

  const NO_PICTURE = { screen: unavailable("no_picture"), input: AVAILABLE };
  const wakeButton = () => screen.queryByRole("button", { name: /Wake screen|Розбудити екран/ });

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

  it("covers the video and says the session is not supported yet, in both languages", async () => {
    await connect({
      screen: unavailable("unsupported_session"),
      input: unavailable("unsupported_session"),
    });

    expectVideoCovered();
    expect(inputNotice()).toBeNull();
    expect(screenNotice()?.textContent).toContain("can't be viewed or controlled");
    expect(screenNotice()?.textContent).toContain("desktop session that is not supported yet");

    await act(async () => {
      await i18n.changeLanguage("uk");
    });
    expect(screenNotice()?.textContent).toContain("керувати ним неможливо");
    expect(screenNotice()?.textContent).toContain("який поки що не підтримується");
  });

  it.each([
    ["helper_missing", "lanehop-helper package", "пакет lanehop-helper"],
    ["gpu_unsupported", "graphics card", "відеокарті"],
    ["permission_required", "Someone at the device has to allow screen sharing", "має дозволити на ньому показ екрана"],
    ["permission_required", "Installing the lanehop-helper package", "встановити на пристрій пакет lanehop-helper"],
  ])("covers the video and explains %s, in both languages", async (reason, en, uk) => {
    await connect({ screen: unavailable(reason), input: unavailable("unsupported_session") });

    expectVideoCovered();
    expect(screenNotice()?.textContent).toContain(en);
    expect(wakeButton()).toBeNull();

    await act(async () => {
      await i18n.changeLanguage("uk");
    });
    expect(screenNotice()?.textContent).toContain(uk);
  });

  it.each([
    ["unsupported_session", "not supported in the device's current desktop session", "поки що не підтримується"],
    ["helper_missing", "lanehop-helper package", "пакет lanehop-helper"],
    ["permission_required", "Someone at the device has to allow remote control", "має дозволити на ньому віддалене керування"],
    ["permission_required", "Installing the lanehop-helper package", "встановити на пристрій пакет lanehop-helper"],
    ["no_picture", "Another user may be using the device", "працює інший користувач"],
  ])("shows the video and explains %s for the input, in both languages", async (reason, en, uk) => {
    await connect({ screen: AVAILABLE, input: unavailable(reason) });

    expect(screenNotice()).toBeNull();
    expect(inputNotice()?.textContent).toContain(en);

    await act(async () => {
      await i18n.changeLanguage("uk");
    });
    expect(inputNotice()?.textContent).toContain(uk);
  });

  it("names no display system in any text", () => {
    for (const language of ["en", "uk"])
      for (const namespace of ["deviceControl", "clipboard"])
        expect(JSON.stringify(i18n.getResourceBundle(language, namespace))).not.toMatch(/wayland/i);
  });

  it("uncovers the same video when the screen returns", async () => {
    await connect({ screen: unavailable("error"), input: AVAILABLE });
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

  it("covers the video without a picture and offers to wake it, in both languages", async () => {
    await connect({ screen: AVAILABLE, input: AVAILABLE });
    const node = video();

    report(NO_PICTURE);
    expectVideoCovered();
    expect(screenNotice()?.textContent).toContain("may be asleep, switched off or disconnected");
    expect(wakeButton()?.textContent).toBe("Wake screen");

    await act(async () => {
      await i18n.changeLanguage("uk");
    });
    expect(screenNotice()?.textContent).toContain("у режимі сну, вимкнений чи від'єднаний");
    expect(wakeButton()?.textContent).toBe("Розбудити екран");

    report({ screen: AVAILABLE, input: AVAILABLE });
    expect(screenNotice()).toBeNull();
    expect(video()).toBe(node);
    expect(inputLayer()).not.toBeNull();
  });

  it("wakes the screen by moving the pointer only, as often as asked", async () => {
    // The video never had a size: the monitor slept before the viewer connected.
    await connect(NO_PICTURE);
    expect(addAction).not.toHaveBeenCalled();

    for (let press = 1; press <= 2; press++) {
      addAction.mockClear();
      fireEvent.click(wakeButton()!);
      const sent = addAction.mock.calls.map(([action]) => action);
      expect(sent.map((action) => action.type)).toEqual(["mouse.move", "mouse.move"]);
      expect(sent[0].payload).not.toEqual(sent[1].payload);
      expect(sent.every(({ payload }) => payload.X > 50 && payload.Y > 50)).toBe(true);
    }
  });

  it("offers no waking when it cannot work", async () => {
    await connect({ screen: unavailable("no_picture"), input: unavailable("error") });
    expect(screenNotice()).not.toBeNull();
    expect(wakeButton()).toBeNull();

    report({ screen: unavailable("error"), input: AVAILABLE });
    expect(screenNotice()).not.toBeNull();
    expect(wakeButton()).toBeNull();

    report(NO_PICTURE);
    expect(wakeButton()).not.toBeNull();
  });

  it("offers no waking next to a failed connection", async () => {
    await start();
    report(NO_PICTURE);
    act(() => lastStub()!.emitConnectionState("failed"));
    expect(screenNotice()).not.toBeNull();
    expect(wakeButton()).toBeNull();
  });

  it("offers no waking without the mouse permission", async () => {
    view.rerender(tree({ ...PERMISSIONS, access_mouse: false }));
    await connect(NO_PICTURE);
    expect(screenNotice()).not.toBeNull();
    expect(wakeButton()).toBeNull();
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
    await start();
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
    expect(inputLayer()).toBeNull();
    expect(document.querySelector('[aria-hidden="true"].rounded-full')).toBeNull();

    await act(async () => {
      await i18n.changeLanguage("uk");
    });
    expect(inputNotice()?.textContent).toContain("не працює");
  });

  it("sends nothing more once input is lost in the middle of a gesture, and works again after", async () => {
    await connect({ screen: AVAILABLE, input: AVAILABLE });
    sizeVideo();
    const touch = { pointerId: 1, button: 0, buttons: 1, clientX: 100, clientY: 100 };
    fireEvent.pointerDown(inputLayer()!, touch);
    // Waits for the next animation frame, or for the long press on mobile.
    if (!isMobile) fireEvent.pointerMove(inputLayer()!, { ...touch, clientX: 150 });
    addAction.mockClear();

    report({ screen: AVAILABLE, input: unavailable("error") });
    await settle();
    expect(addAction).not.toHaveBeenCalled();

    report({ screen: AVAILABLE, input: AVAILABLE });
    fireEvent.pointerDown(inputLayer()!, { ...touch, pointerId: 2 });
    fireEvent.pointerUp(inputLayer()!, { ...touch, pointerId: 2, buttons: 0 });
    expect(addAction.mock.calls.map(([action]) => action.type)).toEqual([
      "mouse.move",
      "mouse.down",
      "mouse.up",
    ]);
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

  it("forgets the status when a failed connection is retried", async () => {
    await start();
    report({ screen: unavailable("no_display"), input: unavailable("no_display") });
    act(() => lastStub()!.emitConnectionState("failed"));
    expect(screenNotice()).not.toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Retry Connection" }));
    // The device has gone offline and reports nothing this time.
    await act(() => new Promise((resolve) => setTimeout(resolve, 0)));
    act(() => lastStub()!.emitConnectionState("failed"));

    expect(screen.getByText("Connection failed")).toBeTruthy();
    expect(screenNotice()).toBeNull();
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

describe("display status in manual mode", () => {
  let consumer: MockConsumer;
  const show = (permissions?: PermissionsSubset) =>
    render(
      <I18nextProvider i18n={i18n}>
        <Harness consumer={consumer} activeMode="manual" permissions={permissions} />
      </I18nextProvider>,
    );
  const report = (input: unknown) =>
    act(() =>
      consumer.emitReceived("CommandChannel", {
        command: "webrtc.display_status",
        payload: { screen: AVAILABLE, input },
      }),
    );
  const open = (tab: string) => fireEvent.click(screen.getByRole("button", { name: tab }));
  const text = () => document.body.textContent;
  /** Controls that respect the section's own switch: number, text and buttons under the tabs. */
  const controls = () =>
    [...document.querySelectorAll<HTMLButtonElement | HTMLInputElement>(".p-6 button, .p-6 input")];

  beforeEach(async () => {
    installRtcGlobals();
    await i18n.changeLanguage("en");
    consumer = makeMockConsumer();
  });
  afterEach(() => restoreRtcGlobals());

  it.each(["Mouse", "Keyboard"])("disables the %s tab and says why, until input works", (tab) => {
    show();
    open(tab);
    expect(text()).not.toContain("control doesn't work");
    expect(controls().some((c) => !c.disabled)).toBe(true);

    report(unavailable("no_display"));
    expect(controls().length).toBeGreaterThan(0);
    expect(controls().every((c) => c.disabled)).toBe(true);
    expect(text()).toContain("control doesn't work");
    expect(text()).toContain("No display was found");

    report(AVAILABLE);
    expect(text()).not.toContain("control doesn't work");
    expect(controls().some((c) => !c.disabled)).toBe(true);
  });

  it.each(["Power", "Terminal"])("leaves the %s tab as it is", (tab) => {
    show();
    open(tab);
    const before = controls().map((c) => c.disabled);

    report(unavailable("no_display"));

    expect(controls().map((c) => c.disabled)).toEqual(before);
    expect(before).toContain(false);
    expect(text()).not.toContain("control doesn't work");
  });

  it("names a missing permission instead of the reason", () => {
    show({ ...PERMISSIONS, access_mouse: false });
    report(unavailable("no_display"));

    expect(text()).toContain("You don't have permission");
    expect(text()).not.toContain("control doesn't work");
    expect(controls().every((c) => c.disabled)).toBe(true);
  });
});
