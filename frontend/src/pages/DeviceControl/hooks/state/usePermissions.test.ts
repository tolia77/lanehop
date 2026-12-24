import { renderHook, act } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { DeviceShare } from "src/types";

const mineForDevice = vi.hoisted(() => vi.fn());
vi.mock("src/services/backend/deviceSharesService", () => ({ deviceSharesService: { mineForDevice } }));

import { usePermissions } from "./usePermissions";

const HOUR = 3_600_000;
const share = (updatedHoursAgo: number, expiresInHours: number | null, bits: object) =>
  ({
    updated_at: new Date(Date.now() - updatedHoursAgo * HOUR).toISOString(),
    expires_at: expiresInHours === null ? null : new Date(Date.now() + expiresInHours * HOUR).toISOString(),
    permissions_group: bits,
  }) as DeviceShare;

const permissionsWith = async (items: DeviceShare[]) => {
  mineForDevice.mockResolvedValue({ items });
  const { result } = renderHook(() => usePermissions());
  await act(() => result.current.fetchPermissions("d-1", false));
  return result.current.permissions!;
};

describe("usePermissions with several shares of one device", () => {
  beforeEach(() => mineForDevice.mockReset());

  it("uses the one that was saved last and has not expired", async () => {
    const permissions = await permissionsWith([
      share(1, -1, { access_terminal: true }),
      share(3, null, { access_keyboard: true }),
      share(2, 5, { access_mouse: true }),
    ]);

    expect(permissions).toMatchObject({ access_mouse: true, access_keyboard: false, access_terminal: false });
  });

  it("allows nothing when all have expired", async () => {
    const permissions = await permissionsWith([share(1, -1, { see_screen: true, access_mouse: true })]);

    expect(Object.values(permissions).some(Boolean)).toBe(false);
  });
});
