# frozen_string_literal: true

# ScenarioRunsReaperJob
# ---------------------
# Solid Queue recurring job that closes RUN-11. Sweeps `scenario_runs` rows that
# have been stuck in `status = 'running'` with no row activity for longer than
# ORPHAN_AFTER (5 minutes) and atomically transitions them to
# `status = 'abandoned'`. This releases the DB unique-partial-index slot
# `index_scenario_runs_unique_running_per_device` so a new run can start on the
# same device even if the previous run's thread / connection dropped without
# firing the channel's `unsubscribed` cleanup.
#
# The structural template is `AiSessionsSweeperJob` — same `update_all` scope
# sweep against an open-row predicate. Differences:
#   1. We `pluck` the (id, device_id) tuples first so we can also release the
#      in-process `ScenarioRunRegistry` slot for each swept device (best effort
#      — registry is web-process-local; calls from the worker process are no-ops
#      against a fresh map, which is fine).
#   2. Predicate is `status = 'running'` (channel-silence proxy: ScenarioRunner
#      touches the row via per-step writes, so `updated_at` doubles as a
#      liveness signal).
#
# Pairs with Plan 22.04's stale-registry cross-check (RESEARCH Pitfall 1) to
# make the system self-healing across process boundaries.
class ScenarioRunsReaperJob < ApplicationJob
  queue_as :default

  ORPHAN_AFTER = 5.minutes

  def perform
    threshold = ORPHAN_AFTER.ago
    stale_rows = ScenarioRun.where(status: "running")
                            .where("updated_at < ?", threshold)
                            .pluck(:id, :device_id)
    return 0 if stale_rows.empty?

    swept = ScenarioRun.where(id: stale_rows.map(&:first)).update_all(
      status:     "abandoned",
      ended_at:   Time.current,
      updated_at: Time.current
    )

    # Best-effort in-process registry release. No-op in the worker process if
    # the registry is web-process-local; harmless either way.
    stale_rows.each { |(_id, device_id)| ScenarioRunRegistry.release(device_id) if device_id }

    Rails.logger.warn "[ScenarioRunsReaper] reaped #{swept} abandoned runs" if swept.positive?
    swept
  end
end
