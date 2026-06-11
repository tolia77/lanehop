# frozen_string_literal: true

# ScenarioRunsReaperJob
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
#   2. Predicate is `status = 'running'` AND `updated_at < ORPHAN_AFTER.ago`.
#      `updated_at` is a real liveness signal: ScenarioRunStep declares
#      `belongs_to :scenario_run, touch: true`, so every per-step row write
#      (create at dispatch, update at completion, skip rows) bumps the parent
#      run's `updated_at`. ORPHAN_AFTER therefore measures silence since the
#      LAST step boundary, not since run start.
#
# Pairs with Plan 22.04's stale-registry cross-check (RESEARCH Pitfall 1) to
# make the system self-healing across process boundaries.
class ScenarioRunsReaperJob < ApplicationJob
  queue_as :default

  ORPHAN_AFTER = 5.minutes

  def perform
    # REL-03: must run UNCONDITIONALLY, before the empty-stale-rows early return.
    # Its primary scenario is a reaper run in ANOTHER process having already
    # abandoned the DB rows — by the time this process sweeps, stale_rows is
    # empty, so placing this after the early return made it dead code.
    reconcile_registry_slots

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
    # the registry is web-process-local; harmless either way. Ownership-checked
    # (release_if): between the pluck above and this release, the swept run's
    # thread can release its own slot and a NEW run can register — releasing
    # blindly by device_id would delete the new run's slot.
    stale_rows.each do |(run_id, device_id)|
      next unless device_id
      reg = ScenarioRunRegistry.fetch(device_id)
      ScenarioRunRegistry.release_if(device_id, reg) if reg && reg.run_id == run_id
    end

    Rails.logger.warn "[ScenarioRunsReaper] reaped #{swept} abandoned runs" if swept.positive?

    swept
  end

  private

  # REL-03: cross-check the in-process registry against the DB. The registry is
  # per-Puma/queue worker process — a reaper run in another process abandons the
  # DB row but cannot release this process's slot. Any slot whose device has no
  # running DB row is an orphan; release it so future runs are not blocked until
  # process restart.
  def reconcile_registry_slots
    orphan_count = 0
    ScenarioRunRegistry::REGISTRY.keys.each do |device_id|
      # Ownership check: compare the slot's OWN run_id against the DB, and
      # release via compare-and-delete. Checking `device_id + running` alone
      # races a new run registering between our exists? and the release —
      # release_if drops the slot only if it still holds the registration we
      # inspected.
      reg = ScenarioRunRegistry.fetch(device_id)
      next unless reg
      next if ScenarioRun.exists?(id: reg.run_id, device_id: device_id, status: "running")

      orphan_count += 1 if ScenarioRunRegistry.release_if(device_id, reg)
    end
    Rails.logger.warn "[ScenarioRunsReaper] released #{orphan_count} orphaned registry slots" if orphan_count.positive?
  end
end
