/**
 * The page wired together: what an operator sees for the desktop's replies and statuses. Only the
 * socket, the peer connection, the backend and the storage are fake.
 */
import { act, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router";

const page = vi.hoisted(() => ({ consumer: null as unknown, isMobile: false }));

vi.mock("src/pages/DeviceControl/hooks/realtime/useCableConsumer", () => ({
  useCableConsumer: () => ({ consumer: page.consumer }),
}));
vi.mock("src/hooks/useMobileDetect", () => ({ useMobileDetect: () => page.isMobile }));
vi.mock("src/hooks/useGate", () => ({ useGate: () => ({ allowed: true, reason: null }) }));
vi.mock("src/utils/auth", () => ({ getUserId: () => "u-1" }));
vi.mock("src/services/backend/devicesService", () => ({
  devicesService: { get: vi.fn(() => Promise.resolve({ name: "PC", user: { id: "u-1" } })) },
}));
vi.mock("src/services/backend/turnService", () => ({
  turnService: {
    getCredentials: vi.fn(() =>
      Promise.resolve({ ice_servers: [{ urls: "stun:stub.stun.test" }] }),
    ),
  },
}));
vi.mock("src/utils/logger", () => ({
  frontendLogger: { log: vi.fn(), timing: vi.fn(), download: vi.fn() },
}));

import i18n from "i18next";
import "src/i18n";
import { ToastProvider } from "src/components/ui";
import { makeMockConsumer, type MockConsumer } from "src/pages/DeviceControl/hooks/realtime/__tests__/mockConsumer";
import { installRtcGlobals, lastStub, restoreRtcGlobals } from "src/pages/DeviceControl/hooks/realtime/__tests__/rtcStub";
import DeviceControl from "src/pages/DeviceControl/DeviceControl";

interface Sent {
  id: string;
  command: string;
  payload?: Record<string, unknown>;
}

let consumer: MockConsumer;

const receive = (message: unknown) => act(() => consumer.emitReceived("CommandChannel", message));
const sent = () =>
  consumer.records
    .filter((r) => r.channel === "CommandChannel")
    .flatMap((r) => r.sub.send.mock.calls.map(([message]) => message as Sent));
/** Answers the last command with an error, as the desktop does. */
const refuse = (command: string, error: string) => {
  const last = sent().at(-1)!;
  expect(last.command).toBe(command);
  receive({ id: last.id, status: "error", error });
};
const click = (name: string | RegExp) => fireEvent.click(screen.getByRole("button", { name }));

async function open({ isMobile = false } = {}) {
  page.isMobile = isMobile;
  render(
    <MemoryRouter>
      <ToastProvider>
        <DeviceControl wsUrl="ws://test" />
      </ToastProvider>
    </MemoryRouter>,
  );
  // Device and permissions.
  await act(() => new Promise((resolve) => setTimeout(resolve, 0)));
  act(() => consumer.emitConnected("CommandChannel"));
}

describe("DeviceControl", () => {
  beforeEach(async () => {
    vi.stubGlobal("localStorage", {
      getItem: () => null,
      setItem: () => {},
      removeItem: () => {},
    });
    window.history.replaceState({}, "", "/?device_id=d-1");
    installRtcGlobals();
    await i18n.changeLanguage("en");
    consumer = makeMockConsumer();
    page.consumer = consumer;
  });

  afterEach(() => {
    restoreRtcGlobals();
    vi.unstubAllGlobals();
    window.history.replaceState({}, "", "/");
  });

  it("shows a refused power command as a toast, in both languages", async () => {
    await open();
    for (const [language, prefix] of [
      ["en", "The device reported an error"],
      ["uk", "Пристрій повідомив про помилку"],
    ]) {
      await act(async () => {
        await i18n.changeLanguage(language);
      });
      click(i18n.t("deviceControl:topbar.power.title"));
      fireEvent.click(
        screen.getByRole("menuitem", { name: i18n.t("deviceControl:manual.power.sleep") }),
      );
      refuse("power.sleep", `sleep is off (${language})`);
      expect(screen.getByText(`${prefix}: sleep is off (${language})`)).toBeTruthy();
    }
  });

  it("shows a failed terminal command in the terminal output, without a toast", async () => {
    await open();
    click("Manual");
    click("Terminal");
    click("Who Am I");
    refuse("terminal.whoAmI", "shell is gone");

    expect(screen.getByText("shell is gone").tagName).toBe("PRE");
    expect(screen.queryByText(/reported an error/)).toBeNull();
  });

  it("shows a refused kill from the process list in the terminal output", async () => {
    await open();
    click("Manual");
    click("Terminal");
    click("List All Processes");
    receive({ id: sent().at(-1)!.id, status: "success", result: [{ Pid: 7, Name: "init" }] });
    // The last one is in the list; the other belongs to the PID field.
    fireEvent.click(screen.getAllByRole("button", { name: "Kill" }).at(-1)!);
    refuse("terminal.killProcess", "access denied");

    expect(screen.getByText("access denied").tagName).toBe("PRE");
    expect(screen.queryByText(/reported an error/)).toBeNull();
  });

  it.each([
    ["puts a process back in the list when its kill fails", { status: "error", error: "no" }, true],
    ["keeps a killed process out of the list", { status: "success", result: { success: true } }, false],
  ])("%s", async (_name, reply, listed) => {
    await open();
    click("Manual");
    click("Terminal");
    click("List All Processes");
    receive({ id: sent().at(-1)!.id, status: "success", result: [{ Pid: 7, Name: "init" }] });
    fireEvent.click(screen.getAllByRole("button", { name: "Kill" }).at(-1)!);
    expect(screen.queryByRole("cell", { name: "init" })).toBeNull();

    receive({ id: sent().at(-1)!.id, ...reply });

    expect(screen.queryAllByRole("cell", { name: "init" })).toHaveLength(listed ? 1 : 0);
  });

  it("does not put a process back in a list that was refreshed after the kill", async () => {
    await open();
    click("Manual");
    click("Terminal");
    click("List All Processes");
    receive({ id: sent().at(-1)!.id, status: "success", result: [{ Pid: 7, Name: "init" }] });
    fireEvent.click(screen.getAllByRole("button", { name: "Kill" }).at(-1)!);
    const kill = sent().at(-1)!;
    click("Refresh");
    receive({ id: sent().at(-1)!.id, status: "success", result: [{ Pid: 8, Name: "sshd" }] });

    receive({ id: kill.id, status: "error", error: "not running" });

    expect(screen.getByRole("cell", { name: "sshd" })).toBeTruthy();
    expect(screen.queryByRole("cell", { name: "init" })).toBeNull();
  });

  it("stops loading when the process list fails", async () => {
    await open();
    click("Manual");
    click("Terminal");
    click("List All Processes");
    expect(screen.getByText("Loading processes...")).toBeTruthy();

    refuse("terminal.listProcesses", "access denied");

    expect(screen.queryByText("Loading processes...")).toBeNull();
    expect(screen.queryByText(/reported an error/)).toBeNull();
  });

  it.each([
    ["Mouse", "Scroll Up", "mouse.scroll"],
    ["Keyboard", "Key Down", "keyboard.keyDown"],
  ])("keeps quiet about failed %s commands", async (tab, button, command) => {
    await open();
    click("Manual");
    click(tab);
    if (tab === "Keyboard") {
      fireEvent.change(screen.getByPlaceholderText("e.g. A, Enter, VK_F1"), {
        target: { value: "A" },
      });
    }
    click(button);
    refuse(command, "input refused");
    expect(screen.queryByText(/input refused/)).toBeNull();

    click("Terminal");
    expect(screen.queryByText(/input refused/)).toBeNull();
  });

  it("ignores an error meant for another tab", async () => {
    await open();
    receive({ id: "not-ours", status: "error", error: "elsewhere" });
    expect(screen.queryByText(/elsewhere/)).toBeNull();
  });

  it.each([
    ["desktop", false],
    ["mobile", true],
  ])("passes the device's status to the %s layout", async (_layout, isMobile) => {
    await open({ isMobile });
    const state = { state: "unavailable", reason: "no_display" };
    const usable = () => {
      if (isMobile) {
        return !(screen.getByRole("button", { name: "Keyboard" }) as HTMLButtonElement).disabled;
      }
      return !(screen.getByRole("button", { name: "Scroll Up" }) as HTMLButtonElement).disabled;
    };
    click(isMobile ? "Open controls" : "Manual");
    expect(usable()).toBe(true);

    receive({ command: "webrtc.display_status", payload: { screen: state, input: state } });

    expect(usable()).toBe(false);
  });

  it("blocks the mobile keyboard while there is no picture", async () => {
    await open({ isMobile: true });
    click("Open controls");
    const keyboard = () => screen.getByRole("button", { name: "Keyboard" }) as HTMLButtonElement;
    const report = (state: unknown) =>
      receive({
        command: "webrtc.display_status",
        payload: { screen: state, input: { state: "available" } },
      });
    expect(keyboard().disabled).toBe(false);

    report({ state: "unavailable", reason: "no_picture" });
    expect(keyboard().disabled).toBe(true);

    report({ state: "available" });
    expect(keyboard().disabled).toBe(false);
  });

  const reportScreen = (screenState: unknown) =>
    receive({
      command: "webrtc.display_status",
      payload: { screen: screenState, input: { state: "available" } },
    });
  const NO_PICTURE = { state: "unavailable", reason: "no_picture" };
  /** Everything sent to the device's keyboard and mouse. */
  const input = () =>
    sent()
      .filter((m) => /^(keyboard|mouse)\./.test(m.command))
      .map((m) => `${m.command} ${Object.values(m.payload ?? {}).join()}`);

  it("releases a repeating key after its last press when the picture is lost", async () => {
    await open();
    click(i18n.t("deviceControl:manual.quick.startStream"));
    await act(() => new Promise((resolve) => setTimeout(resolve, 0)));
    act(() => lastStub()!.emitConnectionState("connected"));
    const layer = document.querySelector(".overlay")!;
    const shift = { key: "Shift", code: "ShiftLeft", keyCode: 16 };
    for (let i = 0; i < 3; i++) fireEvent.keyDown(layer, shift);
    const press = input()[0];
    expect(press).toMatch(/^keyboard\.keyDown \d+$/);

    reportScreen(NO_PICTURE);
    fireEvent.keyDown(document.body, shift);

    expect(input()).toEqual([press, press, press, press.replace("keyDown", "keyUp")]);
    reportScreen({ state: "available" });
    reportScreen(NO_PICTURE);
    expect(input()).toHaveLength(4);
  });

  /** Starts the stream, and returns its input channel, confirmed if asked. */
  const startStream = async (confirmed: boolean) => {
    click(i18n.t("deviceControl:manual.quick.startStream"));
    await act(() => new Promise((resolve) => setTimeout(resolve, 0)));
    const channel = lastStub()!.channels.input;
    act(() => {
      lastStub()!.emitConnectionState("connected");
      channel.emitOpen();
      if (confirmed) channel.emitMessage({ command: "input.ready" });
    });
    return channel;
  };
  const direct = (channel: { send: { mock: { calls: [string][] } } }) =>
    channel.send.mock.calls.map(([text]) => JSON.parse(text) as Sent);

  it("sends mouse and keyboard on the channel and everything else on the socket", async () => {
    await open();
    const channel = await startStream(true);
    const layer = document.querySelector(".overlay")!;
    const key = { key: "a", code: "KeyA", keyCode: 65 };
    fireEvent.keyDown(layer, key);
    fireEvent.keyUp(layer, key);
    click("Manual");
    click("Mouse");
    click("Scroll Up");
    click("Terminal");
    click("Who Am I");

    expect(direct(channel).map((m) => m.command)).toEqual([
      "keyboard.keyDown", "keyboard.keyUp", "mouse.scroll",
    ]);
    expect(input()).toEqual([]);
    expect(sent().at(-1)!.command).toBe("terminal.whoAmI");
  });

  it("keeps answers from the channel out of the terminal output and the toasts", async () => {
    await open();
    const channel = await startStream(true);
    click("Manual");
    click("Mouse");
    click("Scroll Up");
    click("Scroll Down");
    const [first, second] = direct(channel);
    act(() => {
      channel.emitMessage({ id: first.id, status: "success", result: null });
      channel.emitMessage({ id: second.id, status: "error", error: "input refused" });
    });

    click("Terminal");
    expect(screen.queryByText(first.id, { exact: false })).toBeNull();
    expect(screen.queryByText("null")).toBeNull();
    expect(screen.queryByText(/input refused/)).toBeNull();
  });

  it("releases a key pressed over the socket there, and then moves to the channel", async () => {
    await open();
    const channel = await startStream(false);
    const layer = document.querySelector(".overlay")!;
    const shift = { key: "Shift", code: "ShiftLeft", keyCode: 16 };
    fireEvent.keyDown(layer, shift);
    act(() => channel.emitMessage({ command: "input.ready" }));
    fireEvent.keyUp(layer, shift);
    expect(channel.send).not.toHaveBeenCalled();
    expect(input()).toHaveLength(2);

    receive({ id: sent().at(-1)!.id, status: "success" });
    fireEvent.keyDown(layer, shift);
    fireEvent.keyUp(layer, shift);

    expect(direct(channel).map((m) => m.command)).toEqual(["keyboard.keyDown", "keyboard.keyUp"]);
    expect(input()).toHaveLength(2);
  });

  it("goes on over the socket when the connection is lost", async () => {
    await open();
    const channel = await startStream(true);
    act(() => lastStub()!.emitConnectionState("disconnected"));
    click("Manual");
    click("Mouse");
    click("Scroll Up");

    expect(channel.send).not.toHaveBeenCalled();
    expect(input()).toHaveLength(1);
  });

  it("sends nothing at a loss when nothing is held", async () => {
    await open();
    reportScreen(NO_PICTURE);
    expect(input()).toEqual([]);
  });

  it("leaves manual input as it is while there is no picture", async () => {
    await open();
    click("Manual");
    receive({
      command: "webrtc.display_status",
      payload: {
        screen: { state: "unavailable", reason: "no_picture" },
        input: { state: "available" },
      },
    });
    expect((screen.getByRole("button", { name: "Scroll Up" }) as HTMLButtonElement).disabled).toBe(false);
  });
});
