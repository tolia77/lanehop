# frozen_string_literal: true

# ScenarioRunChannel
# ------------------
# ActionCable channel that the frontend `useScenarioRunChannel` hook subscribes
# to. Owns the full lifecycle of a manual scenario run from subscribe through
# launch through stop or tab-close cleanup.
#
# Structural mirror of `app/channels/assistant_channel.rb` (subscribed /
# action receivers / unsubscribed). The substantive deviations from the
# AssistantChannel template are:
#   1. `subscribed` gates on device access (owner OR DeviceShare) — scenario
#      visibility is checked per-action in `start_run` rather than at
#      subscribe time, because the operator subscribes before choosing a
#      scenario.
#   2. `start_run` performs the RUN-04 dual single-in-flight check — first
#      against the in-process ScenarioRunRegistry (Concurrent::Map), then
#      via the DB unique partial index `index_scenario_runs_unique_running_per_device`
#      (rescue ActiveRecord::RecordNotUnique). Pitfall 1 cross-check
#      force-releases a stale registry slot when no running DB row exists
#      (post-reaper across-process state).
#   3. `unsubscribed` finalizes the scenario_run row to status="tab_closed"
#      when the row is still running. The ScenarioRunner's own ensure block
#      is the source of truth for registry release; we only finalize the row
#      if its ended_at is still nil (idempotent guard).
#
# Closes (channel-tier):
#   - RUN-01  channel subscribe/launch/stop/unsubscribe lifecycle
#   - RUN-04  dual single-in-flight enforcement (in-memory + DB tier)
#   - RUN-06  fast-path tab-close cleanup (run row -> tab_closed)
#   - RUN-08  channel mounts the stream where the runner broadcasts the
#             v1.4 envelope shapes verbatim
class ScenarioRunChannel < ApplicationCable::Channel
  def subscribed
    unless valid_subscription?
      Rails.logger.warn "[ScenarioRunChannel] Rejecting subscription: access denied for " \
                        "user_id=#{connection.current_user&.id} device_id=#{connection.target_device&.id}"
      reject
      return
    end

    stream_from scenario_run_stream(connection.current_user, connection.target_device)
  end

  def start_run(data)
    scenario_id = data["scenario_id"].to_s
    if scenario_id.empty?
      transmit({ type: "error", message: "invalid_scenario_id" })
      return
    end

    scenario = Scenario.visible_to(connection.current_user).find_by(id: scenario_id)
    unless scenario
      transmit({ type: "error", message: "not_found" })
      return
    end

    device = connection.target_device

    # Task 6: shared scenarios still execute binaries on the host. Require
    # access_terminal for non-owners, matching the CommandChannel policy.
    # Gate runs BEFORE registry/DB reservation so a denied run never
    # occupies the single-in-flight slot.
    unless terminal_access?(device, connection.current_user)
      transmit({ type: "error", message: "permission_denied" })
      return
    end

    # RUN-04 tier 1: in-memory registry pre-check with Pitfall 1 cross-check.
    if ScenarioRunRegistry.registered?(device.id)
      if ScenarioRun.exists?(device_id: device.id, status: "running")
        transmit({ type: "error", message: "run_in_progress" })
        return
      else
        # Pitfall 1: stale registry slot survived a reaper sweep across
        # process restart. Force-release and proceed; the DB unique index
        # remains as the second tier.
        ScenarioRunRegistry.release(device.id)
      end
    end

    # RUN-04 tier 2: DB unique partial index.
    scenario_run =
      begin
        ScenarioRun.create!(
          user_id:                connection.current_user.id,
          device_id:              device.id,
          scenario_id:            scenario.id,
          scenario_name_snapshot: scenario.name,
          step_count:             scenario.command_steps.length,
          started_at:             Time.current,
          status:                 "running"
        )
      rescue ActiveRecord::RecordNotUnique
        transmit({ type: "error", message: "run_in_progress" })
        return
      end

    slot = ScenarioRunRegistry.register(
      device.id,
      run_id: scenario_run.id,
      user_id: connection.current_user.id
    )

    if slot.nil?
      # Race lost between the cross-check above and this register call (another
      # tab won the registry slot in between). Finalize the row we just created
      # so the DB unique-index slot becomes free again and surface the error.
      scenario_run.update!(ended_at: Time.current, status: "error")
      transmit({ type: "error", message: "run_in_progress" })
      return
    end

    @scenario_runner = ScenarioRunner.new(
      user:         connection.current_user,
      device:       device,
      scenario:     scenario,
      scenario_run: scenario_run
    )

    @runner_thread = Thread.new do
      @scenario_runner.run
    rescue StandardError => e
      # The ScenarioRunner's own rescue chain should have handled this; log
      # defensively to match the AssistantChannel pattern.
      Rails.logger.error "[ScenarioRunChannel] runner thread escaped: #{e.class}"
    end
  end

  def stop_run(_data = {})
    # RUN-05: cooperative stop; runner halts at the next step boundary.
    @scenario_runner&.request_stop
  end

  def unsubscribed
    # RUN-06: kill the runner thread within 1 second; the runner's ensure
    # block emits the terminating done envelope and releases the registry
    # slot. We additionally finalize the scenario_run row to status=tab_closed
    # ONLY when its ended_at is still nil (idempotent guard against the
    # runner's own ensure block having already finalized to "error" / etc.).
    @runner_thread&.kill
    joined = @runner_thread&.join(1.0)
    if @runner_thread && joined.nil?
      Rails.logger.warn "[ScenarioRunChannel] unsubscribed timeout (runner thread did not unwind in 1s)"
    end

    run = @scenario_runner&.scenario_run
    return unless run

    begin
      latest = run.reload
      if latest.ended_at.nil?
        latest.update!(ended_at: Time.current, status: "tab_closed")
      end
    rescue ActiveRecord::RecordNotFound
      # Row deleted out from under us (mass-delete during run) — nothing to
      # finalize.
    end
  end

  private

  # Device-access gate (RESEARCH Assumption A1). Scenario visibility is
  # validated per-action in `start_run` via Scenario.visible_to so that the
  # operator can subscribe before picking a scenario.
  def valid_subscription?
    device = connection.target_device
    user   = connection.current_user
    return false unless device && user

    device.user_id == user.id || DeviceShare.exists?(user_id: user.id, device_id: device.id)
  end

  def scenario_run_stream(user, device)
    "scenario_run_#{user.id}_to_#{device.id}"
  end

  def terminal_access?(device, user)
    return true if device.user_id == user.id
    share = DeviceShare.includes(:permissions_group).find_by(user_id: user.id, device_id: device.id)
    !!share&.permissions_group&.access_terminal
  end
end
