import { useEffect, useState } from "react";
import { createConsumer } from "@rails/actioncable";
import { getAccessToken, goToLogin } from "src/utils/auth";
import { renewSignIn } from "src/services/backend/config";

/**
 * Minimal structural view of the parts of an ActionCable consumer this app
 * touches. Lets the channel hooks and tests depend on a small interface rather
 * than the full library type.
 */
export interface CableConsumerLike {
  subscriptions: {
    create: (params: object, callbacks: object) => unknown;
  };
  connect: () => void;
  disconnect: () => void;
  connection: {
    monitor: { isRunning: () => boolean };
    events: Record<string, ((event?: unknown) => void) | undefined>;
  };
}

/** Pause before the second attempt; each further one doubles it, up to the maximum. */
const FIRST_PAUSE_MS = 5_000;
const MAX_PAUSE_MS = 60_000;

type CreateConsumerFn = (url: () => string) => CableConsumerLike;

export interface UseCableConsumerReturn {
  consumer: CableConsumerLike | null;
}

/**
 * Owns the single ActionCable consumer for a device session.
 *
 * Auth is connection-level: the backend Connection#connect reads access_token
 * and device_id from the URL query string. We pass a URL *function* so
 * ActionCable re-reads the freshest cached token on every (re)connect.
 *
 * Reactive token refresh (design decision): reconnect with the cached token and
 * only refresh when the backend rejects it. On reject_unauthorized_connection
 * the server sends {type:"disconnect", reason:"unauthorized", reconnect:false};
 * ActionCable then stops the monitor, so the connection-level close fires with
 * monitor.isRunning() === false. We detect that, refresh, and reopen. A
 * transient drop leaves the monitor running, so ActionCable auto-reconnects and
 * we do nothing.
 *
 * This is the ONE place that reaches into ActionCable internals (wrapping the
 * connection-level close handler), kept isolated here on purpose.
 *
 * `createConsumerFn` is a test-injection escape hatch. It MUST be a stable
 * reference (the default `createConsumer` is a module-level constant). Passing a
 * fresh function each render would re-run the effect, tearing down and rebuilding
 * the consumer — silently dropping every subscription — so callers other than
 * tests should not pass it.
 *
 * The backend also says "unauthorized" when the account has no access to the
 * device, and then a fresh token does not help. So only the first refresh after a
 * working connection happens at once; further attempts wait, longer each time.
 * Two refusals in a row mean that the sign-in has ended, and the page goes to the
 * login page. One is not enough: tabs share the sign-in, and when two refresh at
 * the same moment one of them is refused.
 */
export function useCableConsumer(
  wsUrl: string,
  deviceId: string | null,
  createConsumerFn: CreateConsumerFn = createConsumer as unknown as CreateConsumerFn,
): UseCableConsumerReturn {
  const [consumer, setConsumer] = useState<CableConsumerLike | null>(null);

  useEffect(() => {
    if (!deviceId) return;

    // Effect-scoped flag distinguishing an intentional teardown (unmount /
    // deviceId change / StrictMode remount) from a server-driven close. Both
    // stop the monitor, so `monitor.isRunning()` alone cannot tell them apart;
    // without this flag, unmounting an open session would spuriously refresh the
    // token and reopen a zombie socket React has already abandoned.
    let intentionalClose = false;
    // Attempts since the last connection that the backend accepted.
    let attempts = 0;
    let refusals = 0;
    let renewing = false;
    let pause: ReturnType<typeof setTimeout> | undefined;

    const renewAndReconnect = async () => {
      while (!intentionalClose) {
        if (attempts > 0) {
          const ms = Math.min(
            FIRST_PAUSE_MS * 2 ** (attempts - 1),
            MAX_PAUSE_MS,
          );
          await new Promise((resolve) => {
            pause = setTimeout(resolve, ms);
          });
        }
        attempts++;

        const renewal = await renewSignIn();
        if (intentionalClose) return;
        if (renewal === "renewed") {
          refusals = 0;
          c.connect(); // re-reads the url function (fresh token), restarts
          // the monitor, and resubscribes all channels on `welcome`.
          return;
        }
        refusals = renewal === "refused" ? refusals + 1 : 0;
        if (refusals === 2) {
          goToLogin();
          return;
        }
      }
    };

    const c = createConsumerFn(() => {
      const token = getAccessToken() ?? "";
      return `${wsUrl}?access_token=${encodeURIComponent(token)}&device_id=${encodeURIComponent(deviceId)}`;
    });

    // Shadow the prototype `events` object with an own-property copy so our
    // close wrapper does not mutate Connection.prototype (shared across
    // consumers). installEventHandlers() runs on the first open() — which
    // happens when the first child subscription is created — and reads
    // `this.events`, so this must be set before any subscription. It is: children
    // only receive the consumer on the re-render triggered by setConsumer below,
    // so no child can call subscriptions.create() (which triggers open()) until
    // after this effect has already installed the shadow.
    const { close: originalClose, message: originalMessage } =
      c.connection.events;
    c.connection.events = {
      ...c.connection.events,
      message(this: unknown, event?: unknown) {
        // The backend welcomes only a connection that it accepted.
        if (attempts > 0 && isWelcome(event)) attempts = 0;
        originalMessage?.call(this, event);
      },
      close(this: unknown, event?: unknown) {
        // Preserve ActionCable's own close handling (fires `disconnected` on
        // every subscription).
        originalClose?.call(this, event);
        // Intentional teardown also stops the monitor; never refresh/reopen for
        // it (would resurrect a socket the cleanup just abandoned).
        if (intentionalClose) return;
        // willAttemptReconnect === monitor.isRunning(). False => terminal
        // (auth) => refresh + reopen.
        if (!c.connection.monitor.isRunning() && !renewing) {
          renewing = true;
          void (async () => {
            try {
              await renewAndReconnect();
            } finally {
              renewing = false;
            }
          })();
        }
      },
    };

    setConsumer(c);
    return () => {
      intentionalClose = true;
      clearTimeout(pause);
      c.disconnect();
      setConsumer(null);
    };
  }, [wsUrl, deviceId, createConsumerFn]);

  return { consumer };
}

function isWelcome(event: unknown): boolean {
  const data = (event as { data?: unknown } | undefined)?.data;
  return typeof data === "string" && data.startsWith('{"type":"welcome"');
}
