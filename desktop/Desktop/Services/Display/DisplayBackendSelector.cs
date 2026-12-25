using System;
using System.Collections.Generic;

namespace Desktop.Services.Display;

/// <summary>Picks the display backend from candidates listed in order of preference.</summary>
public static class DisplayBackendSelector
{
    /// <summary>
    /// Returns the first candidate that suits the session and opens with any part working or able to
    /// recover, or an <see cref="UnavailableDisplayBackend"/>. Never throws because of a candidate.
    /// </summary>
    public static IDisplayBackend Select(IReadOnlyList<IDisplayBackendProvider> candidates, LogService log)
    {
        // A candidate that suited the session but did not open explains more than one that never
        // applied, so its reason wins.
        (UnavailableReason Screen, UnavailableReason Input)? openFailure = null;
        UnavailableReason? refusal = null;

        foreach (var candidate in candidates)
        {
            var suitable = false;
            try
            {
                var session = candidate.CheckSession();
                if (!session.IsAvailable)
                {
                    log.Info($"Display backend {candidate.Name}: not usable here ({session.WireReason})");
                    refusal ??= session.Reason;
                    continue;
                }

                suitable = true;
                var backend = candidate.Open(log);
                if (backend.ScreenStatus.IsAvailable || backend.InputStatus.IsAvailable || backend.MayRecover)
                {
                    log.Info($"Display backend: {backend.Name}, screen {backend.ScreenStatus}, input {backend.InputStatus}");
                    return backend;
                }

                openFailure ??= (backend.ScreenStatus.Reason, backend.InputStatus.Reason);
                backend.Dispose();
            }
            catch (Exception ex)
            {
                log.Error($"Display backend {candidate.Name}: failed", ex);
                if (suitable) openFailure ??= (UnavailableReason.Error, UnavailableReason.Error);
                else refusal ??= UnavailableReason.Error;
            }
        }

        var sessionReason = refusal ?? UnavailableReason.UnsupportedSession;
        var (screen, input) = openFailure ?? (sessionReason, sessionReason);
        var unavailable = new UnavailableDisplayBackend(screen, input);
        log.Warning($"Display backend: {unavailable.Name}, screen {unavailable.ScreenStatus}, input {unavailable.InputStatus}");
        return unavailable;
    }
}
