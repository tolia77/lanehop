import { renderHook, act } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { makeMockConsumer, type MockConsumer } from "./__tests__/mockConsumer";
import type { CableConsumerLike } from "./useCableConsumer";
import type { SignInRenewal } from "src/services/backend/config";

// Token helpers are module singletons; mock them so the hook is deterministic.
const getAccessToken = vi.fn<() => string | null>(() => "tok-current");
const renewSignIn = vi.fn<() => Promise<SignInRenewal>>();
const goToLogin = vi.fn();
vi.mock("src/utils/auth", () => ({
  getAccessToken: () => getAccessToken(),
  goToLogin: () => goToLogin(),
}));
vi.mock("src/services/backend/config", () => ({
  renewSignIn: () => renewSignIn(),
}));

import { useCableConsumer } from "./useCableConsumer";

describe("useCableConsumer", () => {
  let mock: MockConsumer;
  let urlFn: () => string;
  const createConsumerFn = vi.fn((fn: () => string): CableConsumerLike => {
    urlFn = fn;
    return mock as unknown as CableConsumerLike;
  });

  beforeEach(() => {
    mock = makeMockConsumer();
    getAccessToken.mockReturnValue("tok-current");
    renewSignIn.mockReset().mockResolvedValue("renewed");
    goToLogin.mockClear();
    createConsumerFn.mockClear();
  });
  afterEach(() => vi.restoreAllMocks());

  it("does not create a consumer until deviceId is known", () => {
    renderHook(({ id }) => useCableConsumer("ws://x/cable", id, createConsumerFn), {
      initialProps: { id: null as string | null },
    });
    expect(createConsumerFn).not.toHaveBeenCalled();
  });

  it("builds a url function carrying the current token and device id", () => {
    renderHook(() => useCableConsumer("ws://x/cable", "dev-1", createConsumerFn));
    expect(createConsumerFn).toHaveBeenCalledOnce();
    expect(urlFn()).toBe("ws://x/cable?access_token=tok-current&device_id=dev-1");
    getAccessToken.mockReturnValue("tok-next");
    expect(urlFn()).toBe("ws://x/cable?access_token=tok-next&device_id=dev-1");
  });

  it("refreshes the token and reopens on a terminal disconnect (willAttemptReconnect=false)", async () => {
    renderHook(() => useCableConsumer("ws://x/cable", "dev-1", createConsumerFn));
    await act(async () => {
      mock.emitConnectionClose(false);
      await Promise.resolve();
    });
    expect(renewSignIn).toHaveBeenCalledOnce();
    expect(mock.connect).toHaveBeenCalledOnce();
  });

  it("does NOT refresh on a transient disconnect (willAttemptReconnect=true)", async () => {
    renderHook(() => useCableConsumer("ws://x/cable", "dev-1", createConsumerFn));
    await act(async () => {
      mock.emitConnectionClose(true);
      await Promise.resolve();
    });
    expect(renewSignIn).not.toHaveBeenCalled();
    expect(mock.connect).not.toHaveBeenCalled();
  });

  it("disconnects the consumer on unmount", () => {
    const { unmount } = renderHook(() =>
      useCableConsumer("ws://x/cable", "dev-1", createConsumerFn),
    );
    unmount();
    expect(mock.disconnect).toHaveBeenCalledOnce();
  });

  it("does NOT refresh on the close that follows an intentional unmount disconnect", async () => {
    const { unmount } = renderHook(() =>
      useCableConsumer("ws://x/cable", "dev-1", createConsumerFn),
    );
    unmount();
    // The browser fires the WebSocket close asynchronously, after cleanup ran
    // disconnect() (which stops the monitor). The wrapper must treat this as an
    // intentional teardown and NOT refresh/reopen a zombie connection.
    await act(async () => {
      mock.emitConnectionClose(false);
      await Promise.resolve();
    });
    expect(renewSignIn).not.toHaveBeenCalled();
    expect(mock.connect).not.toHaveBeenCalled();
  });

  describe("when the backend keeps rejecting the connection", () => {
    beforeEach(() => vi.useFakeTimers());
    afterEach(() => vi.useRealTimers());

    const rejectConnection = () =>
      act(async () => {
        mock.emitConnectionClose(false);
        await vi.advanceTimersByTimeAsync(0);
      });
    const pass = (seconds: number) =>
      act(async () => {
        await vi.advanceTimersByTimeAsync(seconds * 1000);
      });
    const start = () =>
      renderHook(() =>
        useCableConsumer("ws://x/cable", "dev-1", createConsumerFn),
      );

    it("pauses longer and longer when a renewed sign-in is rejected too", async () => {
      start();
      await rejectConnection();
      expect(mock.connect).toHaveBeenCalledTimes(1); // the usual renewal: at once

      await rejectConnection();
      expect(renewSignIn).toHaveBeenCalledTimes(1);
      await pass(4.9);
      expect(mock.connect).toHaveBeenCalledTimes(1);
      await pass(0.1);
      expect(mock.connect).toHaveBeenCalledTimes(2);

      await rejectConnection();
      await pass(9.9);
      expect(mock.connect).toHaveBeenCalledTimes(2);
      await pass(0.1);
      expect(mock.connect).toHaveBeenCalledTimes(3);
      expect(goToLogin).not.toHaveBeenCalled();
    });

    it("never pauses longer than a minute", async () => {
      start();
      for (let i = 0; i < 10; i++) {
        await rejectConnection();
        await pass(60);
      }
      expect(mock.connect).toHaveBeenCalledTimes(10);
    });

    it("renews at once again after a connection that worked", async () => {
      start();
      await rejectConnection();
      act(() => mock.emitConnectionMessage({ type: "welcome" }));
      await rejectConnection();
      expect(mock.connect).toHaveBeenCalledTimes(2);
    });

    it("goes to the sign-in page when the renewal is refused twice", async () => {
      renewSignIn.mockResolvedValue("refused");
      start();
      await rejectConnection();
      // Another tab may have renewed the shared sign-in a moment ago.
      expect(goToLogin).not.toHaveBeenCalled();
      await pass(5);
      expect(goToLogin).toHaveBeenCalledOnce();

      await pass(300);
      expect(renewSignIn).toHaveBeenCalledTimes(2);
      expect(mock.connect).not.toHaveBeenCalled();
    });

    it("goes on when another tab renewed the sign-in meanwhile", async () => {
      renewSignIn.mockResolvedValueOnce("refused");
      start();
      await rejectConnection();
      await pass(5);
      expect(mock.connect).toHaveBeenCalledOnce();
      expect(goToLogin).not.toHaveBeenCalled();
    });

    it("keeps trying while the backend is out of reach", async () => {
      renewSignIn.mockResolvedValue("unreachable");
      start();
      await rejectConnection();
      await pass(5 + 10 + 20);
      expect(renewSignIn).toHaveBeenCalledTimes(4);
      expect(mock.connect).not.toHaveBeenCalled();
      expect(goToLogin).not.toHaveBeenCalled();

      renewSignIn.mockResolvedValue("renewed");
      await pass(40);
      expect(mock.connect).toHaveBeenCalledOnce();
    });

    it("stops trying after the page is left", async () => {
      renewSignIn.mockResolvedValue("unreachable");
      const { unmount } = start();
      await rejectConnection();
      unmount();
      await pass(300);
      expect(renewSignIn).toHaveBeenCalledTimes(1);
    });
  });
});
