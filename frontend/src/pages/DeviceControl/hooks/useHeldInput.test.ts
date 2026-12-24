import { renderHook } from "@testing-library/react";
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
    (screenUnavailable: boolean) => useHeldInput({ send, screenUnavailable }),
    { initialProps: false },
  );
  /** Loses the picture and returns what that sent. */
  const lose = () => {
    send.mockClear();
    rerender(true);
    return send.mock.calls.map(([action]) => action);
  };
  return { send: (action: CommandAction) => result.current(action), lose, rerender };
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
});
