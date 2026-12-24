/** The remote screen changes its size while the viewer's pointer rests. */
import { createRef, type ComponentProps } from "react";
import { act, fireEvent, render, screen } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import "src/i18n";
import type { PermissionsSubset } from "src/types";
import MainContent from "./MainContent";

const addAction = vi.fn();
const PERMISSIONS = { access_mouse: true, access_keyboard: true } as PermissionsSubset;
const FRAME = new DOMRect(0, 0, 960, 540);

type Props = Partial<ComponentProps<typeof MainContent>>;

const videoRef = createRef<HTMLVideoElement | null>();
const element = (props: Props) => (
  <MainContent
    {...({
      disabled: false,
      inputDisabled: false,
      addAction,
      activeMode: "interactive",
      permissions: PERMISSIONS,
      videoRef,
      connectionState: "connected",
      hasReceivedFrame: true,
      ...props,
    } as ComponentProps<typeof MainContent>)}
  />
);

const video = () => document.querySelector("video")!;
const layer = () => document.querySelector(".overlay")!;
const nextFrame = () =>
  act(() => new Promise((resolve) => requestAnimationFrame(() => resolve(undefined))));

const setSize = (width: number, height: number) => {
  Object.defineProperty(video(), "videoWidth", { configurable: true, value: width });
  Object.defineProperty(video(), "videoHeight", { configurable: true, value: height });
};
const resizeVideo = (width: number, height: number) => {
  setSize(width, height);
  fireEvent(video(), new Event("resize"));
};
/** The video's frame is a new element after some states. */
const mockFrame = () =>
  vi.spyOn(video().parentElement!, "getBoundingClientRect").mockReturnValue(FRAME);
/** States in which nothing may be sent. */
const BLOCKED: [string, Props][] = [
  ["disabled", { inputDisabled: true }],
  ["mouse not permitted", { permissions: { ...PERMISSIONS, access_mouse: false } }],
  ["reconnecting", { connectionState: "reconnecting" }],
  [
    "input unavailable",
    { displayStatus: { screen: { state: "available" }, input: { state: "unavailable" } } } as Props,
  ],
  [
    "screen unavailable",
    { displayStatus: { screen: { state: "unavailable" }, input: { state: "available" } } } as Props,
  ],
];
const show = (props: Props = {}) => {
  const view = render(element(props));
  mockFrame();
  setSize(1920, 1080);
  return view;
};
/** Input is allowed again. A new video element gets its size with its first picture. */
const allow = (view: ReturnType<typeof render>, props: Props = {}) => {
  view.rerender(element(props));
  mockFrame();
  if (!video().videoWidth) resizeVideo(1280, 720);
  view.rerender(element(props)); // must not send it a second time
};
const moves = () =>
  addAction.mock.calls
    .map(([action]) => action)
    .filter((action) => action.type === "mouse.move")
    .map((action) => [action.payload.X, action.payload.Y]);

beforeEach(() => addAction.mockClear());

describe("mouse", () => {
  const rest = async (clientX: number, clientY: number) => {
    fireEvent.pointerMove(layer(), { clientX, clientY });
    await nextFrame();
    addAction.mockClear();
  };

  it("sends the resting pointer's place in the new picture", async () => {
    show();
    await rest(240, 270);

    resizeVideo(1280, 720);
    expect(moves()).toEqual([[320, 360]]);
  });

  it("follows the picture when it becomes portrait", async () => {
    show();
    await rest(480, 270);

    resizeVideo(606, 1080);
    expect(moves()).toEqual([[303, 540]]);
  });

  it("replaces a move that was still waiting to be sent", async () => {
    show();
    fireEvent.pointerMove(layer(), { clientX: 240, clientY: 270 });

    resizeVideo(1280, 720);
    await nextFrame();
    expect(moves()).toEqual([[320, 360]]);
  });

  it("sends nothing before the pointer was over the picture or after it left", async () => {
    show();
    resizeVideo(1280, 720);
    await rest(240, 270);
    fireEvent.pointerLeave(layer());

    resizeVideo(1920, 1080);
    expect(moves()).toEqual([]);
  });

  it.each(BLOCKED)("sends the place once input is allowed again: %s", async (_name, props) => {
    const view = show();
    await rest(240, 270);
    view.rerender(element(props));
    mockFrame();

    resizeVideo(1280, 720);
    await nextFrame();
    expect(moves()).toEqual([]);

    allow(view);
    expect(moves()).toEqual([[320, 360]]);
  });

  it.each(BLOCKED)("uses the place the pointer moved to meanwhile: %s", async (_name, props) => {
    const view = show();
    await rest(240, 270);
    view.rerender(element(props));
    mockFrame();

    // Whatever lies over the picture now, or the picture itself.
    fireEvent.pointerMove(layer() ?? video().parentElement!, { clientX: 480, clientY: 135 });
    await nextFrame();
    expect(moves()).toEqual([]);

    resizeVideo(1280, 720);
    allow(view);
    expect(moves()).toEqual([[640, 180]]);
  });

  it("forgets the pointer that left while input was not allowed", async () => {
    const view = show();
    await rest(240, 270);
    view.rerender(element({ inputDisabled: true }));
    resizeVideo(1280, 720);
    fireEvent.pointerLeave(layer().parentElement!.parentElement!.parentElement!);

    view.rerender(element({}));
    expect(moves()).toEqual([]);
  });

  it("returns the pointer to its visible place after waking the screen", async () => {
    const noPicture = {
      displayStatus: {
        screen: { state: "unavailable", reason: "no_picture" },
        input: { state: "available" },
      },
    } as Props;
    const view = show();
    await rest(240, 270);
    view.rerender(element(noPicture));
    const wake = screen.getByRole("button", { name: "Wake screen" });
    fireEvent.pointerMove(wake, { clientX: 480, clientY: 270 });
    fireEvent.click(wake);
    addAction.mockClear();

    view.rerender(element({}));
    view.rerender(element({}));
    expect(moves()).toEqual([[960, 540]]);
  });

  it("gives the 1:1 frame the new shape", () => {
    show({ scalingMode: "1:1" });
    resizeVideo(1080, 1920);
    expect(video().parentElement!.style.aspectRatio.replace(/\s/g, "")).toBe("1080/1920");
  });
});

describe("touch cursor", () => {
  const dot = () => document.querySelector<HTMLElement>('[aria-hidden="true"].rounded-full')!;
  /** Drags the cursor from the center of the picture by the given distance. */
  const drag = async (dx: number) => {
    const touch = { pointerId: 1, button: 0, buttons: 1, clientX: 100, clientY: 100 };
    fireEvent.pointerDown(layer(), touch);
    fireEvent.pointerMove(layer(), { ...touch, clientX: 100 + dx });
    fireEvent.pointerUp(layer(), { ...touch, clientX: 100 + dx, buttons: 0 });
    await nextFrame();
  };

  it("stays on the same visible point and is sent before the next tap", async () => {
    show({ isMobile: true });
    await drag(-240);
    expect(moves()).toEqual([[480, 540]]);
    const place = dot().style.transform;
    addAction.mockClear();

    resizeVideo(1280, 720);

    expect(moves()).toEqual([[320, 360]]);
    expect(dot().style.transform).toBe(place);
  });

  it.each(BLOCKED)("is sent once input is allowed again: %s", async (_name, props) => {
    const view = show({ isMobile: true });
    await drag(-240);
    addAction.mockClear();
    view.rerender(element({ isMobile: true, ...props }));
    mockFrame();

    resizeVideo(1280, 720);
    await nextFrame();
    expect(moves()).toEqual([]);

    allow(view, { isMobile: true });
    expect(moves()).toEqual([[320, 360]]);
  });

  it("is not sent before the first touch", () => {
    show({ isMobile: true });
    resizeVideo(1280, 720);
    expect(moves()).toEqual([]);
  });
});

describe("the first click after a start or a loss", () => {
  const NO_PICTURE = {
    displayStatus: {
      screen: { state: "unavailable", reason: "no_picture" },
      input: { state: "available" },
    },
  } as Props;
  const at = { pointerId: 1, button: 0, clientX: 240, clientY: 270 };
  const sent = () =>
    addAction.mock.calls.map(([{ type, payload }]) =>
      type === "mouse.move" ? `move ${payload.X},${payload.Y}` : type.replace("mouse.", ""),
    );
  const press = () => {
    fireEvent.pointerDown(layer(), { ...at, buttons: 1 });
    fireEvent.pointerUp(layer(), at);
  };
  const lose = (view: ReturnType<typeof render>, props: Props = {}) => {
    view.rerender(element({ ...props, ...NO_PICTURE }));
    addAction.mockClear();
  };
  /** The same picture is back without the viewer having asked for it. */
  const giveBack = async (view: ReturnType<typeof render>, props: Props = {}) => {
    view.rerender(element(props));
    await nextFrame();
    expect(sent()).toEqual([]);
  };

  it("carries the mouse's position once, and again after a loss", async () => {
    const view = show();
    press();
    expect(sent()).toEqual(["move 480,540", "down", "up"]);
    addAction.mockClear();
    press();
    expect(sent()).toEqual(["down", "up"]);

    lose(view);
    await giveBack(view);
    press();
    press();
    expect(sent()).toEqual(["move 480,540", "down", "up", "down", "up"]);
  });

  it("carries the new position when the next press is elsewhere without a move, as a touch is", () => {
    show();
    press();
    addAction.mockClear();

    const elsewhere = { ...at, clientX: 480, clientY: 135 };
    fireEvent.pointerDown(layer(), { ...elsewhere, buttons: 1 });
    fireEvent.pointerUp(layer(), elsewhere);
    expect(sent()).toEqual(["move 960,270", "down", "up"]);
  });

  it("carries the position with the wheel too", async () => {
    const view = show();
    press();
    lose(view);
    await giveBack(view);

    const wheel = { clientX: 240, clientY: 270, deltaY: 200 };
    fireEvent.wheel(layer(), wheel);
    fireEvent.wheel(layer(), wheel);
    expect(sent()).toEqual(["move 480,540", "scroll", "scroll"]);
  });

  it("carries the position after the connection was restored", () => {
    const view = show();
    press();
    view.rerender(element({ connectionState: "reconnecting" }));
    view.rerender(element({}));
    mockFrame();
    setSize(1920, 1080);
    addAction.mockClear();

    press();
    expect(sent()).toEqual(["move 480,540", "down", "up"]);
  });

  it("adds no move when waking already returned the pointer", async () => {
    const view = show();
    fireEvent.pointerMove(layer(), at);
    await nextFrame();
    lose(view);
    fireEvent.click(screen.getByRole("button", { name: "Wake screen" }));
    addAction.mockClear();

    view.rerender(element({}));
    press();
    expect(sent()).toEqual(["move 480,540", "down", "up"]);
  });

  describe("by touch", () => {
    const mobile = { isMobile: true };
    const dot = () => document.querySelector<HTMLElement>('[aria-hidden="true"].rounded-full')!;
    const expectDotInTheMiddle = () => {
      expect(dot().style.opacity).toBe("1");
      expect(dot().style.transform).toBe("translate(480px, 270px) translate(-50%, -50%)");
    };

    it("moves the pointer to the dot before a tap without a drag, once", () => {
      show(mobile);
      press();
      expectDotInTheMiddle();
      expect(sent()).toEqual(["move 960,540", "down", "up"]);
      press();
      expect(sent().slice(3)).toEqual(["down", "up"]);
    });

    it("shows the dot where the tap clicks after the picture returned", async () => {
      const view = show(mobile);
      press();
      lose(view, mobile);
      await giveBack(view, mobile);

      press();
      expectDotInTheMiddle();
      expect(sent()).toEqual(["move 960,540", "down", "up"]);
    });

    it("moves the pointer back from where waking put it", () => {
      const view = show({ ...mobile, ...NO_PICTURE });
      fireEvent.click(screen.getByRole("button", { name: "Wake screen" }));
      addAction.mockClear();
      view.rerender(element(mobile));

      press();
      expectDotInTheMiddle();
      expect(sent()).toEqual(["move 960,540", "down", "up"]);
    });
  });
});

describe("a click right after a move", () => {
  const types = () => addAction.mock.calls.map(([action]) => action.type);
  const at = { pointerId: 1, button: 0, clientX: 240, clientY: 270 };

  it("sends the waiting move before the button and the wheel, once", async () => {
    show();
    fireEvent.pointerMove(layer(), at);
    fireEvent.pointerDown(layer(), { ...at, buttons: 1 });
    expect(types()).toEqual(["mouse.move", "mouse.down"]);
    expect(moves()).toEqual([[480, 540]]);

    fireEvent.pointerMove(layer(), { ...at, clientX: 480, buttons: 1 });
    fireEvent.pointerUp(layer(), { ...at, clientX: 480 });
    expect(types().slice(2)).toEqual(["mouse.move", "mouse.up"]);

    fireEvent.pointerMove(layer(), at);
    fireEvent.wheel(layer(), { clientX: 240, clientY: 270, deltaY: 200 });
    await nextFrame();
    expect(types().slice(4)).toEqual(["mouse.move", "mouse.scroll"]);
  });

  it("does the same when a held touch drag is let go", () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      show({ isMobile: true });
      fireEvent.pointerDown(layer(), { ...at, buttons: 1 });
      act(() => vi.advanceTimersByTime(2000));
      fireEvent.pointerMove(layer(), { ...at, clientX: 340, buttons: 1 });
      fireEvent.pointerUp(layer(), { ...at, clientX: 340 });
      expect(types()).toEqual(["mouse.move", "mouse.down", "mouse.move", "mouse.up"]);
    } finally {
      vi.useRealTimers();
    }
  });
});
