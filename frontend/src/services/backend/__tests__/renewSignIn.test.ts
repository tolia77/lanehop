import axios, { AxiosError } from "axios";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getRefreshToken = vi.fn<() => string | null>();
const saveTokens = vi.fn();
vi.mock("src/utils/auth", () => ({
  getAccessToken: () => null,
  getRefreshToken: () => getRefreshToken(),
  saveTokens: (...args: unknown[]) => saveTokens(...args),
}));

import { refreshAccessTokenOnce, renewSignIn } from "../config";

const failure = (status?: number) => {
  const error = new AxiosError("failed");
  if (status) error.response = { status } as AxiosError["response"];
  return error;
};

describe("renewSignIn", () => {
  beforeEach(() => getRefreshToken.mockReturnValue("refresh-1"));
  afterEach(() => {
    vi.restoreAllMocks();
    saveTokens.mockClear();
  });

  it("saves the new tokens", async () => {
    vi.spyOn(axios, "post").mockResolvedValue({
      data: { data: { access_token: "a2", refresh_token: "r2" } },
    });
    expect(await renewSignIn()).toBe("renewed");
    expect(saveTokens).toHaveBeenCalledWith("a2", "r2");
  });

  it("is refused by a 401, and without a refresh token", async () => {
    const post = vi.spyOn(axios, "post").mockRejectedValue(failure(401));
    expect(await renewSignIn()).toBe("refused");
    getRefreshToken.mockReturnValue(null);
    expect(await renewSignIn()).toBe("refused");
    expect(post).toHaveBeenCalledOnce();
  });

  it.each([undefined, 500, 503, 429])(
    "does not take a failure (%s) for a refusal",
    async (status) => {
      vi.spyOn(axios, "post").mockRejectedValue(failure(status));
      expect(await renewSignIn()).toBe("unreachable");
    },
  );

  it("works after a sign-in that follows an attempt without one", async () => {
    getRefreshToken.mockReturnValue(null);
    expect(await refreshAccessTokenOnce()).toBeNull();
    getRefreshToken.mockReturnValue("refresh-1");
    vi.spyOn(axios, "post").mockResolvedValue({
      data: { data: { access_token: "a2", refresh_token: "r2" } },
    });
    expect(await refreshAccessTokenOnce()).toBe("a2");
  });

  it("shares one request with refreshAccessTokenOnce", async () => {
    const post = vi.spyOn(axios, "post").mockResolvedValue({
      data: { data: { access_token: "a2", refresh_token: "r2" } },
    });
    const [token, renewal] = await Promise.all([
      refreshAccessTokenOnce(),
      renewSignIn(),
    ]);
    expect(token).toBe("a2");
    expect(renewal).toBe("renewed");
    expect(post).toHaveBeenCalledOnce();
  });

  it("gives refreshAccessTokenOnce no token when it fails", async () => {
    vi.spyOn(axios, "post").mockRejectedValue(failure(401));
    expect(await refreshAccessTokenOnce()).toBeNull();
  });
});
