import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import ManualKeyboardControls from "./ManualKeyboardControls";

afterEach(() => {
  cleanup();
});

describe("ManualKeyboardControls", () => {
  it("sends the whole text as one command", () => {
    const addAction = vi.fn();
    render(<ManualKeyboardControls disabled={false} addAction={addAction} />);

    fireEvent.change(screen.getByPlaceholderText("Hello World"), { target: { value: "Привіт" } });
    fireEvent.click(screen.getByRole("button", { name: "manual.keyboard.typeText" }));

    expect(addAction).toHaveBeenCalledExactlyOnceWith(
      expect.objectContaining({ type: "keyboard.typeText", payload: { Text: "Привіт" } }),
    );
  });
});
