/**
 * What the clipboard pill says for each `webrtc.clipboard_status`, from the socket message to the
 * text. Uses the real router, hooks and translations; only the socket and the peer connection are
 * fake.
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
import ClipboardPill from "./ClipboardPill";

const noop = () => {};
const inputRouter = new InputRouter({ relay: () => true, onAnswer: noop });
const sendMessage = vi.fn();
const togglePause = vi.fn();
const NO_ACCESS = { canRead: false, canWrite: false, isSecureContext: false };
const FULL_ACCESS = { canRead: true, canWrite: true, isSecureContext: true };
let rtc: ReturnType<typeof useWebRtc>;

function Harness({ consumer, browserCaps }: { consumer: MockConsumer; browserCaps: typeof FULL_ACCESS }) {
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
    <ClipboardPill
      webRtcUp={rtc.connectionState === "connected"}
      desktopStatus={rtc.clipboardStatus}
      isPaused={false}
      togglePause={togglePause}
      status="idle"
      cachedDesktopCaps={null}
      lastRefusal={null}
      lastSyncAt={null}
      browserCaps={browserCaps}
    />
  );
}

describe("clipboard status on the pill", () => {
  let consumer: MockConsumer;

  const show = (browserCaps = FULL_ACCESS) =>
    render(
      <I18nextProvider i18n={i18n}>
        <Harness consumer={consumer} browserCaps={browserCaps} />
      </I18nextProvider>,
    );
  const report = (payload: unknown) =>
    act(() =>
      consumer.emitReceived("CommandChannel", { command: "webrtc.clipboard_status", payload }),
    );
  /** The desktop reports after the offer and before the connection is up. */
  const connect = async (status?: unknown) => {
    await act(async () => {
      rtc.startWebRtc();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    if (status) report(status);
    act(() => lastStub()!.emitConnectionState("connected"));
  };
  const pill = () => screen.getByRole("button");
  const expectAsToday = () => {
    expect(pill().textContent).toBe("Clipboard ready");
    expect(pill().title).toBe("Click to pause clipboard sync");
    expect(pill().getAttribute("aria-label")).toBeNull();
  };

  beforeEach(async () => {
    togglePause.mockClear();
    installRtcGlobals();
    await i18n.changeLanguage("en");
    consumer = makeMockConsumer();
  });

  afterEach(() => {
    act(() => rtc.stopWebRtc());
    restoreRtcGlobals();
  });

  it.each([
    ["no status", undefined],
    ["a working clipboard", { state: "available" }],
    ["an unreadable status", { state: "dim" }],
  ])("shows nothing new for %s", async (_name, payload) => {
    show();
    await connect(payload);
    expectAsToday();
  });

  it("says that the session is not supported in the tooltip and the accessible name, in both languages", async () => {
    show();
    await connect({ state: "unavailable", reason: "unsupported_session" });

    expect(pill().textContent).toBe("Clipboard unavailable");
    expect(pill().title).toContain("not supported in the device's current desktop session yet");
    expect(
      screen.getByRole("button", { name: /Clipboard unavailable.*not supported in the device's current desktop session yet/ }),
    ).toBeTruthy();

    await act(async () => {
      await i18n.changeLanguage("uk");
    });
    expect(pill().textContent).toBe("Буфер обміну недоступний");
    expect(pill().title).toContain("він поки що не підтримується");
    expect(
      screen.getByRole("button", { name: /недоступний.*він поки що не підтримується/ }),
    ).toBeTruthy();
  });

  it.each(["en", "uk"])("has a text for every reason in %s", async (language) => {
    await i18n.changeLanguage(language);
    show();
    await connect();
    const titles = ["unsupported_session", "no_display", "login_screen", "error"].map((reason) => {
      report({ state: "unavailable", reason });
      return pill().title;
    });
    expect(new Set(titles).size).toBe(4);
    for (const title of titles) expect(title).not.toContain("pill.");

    // Unknown and missing reasons get the general text.
    for (const reason of ["gpu_on_fire", undefined]) {
      report({ state: "unavailable", reason });
      expect(pill().title).toBe(titles[3]);
    }
  });

  it("outranks the browser's own clipboard problems", async () => {
    show(NO_ACCESS);
    await connect();
    expect(pill().textContent).toBe("Use Chrome or Edge");

    report({ state: "unavailable", reason: "error" });
    expect(pill().textContent).toBe("Clipboard unavailable");
  });

  it("ignores clicks only while unavailable, and stays focusable", async () => {
    show();
    await connect();
    report({ state: "unavailable", reason: "error" });

    fireEvent.click(pill());
    expect(togglePause).not.toHaveBeenCalled();
    expect(pill().getAttribute("aria-disabled")).toBe("true");
    expect(pill().hasAttribute("disabled")).toBe(false);

    report({ state: "available" });
    fireEvent.click(pill());
    expect(togglePause).toHaveBeenCalledOnce();
    expect(pill().hasAttribute("aria-disabled")).toBe(false);
  });

  it("returns to normal when the clipboard does", async () => {
    show();
    await connect();
    report({ state: "unavailable", reason: "error" });
    report({ state: "available" });
    expectAsToday();
  });

  it("forgets the status when the stream is stopped", async () => {
    show();
    await connect();
    report({ state: "unavailable", reason: "error" });

    act(() => rtc.stopWebRtc());
    await connect();

    expectAsToday();
  });
});
