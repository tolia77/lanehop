import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { isoToLocalInput, localInputToIso } from "src/utils/localDateTime";

describe("localDateTime", () => {
  beforeEach(() => {
    vi.stubEnv("TZ", "Europe/Kyiv");
  });
  afterEach(() => {
    vi.unstubAllEnvs();
  });

  it.each([
    ["winter", "2026-12-24T18:00", "2026-12-24T16:00:00.000Z"],
    ["summer", "2026-07-01T00:30", "2026-06-30T21:30:00.000Z"],
  ])("converts both ways in %s", (_name, input, iso) => {
    expect(localInputToIso(input)).toBe(iso);
    expect(isoToLocalInput(iso)).toBe(input);
  });

  it("keeps an empty value empty", () => {
    expect(localInputToIso("")).toBeNull();
    expect(isoToLocalInput(null)).toBe("");
  });
});
