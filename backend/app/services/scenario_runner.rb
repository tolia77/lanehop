# frozen_string_literal: true

require "concurrent"
require "concurrent/atomic/atomic_boolean"
require "securerandom"

# ScenarioRunner
# Thread-spawnable orchestrator that walks a Scenario's `command_steps` array
# sequentially, dispatches each step through CommandBridge, persists per-step
# rows to scenario_run_steps, and broadcasts envelopes on the channel stream
# `scenario_run_<user_id>_to_<device_id>`.
#
# Structural mirror of `app/services/agent_runner.rb` with the LLM loop
# replaced by a fixed-length `command_steps.each_with_index`. The LLM client,
# token buffer, flush timer, turn cap, wall-clock cap, loop detector, quota
# logic, and session row do not apply here and are absent.
#
# What it does:
#   - Dispatches steps sequentially through CommandBridge.dispatch.
#   - Re-evaluates CommandPolicy.evaluate at every step with the resolved
#     device (TOCTOU defense-in-depth) and, for non-owner runs, re-checks
#     their terminal access before each step (mid-run revocation handling).
#   - Supports cooperative user_stopped halt at the next step boundary.
#   - Wraps every raw result via ToolResultSanitiser.call and writes a
#     scenario_run_steps row per step in real time — both dispatched and
#     skipped steps get a row so the History detail view can reconstruct
#     the exit-code timeline glyph row faithfully.
#   - Reuses the AgentRunner broadcast envelope shapes (tool_call_start /
#     tool_call_result / done) plus two extra types (run_started,
#     scenario_step_skipped).
#   - Ensure-block fail-safe cleanup (registry release + run row
#     finalization) survives Thread#kill.
#   - Zero stdout persistence — only stderr_first_line is ever written;
#     the scenario_run_steps schema has NO stdout column.
class ScenarioRunner
  # Documented default. The actual per-tool-call timeout is owned by
  # CommandBridge::TOOL_CALL_TIMEOUT_SECONDS; this constant exists so callers
  # and downstream specs can assert the documented contract.
  STEP_TIMEOUT_SECONDS = 60

  attr_reader :scenario_run

  def initialize(user:, device:, scenario:, scenario_run:)
    @user         = user
    @device       = device
    @scenario     = scenario
    @scenario_run = scenario_run

    @stop_flag    = Concurrent::AtomicBoolean.new(false)

    @seq          = 0
    @seq_mutex    = Mutex.new

    # Map run_id -> session_token end-to-end so the frontend's session_token
    # filter logic stays compatible.
    @session_token = scenario_run.id

    @terminated   = false
    @stop_reason  = nil
  end

  # Cooperative stop. Loop checks at step boundaries.
  def request_stop
    @stop_flag.make_true
  end

  def stop_flag_set?
    @stop_flag.true?
  end

  # Main entry point. Spawned in a Thread by ScenarioRunChannel#start_run.
  # Returns nil; all reporting is via emit() broadcasts +
  # scenario_run / scenario_run_steps DB rows.
  def run
    # Lease a connection from the pool for the lifetime of this thread.
    # All DB calls in the run body AND in the ensure block share this single
    # leased connection. ONE wrap at thread entry — do not nest at individual
    # call sites (double-checkout leak).
    ActiveRecord::Base.connection_pool.with_connection do
      # Stamp the AI-generation token count onto the scenario_run row at run
      # start. Copied from the scenario when it originated from an AI draft
      # (`created_via_ai: true`); NULL otherwise so manually-created scenarios
      # remain audit-distinguishable. AI scenarios without a captured token
      # count also get NULL — gracefully.
      if @scenario.created_via_ai
        @scenario_run.update_column(:total_ai_gen_tokens, @scenario.created_via_ai_token_count)
      end

      emit(
        type:        "run_started",
        run_id:      @scenario_run.id,
        scenario_id: @scenario.id,
        started_at:  (@scenario_run.started_at || Time.current).iso8601,
        step_count:  @scenario.command_steps.length
      )

      @scenario.command_steps.each_with_index do |step, idx|
        # Stop boundary check FIRST so the in-flight in-process call never
        # sees a stale stop flag.
        if @stop_flag.true?
          mark_remaining_skipped(idx, reason: "user_stopped")
          broadcast_done(:user_stopped)
          return
        end

        # Mid-run re-check for non-owner runs: the share or its terminal access can be gone.
        unless terminal_access?
          mark_remaining_skipped(idx, reason: "access_revoked")
          broadcast_done(:access_revoked, failed_step_index: idx)
          return
        end

        # Per-step CommandPolicy re-evaluation with the resolved device.
        verdict = CommandPolicy.evaluate(
          binary: step["binary"].to_s,
          args:   Array(step["args"]),
          cwd:    step["cwd"].to_s,
          device: @device
        )

        if verdict.decision == :deny
          handle_policy_deny(step, idx, verdict)
          return
        end

        dispatch_step(step, idx, verdict)
        # If dispatch determined the run should halt (failed/timeout), it has
        # already broadcast done and we return. Otherwise the loop continues.
        return if @terminated
      end

      broadcast_done(:completed)
    rescue StandardError => e
      Rails.logger.error "[ScenarioRunner] unexpected: #{e.class}"
      broadcast_error(source: "internal", message: "internal_error")
    ensure
      # Fail-safe cleanup. Always release the in-memory registry slot AND
      # finalize the scenario_run row even on Thread#kill.
      ScenarioRunRegistry.release(@device.id)

      begin
        latest = @scenario_run.reload
        if latest.status == "running"
          latest.update!(ended_at: Time.current, status: "error")
        end
      rescue ActiveRecord::RecordNotFound
        # Row was deleted out from under us (e.g. by mass-delete) — nothing to
        # finalize. Safe to skip silently.
      end

      # If the loop exited without emitting any terminal done/error (e.g.
      # Thread#kill before the rescue ran), emit one now so the frontend
      # never sees a frozen Run-mode takeover.
      unless @terminated
        emit(type: "done", stop_reason: "error")
        @terminated = true
      end
    end
  rescue ActiveRecord::ConnectionTimeoutError => e
    # Pool-checkout hardening: if the pool checkout itself fails (exhausted
    # pool — the very failure mode the with_connection wrap defends against),
    # the with_connection block body never ran, so the ensure never fired.
    # Perform the DB-free fail-safes here: release the registry slot (leaked
    # slots block the device until reaped) and emit the terminal envelope so
    # the frontend never sees a frozen Run-mode takeover. The scenario_run row
    # stays "running" until ScenarioRunsReaperJob abandons it — finalizing it
    # here is impossible without a connection.
    Rails.logger.error "[ScenarioRunner] pool checkout failed: #{e.class}"
    ScenarioRunRegistry.release(@device.id)
    unless @terminated
      emit(type: "done", stop_reason: "error")
      @terminated = true
    end
  end

  private

  # Same rule as ScenarioRunChannel applies at the start of a run.
  def terminal_access?
    return true if @device.user_id == @user.id

    share = DeviceShare.granting(user_id: @user.id, device_id: @device.id)
    !!share&.permissions_group&.access_terminal
  end

  # Per-step dispatch.
  def dispatch_step(step, idx, verdict)
    step_row = @scenario_run.scenario_run_steps.create!(
      step_index:      idx,
      binary_snapshot: step["binary"].to_s,
      started_at:      Time.current,
      status:          "running"
    )

    # tool_call_start envelope.
    emit(
      type:         "tool_call_start",
      name:         "run_command",
      label:        step["description"].to_s.presence || step["binary"].to_s,
      args:         {
        binary: step["binary"],
        args:   Array(step["args"]),
        cwd:    step["cwd"]
      },
      tool_call_id: step["id"]
    )

    started_monotonic = Process.clock_gettime(Process::CLOCK_MONOTONIC)

    # Desktop wire contract (CommandChannel): `{ id, command, payload }`.
    # Mirrors AiTools::RunCommand#build_payload — the scenario runner does not
    # go through AiTools, so it has to frame the envelope itself.
    raw_result = CommandBridge.dispatch(
      device:       @device,
      payload:      {
        command: "terminal.runCommand",
        payload: {
          binary: verdict.resolved_binary || step["binary"],
          args:   Array(step["args"]),
          cwd:    step["cwd"]
        }
      },
      tool_call_id: step["id"]
    )

    # Flatten the desktop envelope into the shape AiTools::RunCommand emits.
    # Frontend ToolCallCard reads `row.result.stdout` directly — leaving the
    # nested `{ status, result: { stdout, ... } }` envelope here means the
    # live transcript shows an empty body even on a successful step.
    result = ToolResultSanitiser.call(flatten_run_result(raw_result))
    elapsed_ms = ((Process.clock_gettime(Process::CLOCK_MONOTONIC) - started_monotonic) * 1000).to_i

    step_status = classify_step_status(result)

    # Only stderr_first_line is persisted. Standard-output never lands in
    # Postgres — the scenario_run_steps schema lacks that column.
    step_row.update!(
      ended_at:          Time.current,
      status:            step_status,
      exit_code:         extract_exit_code(result),
      elapsed_ms:        elapsed_ms,
      stderr_first_line: extract_first_line(extract_stderr(result))
    )

    # A step takes a while, and its output is not for a guest whose access ended meanwhile.
    unless terminal_access?
      mark_remaining_skipped(idx + 1, reason: "access_revoked")
      broadcast_done(:access_revoked, failed_step_index: idx)
      return
    end

    # tool_call_result envelope.
    emit(
      type:         "tool_call_result",
      name:         "run_command",
      tool_call_id: step["id"],
      result:       result
    )

    return if step_status == "success"

    # Non-success terminal halt — skip remaining steps, broadcast done.
    skip_reason = step_status == "timeout" ? "timeout" : "previous_step_failed"
    mark_remaining_skipped(idx + 1, reason: skip_reason)
    broadcast_done(:failed, failed_step_index: idx)
  end

  # policy_deny path: emit a tool_call_start so the operator sees the
  # step appeared, persist the step row with status=policy_denied, emit a
  # tool_call_result with the deny reason, skip the rest of the steps, and
  # broadcast a single terminal done(:policy_deny, failed_step_index:, reason:).
  def handle_policy_deny(step, idx, verdict)
    step_row = @scenario_run.scenario_run_steps.create!(
      step_index:      idx,
      binary_snapshot: step["binary"].to_s,
      started_at:      Time.current,
      ended_at:        Time.current,
      status:          "policy_denied",
      elapsed_ms:      0
    )

    emit(
      type:         "tool_call_start",
      name:         "run_command",
      label:        step["description"].to_s.presence || step["binary"].to_s,
      args:         {
        binary: step["binary"],
        args:   Array(step["args"]),
        cwd:    step["cwd"]
      },
      tool_call_id: step["id"]
    )

    emit(
      type:         "tool_call_result",
      name:         "run_command",
      tool_call_id: step["id"],
      result:       { error: "policy_deny: #{verdict.reason}" }
    )

    mark_remaining_skipped(idx + 1, reason: "policy_deny")
    broadcast_done(:policy_deny, failed_step_index: idx, reason: verdict.reason.to_s)
    step_row
  end

  # Status classification + result probing
  def classify_step_status(result)
    return "timeout" if result.is_a?(Hash) && (result[:error] == "tool_timeout" || result["error"] == "tool_timeout")

    exit_code = extract_exit_code(result)
    exit_code.is_a?(Integer) && exit_code.zero? ? "success" : "failed"
  end

  def flatten_run_result(raw)
    return raw unless raw.is_a?(Hash)
    return raw if raw[:error] || raw["error"]
    inner = raw[:result] || raw["result"]
    return raw unless inner.is_a?(Hash)
    {
      stdout:  inner[:stdout]          || inner["stdout"],
      stderr:  inner[:stderr]          || inner["stderr"],
      exit:    inner[:exit_code]       || inner["exit_code"],
      elapsed: inner[:elapsed_seconds] || inner["elapsed_seconds"]
    }
  end

  def extract_exit_code(result)
    return nil unless result.is_a?(Hash)
    candidate = result[:exit] || result["exit"] || result.dig(:result, :exit_code) || result.dig("result", "exit_code")
    candidate.is_a?(Numeric) ? candidate.to_i : nil
  end

  def extract_stderr(result)
    return nil unless result.is_a?(Hash)
    result[:stderr] || result["stderr"] || result.dig(:result, :stderr) || result.dig("result", "stderr")
  end

  def extract_first_line(stderr)
    return nil if stderr.nil?
    stderr_str = stderr.to_s
    return nil if stderr_str.empty?
    first = stderr_str.split("\n", 2).first.to_s
    return nil if first.empty?
    first.mb_chars.limit(120).to_s
  end

  # Skip helpers
  def mark_remaining_skipped(start_idx, reason:)
    total = @scenario.command_steps.length
    (start_idx...total).each do |i|
      step = @scenario.command_steps[i]

      emit(
        type:       "scenario_step_skipped",
        run_id:     @scenario_run.id,
        step_index: i,
        reason:     reason
      )

      # Every skipped step gets a DB row so the History detail view can
      # reconstruct the exit-code glyph row faithfully (e.g. ✗⊘⊘).
      @scenario_run.scenario_run_steps.create!(
        step_index:      i,
        binary_snapshot: step["binary"].to_s,
        started_at:      Time.current,
        ended_at:        Time.current,
        status:          "skipped",
        elapsed_ms:      0
      )
    end
  end

  # Broadcast helpers (mirrors AgentRunner stream_name / next_seq / emit /
  # broadcast_done / broadcast_error).
  def stream_name
    "scenario_run_#{@user.id}_to_#{@device.id}"
  end

  def next_seq
    @seq_mutex.synchronize { @seq += 1 }
  end

  def emit(payload)
    envelope = {
      seq:           next_seq,
      session_token: @session_token
    }.merge(payload)
    ActionCable.server.broadcast(stream_name, envelope)
  end

  def broadcast_done(reason, **extra)
    @stop_reason = reason.to_s
    emit({ type: "done", stop_reason: reason.to_s }.merge(extra))
    @terminated = true

    # Finalize the scenario_run row in lockstep with ScenarioRun::STATUSES.
    update_attrs = { ended_at: Time.current, status: reason.to_s }
    update_attrs[:failed_step_index] = extra[:failed_step_index] if extra.key?(:failed_step_index)
    begin
      @scenario_run.update!(update_attrs)
    rescue ActiveRecord::RecordNotFound, ActiveRecord::StaleObjectError
      # Row removed mid-run (mass-delete) — done envelope already broadcast.
    end
  end

  def broadcast_error(source:, message:)
    @stop_reason ||= "error"
    emit(type: "error", source: source, message: message)
    @terminated = true
  end
end
