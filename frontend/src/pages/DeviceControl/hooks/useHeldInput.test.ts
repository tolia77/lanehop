import { act, renderHook } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import type { CommandAction } from "src/pages/DeviceControl/types";
import { useHeldInput } from "./useHeldInput";

const key = (type: "keyDown" | "keyUp", Key: number) => ({
  type: `keyboard.${type}`,
  payload: { Key },
});
const button = (type: "down" | "up", Button: number) => ({
  type: `mouse.${type}`,
  payload: { Button },
});

const setup = (permitted = true) => {
  const send = vi.fn<(action: CommandAction) => boolean>(() => permitted);
  const { result, rerender } = renderHook(
    (pictureLost: boolean) => useHeldInput({ send, pictureLost }),
    { initialProps: false },
  );
  /** Loses the picture and returns what that sent. */
  const lose = () => {
    send.mockClear();
    rerender(true);
    return send.mock.calls.map(([action]) => action);
  };
  /** Runs something and returns what that sent. */
  const sentBy = (run: () => void) => {
    send.mockClear();
    act(run);
    return send.mock.calls.map(([action]) => action);
  };
  return {
    send: (action: CommandAction) => result.current.send(action),
    held: result,
    lose,
    sentBy,
    rerender,
  };
};

describe("useHeldInput", () => {
  it("releases every held key and button once", () => {
    const { send, lose, rerender } = setup();
    for (const action of [
      key("keyDown", 16),
      key("keyDown", 65),
      key("keyDown", 65),
      button("down", 0),
      button("down", 1),
    ])
      send(action);

    expect(lose()).toEqual([key("keyUp", 16), key("keyUp", 65), button("up", 0), button("up", 1)]);

    rerender(false);
    expect(lose()).toEqual([]);
  });

  it("releases nothing that was already let go", () => {
    const { send, lose } = setup();
    send(key("keyDown", 65));
    send(key("keyUp", 65));
    send(button("down", 0));
    send(button("up", 0));

    expect(lose()).toEqual([]);
  });

  it("releases nothing that was never sent", () => {
    const { send, lose } = setup(false);
    send(key("keyDown", 65));

    expect(lose()).toEqual([]);
  });

  it("leaves what is pressed without a picture until the next loss", () => {
    const { send, lose, rerender } = setup();
    rerender(true);
    send(key("keyDown", 65));

    expect(lose()).toEqual([]);
    rerender(false);
    expect(lose()).toEqual([key("keyUp", 65)]);
  });

  it.each<[string, () => void]>([
    ["the window loses the focus", () => void window.dispatchEvent(new Event("blur"))],
    [
      "the page is hidden",
      () => {
        const state = vi.spyOn(document, "visibilityState", "get").mockReturnValue("hidden");
        document.dispatchEvent(new Event("visibilitychange"));
        state.mockRestore();
      },
    ],
  ])("releases everything once when %s", (_name, leave) => {
    const { send, sentBy, held } = setup();
    send(key("keyDown", 17));
    send(button("down", 0));

    expect(sentBy(leave)).toEqual([key("keyUp", 17), button("up", 0)]);
    expect(held.current.releases).toBe(1);
    expect(sentBy(leave)).toEqual([]);
    expect(held.current.releases).toBe(1);
  });

  it("releases only what is asked for", () => {
    const { send, sentBy, held } = setup();
    const all = [key("keyDown", 91), key("keyDown", 16), key("keyDown", 67), button("down", 0)];
    all.forEach(send);

    expect(sentBy(() => held.current.release("ordinaryKeys"))).toEqual([key("keyUp", 67)]);
    expect(held.current.releases).toBe(0);
    expect(sentBy(() => held.current.release("buttons"))).toEqual([button("up", 0)]);
    expect(sentBy(() => held.current.release("keys"))).toEqual([key("keyUp", 91), key("keyUp", 16)]);
    expect(sentBy(() => held.current.release("all"))).toEqual([]);
  });

  it("sends nothing for what was released on another way", () => {
    const { send, sentBy, held, lose } = setup();
    send(key("keyDown", 17));
    send(button("down", 0));

    expect(sentBy(() => held.current.forget([key("keyUp", 17), button("up", 0)]))).toEqual([]);
    expect(held.current.releases).toBe(1);
    expect(lose()).toEqual([]);
  });
});
