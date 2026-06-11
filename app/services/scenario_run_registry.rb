# frozen_string_literal: true

# ScenarioRunRegistry
# Process-global in-memory registry keyed by `device_id`. One slot per device.
# This is the first tier of RUN-04 dual single-in-flight enforcement; the
# second tier is the DB unique partial index
# `index_scenario_runs_unique_running_per_device` on
# `scenario_runs (device_id) WHERE status = 'running'` (shipped in P21).
#
# The registry catches the in-process race (two tabs of the same operator both
# calling `start_run` on the same device); the DB unique index catches the
# cross-process race (e.g. surviving a Puma worker restart while a row still
# carries `status = 'running'`).
#
# Mirrors the structural pattern of `AgentToolCallRegistry`, with two
# adaptations:
#   1. Keys are device UUIDs (not tool_call UUIDs).
#   2. Values are `RunRegistration` Structs (not Queues) — the registry is a
#      slot tracker, not a blocking rendezvous channel.
#
# Atomic check-and-set is performed via `Concurrent::Map#put_if_absent`: if the
# slot was empty, the Struct is installed and `put_if_absent` returns nil →
# `register` returns the Struct. If the slot was taken, `put_if_absent` returns
# the prior value → `register` returns nil (single-in-flight signal that the
# caller surfaces to the operator as the `run_in_progress` error envelope).
module ScenarioRunRegistry
  module_function

  RunRegistration = Struct.new(:run_id, :user_id, :registered_at, keyword_init: true)

  REGISTRY = Concurrent::Map.new

  def register(device_id, run_id:, user_id:)
    registration = RunRegistration.new(
      run_id: run_id,
      user_id: user_id,
      registered_at: Time.current
    )
    prior = REGISTRY.put_if_absent(device_id, registration)
    prior.nil? ? registration : nil
  end

  def registered?(device_id)
    REGISTRY.key?(device_id)
  end

  def fetch(device_id)
    REGISTRY[device_id]
  end

  def release(device_id)
    REGISTRY.delete(device_id)
  end

  # Atomic compare-and-delete: removes the slot only if it still holds the
  # given registration. Sweepers (ScenarioRunsReaperJob) must use this instead
  # of release — between a sweeper observing a stale slot and releasing it,
  # the old run's `ensure` can release the slot and a NEW run can register;
  # an unconditional release would then delete the new run's slot and void
  # the single-in-flight guarantee for that device.
  def release_if(device_id, registration)
    REGISTRY.delete_pair(device_id, registration)
  end

  def size
    REGISTRY.size
  end
end
