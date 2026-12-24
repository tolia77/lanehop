/**
 * What the device gets for keys and buttons whose own release the page cannot see, on both paths.
 * The page is wired together; only the socket, the peer connection and the backend are fake.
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
  id?: string;
  command: string;
  payload: Record<string, unknown>;
}

let consumer: MockConsumer;
let order: string[];

/** Everything pressed and released so far, in the order sent, each with its path. */
const name = ({ command, payload }: Sent) => `${command.split(".")[1]} ${payload.Key ?? payload.Button}`;
const isHeldInput = ({ command }: Sent) => /^(keyboard\.key|mouse\.(down|up))/.test(command);
const relayedAll = () =>
  consumer.records
    .filter((r) => r.channel === "CommandChannel")
    .flatMap((r) => r.sub.send.mock.calls.map(([message]) => message as Sent));
const relayed = () => relayedAll().filter(isHeldInput).map(name);
const direct = (peer = lastStub()!) =>
  peer.channels.input.send.mock.calls
    .map(([data]) => JSON.parse(data) as Sent)
    .filter(isHeldInput)
    .map(name);

const layer = () => document.querySelector(".overlay")!;
const CTRL = { key: "Control", code: "ControlLeft" };
const SHIFT = { key: "Shift", code: "ShiftLeft" };
const CMD = { key: "Meta", code: "MetaLeft" };
const C = { key: "c", code: "KeyC" };
const pointer = { pointerId: 1, button: 0, buttons: 1, clientX: 10, clientY: 10 };

/** Connects a peer whose input channel the device confirms. */
const confirm = () => {
  const peer = lastStub()!;
  act(() => {
    peer.emitConnectionState("connected");
    peer.channels.input.emitOpen();
    peer.channels.input.emitMessage({ command: "input.ready" });
  });
  const video = document.querySelector("video")!;
  Object.defineProperty(video, "videoWidth", { configurable: true, value: 1920 });
  Object.defineProperty(video, "videoHeight", { configurable: true, value: 1080 });
  vi.spyOn(video.parentElement!, "getBoundingClientRect").mockReturnValue(new DOMRect(0, 0, 1920, 1080));
  return peer;
};

async function open({ isMobile = false } = {}) {
  page.isMobile = isMobile;
  render(
    <MemoryRouter>
      <ToastProvider>
        <DeviceControl wsUrl="ws://test" />
      </ToastProvider>
    </MemoryRouter>,
  );
  await act(() => new Promise((resolve) => setTimeout(resolve, 0)));
  act(() => consumer.emitConnected("CommandChannel"));
  fireEvent.click(screen.getByRole("button", { name: "Start Screen Stream" }));
  await act(() => new Promise((resolve) => setTimeout(resolve, 0)));
  return confirm();
}

describe("held input on the device page", () => {
  beforeEach(async () => {
    vi.stubGlobal("localStorage", { getItem: () => null, setItem: () => {}, removeItem: () => {} });
    window.history.replaceState({}, "", "/?device_id=d-1");
    installRtcGlobals();
    await i18n.changeLanguage("en");
    order = [];
    consumer = makeMockConsumer();
    page.consumer = consumer;
  });

  afterEach(() => {
    restoreRtcGlobals();
    vi.unstubAllGlobals();
    window.history.replaceState({}, "", "/");
  });

  it("is released once over the WebSocket when the peer is lost, and the channel returns by itself", async () => {
    const lost = await open();
    fireEvent.keyDown(layer(), SHIFT);
    fireEvent.pointerDown(layer(), pointer);
    expect(direct()).toEqual(["keyDown 16", "down 0"]);
    lost.close.mockImplementation(() => order.push(`closed after ${relayed().length} releases`));

    act(() => lost.emitConnectionState("disconnected"));
    expect(relayed()).toEqual(["keyUp 16", "up 0"]);
    expect(order).toEqual(["closed after 2 releases"]);

    await act(() => new Promise((resolve) => setTimeout(resolve, 1050)));
    const release = relayedAll().filter(isHeldInput).at(-1)!;
    act(() => consumer.emitReceived("CommandChannel", { id: release.id, status: "success" }));
    const next = confirm();
    expect(next).not.toBe(lost);
    fireEvent.keyDown(layer(), C);
    expect(direct(next)).toEqual(["keyDown 67"]);
    expect(relayed()).toHaveLength(2);
  });

  it("over the WebSocket is released too when the peer is lost, so that the channel can return", async () => {
    const lost = await open();
    act(() => lost.channels.input.emitClose());
    fireEvent.keyDown(layer(), SHIFT);
    act(() => lost.emitConnectionState("failed"));
    expect(relayed()).toEqual(["keyDown 16", "keyUp 16"]);
  });

  it("is released once when the window loses the focus, and later input takes the channel", async () => {
    await open();
    act(() => (layer() as HTMLElement).focus());
    fireEvent.keyDown(layer(), CTRL);
    fireEvent.pointerDown(layer(), pointer);

    // Browsers take the focus from the element first.
    fireEvent.blur(layer());
    fireEvent.blur(window);
    expect(direct()).toEqual(["keyDown 17", "down 0", "keyUp 17", "up 0"]);

    fireEvent.keyDown(layer(), C);
    expect(direct().at(-1)).toBe("keyDown 67");
    expect(relayed()).toEqual([]);
  });

  it("is not released again when its own release comes later", async () => {
    await open();
    fireEvent.keyDown(layer(), SHIFT);
    fireEvent.pointerDown(layer(), pointer);
    fireEvent.blur(window);
    fireEvent.pointerUp(layer(), { ...pointer, buttons: 0 });
    fireEvent.keyUp(layer(), SHIFT);
    expect(direct()).toEqual(["keyDown 16", "down 0", "keyUp 16", "up 0"]);

    fireEvent.pointerDown(layer(), pointer);
    fireEvent.pointerUp(layer(), { ...pointer, buttons: 0 });
    expect(direct().slice(4)).toEqual(["down 0", "up 0"]);
  });

  it("and new input go on over the channel when the page loses the backend", async () => {
    await open();
    fireEvent.keyDown(layer(), SHIFT);
    act(() => consumer.emitDisconnected("CommandChannel", true));
    expect(direct()).toEqual(["keyDown 16"]);

    fireEvent.keyDown(layer(), C);
    fireEvent.keyUp(layer(), C);
    fireEvent.keyUp(layer(), SHIFT);
    expect(direct().slice(1)).toEqual(["keyDown 67", "keyUp 67", "keyUp 16"]);

    // Everything else needs the backend.
    fireEvent.click(screen.getByRole("button", { name: "Manual" }));
    fireEvent.click(screen.getByRole("button", { name: "Mouse" }));
    expect(screen.getByRole("button", { name: "Scroll Up" })).toHaveProperty("disabled", true);
  });

  it("over the WebSocket is released when that connection returns", async () => {
    const peer = await open();
    act(() => peer.channels.input.emitClose());
    fireEvent.pointerDown(layer(), pointer);
    const { sub } = consumer.records.find((r) => r.channel === "CommandChannel")!;
    sub.send.mockReturnValue(false);
    act(() => consumer.emitDisconnected("CommandChannel", true));
    sub.send.mockClear().mockReturnValue(true);

    act(() => consumer.emitConnected("CommandChannel", true));
    expect(relayed()).toEqual(["up 0"]);
    fireEvent.pointerUp(layer(), { ...pointer, buttons: 0 });
    expect(relayed()).toEqual(["up 0"]);
  });

  it("is released on a phone when a second finger ends the drag", async () => {
    await open({ isMobile: true });
    const touch = (id: number, x: number) => ({ pointerId: id, pointerType: "touch", button: 0, buttons: 1, clientX: x, clientY: 50 });
    fireEvent.pointerDown(layer(), touch(1, 50));
    await act(() => new Promise((resolve) => setTimeout(resolve, 700)));
    expect(direct()).toEqual(["down 0"]);
    fireEvent.pointerDown(layer(), touch(2, 90));
    expect(direct()).toEqual(["down 0", "up 0"]);
    fireEvent.pointerUp(layer(), touch(1, 50));
    fireEvent.pointerUp(layer(), touch(2, 90));
    expect(direct()).toEqual(["down 0", "up 0"]);
  });

  it("stops when the page has lost both ways to the device", async () => {
    const peer = await open();
    act(() => consumer.emitDisconnected("CommandChannel", true));
    act(() => peer.channels.input.emitClose());
    fireEvent.keyDown(layer(), C);
    expect([...direct(peer), ...relayed()]).toEqual([]);
  });

  it("keeps a button but releases a key when another control takes the focus", async () => {
    await open();
    act(() => (layer() as HTMLElement).focus());
    fireEvent.keyDown(layer(), SHIFT);
    fireEvent.pointerDown(layer(), pointer);

    act(() => screen.getByRole("button", { name: "Manual" }).focus());

    expect(direct()).toEqual(["keyDown 16", "down 0", "keyUp 16"]);
  });

  it("is released once when the browser cancels a drag", async () => {
    await open();
    fireEvent.pointerDown(layer(), pointer);
    fireEvent.pointerCancel(layer(), pointer);
    fireEvent.pointerCancel(layer(), pointer);
    expect(direct()).toEqual(["down 0", "up 0"]);
  });

  it("loses its ordinary keys with Cmd, whose release hides theirs, and keeps other modifiers", async () => {
    await open();
    for (const key of [SHIFT, CMD, C]) fireEvent.keyDown(layer(), key);
    fireEvent.keyUp(layer(), CMD);
    expect(direct()).toEqual(["keyDown 16", "keyDown 91", "keyDown 67", "keyUp 67", "keyUp 91"]);
  });

  it("is shown as released on the phone's modifier strip", async () => {
    const peer = await open({ isMobile: true });
    act(() => document.querySelector<HTMLInputElement>('input[aria-hidden="true"]')!.focus());
    const ctrl = () => screen.getByRole("button", { name: "Ctrl" });
    fireEvent.click(ctrl());
    expect(ctrl().getAttribute("aria-pressed")).toBe("true");

    act(() => peer.emitConnectionState("disconnected"));

    expect(relayed()).toEqual(["keyUp 17"]);
    expect(ctrl().getAttribute("aria-pressed")).toBe("false");
  });
});
