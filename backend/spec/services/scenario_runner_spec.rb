# frozen_string_literal: true

require "rails_helper"

RSpec.describe ScenarioRunner do
  # Common fixtures
  let(:owner)  { create(:user) }
  let(:device) { create(:device, user: owner, platform_name: "linux") }

  # Three-step scenario, all on the linux allow-list so CommandPolicy returns
  # :allow without further fixturing.
  let(:scenario) do
    Scenario.create!(
      user:          owner,
      name:          "diag-#{SecureRandom.hex(4)}",
      command_steps: [
        { binary: "ls",   args: [ "-la" ], cwd: "/tmp", description: "list tmp" },
        { binary: "pwd",  args: [],        cwd: "/tmp" },
        { binary: "whoami", args: [],      cwd: "/tmp" }
      ]
    )
  end

  let(:scenario_run) do
    ScenarioRun.create!(
      user:                   owner,
      device:                 device,
      scenario:               scenario,
      scenario_name_snapshot: scenario.name,
      step_count:             scenario.command_steps.length,
      started_at:             Time.current,
      status:                 "running"
    )
  end

  let(:captured) { [] }

  def runner_for(user_override: nil)
    described_class.new(
      user:         user_override || owner,
      device:       device,
      scenario:     scenario,
      scenario_run: scenario_run
    )
  end

  def success_result(stdout: "ok", stderr: "")
    { stdout: stdout, stderr: stderr, exit: 0, elapsed_seconds: 0.01 }
  end

  def failure_result(stderr: "boom", exit_code: 1)
    { stdout: "", stderr: stderr, exit: exit_code, elapsed_seconds: 0.01 }
  end

  before do
    allow(ActionCable.server).to receive(:broadcast) do |stream, payload|
      captured << [ stream, payload ]
    end
  end

  describe "sequential happy path" do
    it "dispatches every step, emits ordered tool_call_start/result, broadcasts done(completed), and writes one success row per step" do
      allow(CommandBridge).to receive(:dispatch).and_return(
        success_result,
        success_result,
        success_result
      )

      runner_for.run

      types = captured.map { |_, p| p[:type] }
      starts  = captured.select { |_, p| p[:type] == "tool_call_start" }
      results = captured.select { |_, p| p[:type] == "tool_call_result" }
      dones   = captured.select { |_, p| p[:type] == "done" }

      expect(starts.length).to eq(3)
      expect(results.length).to eq(3)
      expect(dones.length).to eq(1)
      expect(dones.first[1][:stop_reason]).to eq("completed")

      # Start/result ordering pairs must interleave (start_0, result_0, start_1, ...).
      step_event_types = types.select { |t| %w[tool_call_start tool_call_result].include?(t) }
      expect(step_event_types).to eq([
        "tool_call_start", "tool_call_result",
        "tool_call_start", "tool_call_result",
        "tool_call_start", "tool_call_result"
      ])

      scenario_run.reload
      expect(scenario_run.status).to eq("completed")
      expect(scenario_run.ended_at).to be_present

      step_rows = scenario_run.scenario_run_steps.order(:step_index)
      expect(step_rows.length).to eq(3)
      expect(step_rows.map(&:status).uniq).to eq([ "success" ])
      expect(step_rows.map(&:exit_code).uniq).to eq([ 0 ])
      expect(step_rows.map(&:stderr_first_line).uniq).to eq([ nil ])
    end
  end

  describe "stops on first non-zero exit" do
    it "halts after the failing step, emits scenario_step_skipped for the remainder, broadcasts done(failed), records failed_step_index" do
      allow(CommandBridge).to receive(:dispatch).and_return(
        success_result,
        failure_result(stderr: "permission denied"),
        success_result   # never consumed
      )

      runner_for.run

      starts        = captured.select { |_, p| p[:type] == "tool_call_start" }
      results       = captured.select { |_, p| p[:type] == "tool_call_result" }
      skipped       = captured.select { |_, p| p[:type] == "scenario_step_skipped" }
      dones         = captured.select { |_, p| p[:type] == "done" }

      expect(starts.length).to eq(2)
      expect(results.length).to eq(2)
      expect(skipped.length).to eq(1)
      expect(skipped.first[1][:reason]).to eq("previous_step_failed")
      expect(skipped.first[1][:step_index]).to eq(2)
      expect(dones.length).to eq(1)
      expect(dones.first[1][:stop_reason]).to eq("failed")
      expect(dones.first[1][:failed_step_index]).to eq(1)

      scenario_run.reload
      expect(scenario_run.status).to eq("failed")
      expect(scenario_run.failed_step_index).to eq(1)

      step_rows = scenario_run.scenario_run_steps.order(:step_index)
      expect(step_rows.length).to eq(3)
      expect(step_rows[0].status).to eq("success")
      expect(step_rows[1].status).to eq("failed")
      expect(step_rows[1].exit_code).to eq(1)
      expect(step_rows[1].stderr_first_line).to eq("permission denied")
      expect(step_rows[2].status).to eq("skipped")
    end
  end

  describe "observes user stop at next step boundary" do
    it "halts before the next dispatch when request_stop is called, broadcasts done(user_stopped), emits scenario_step_skipped for the remaining steps" do
      runner = runner_for

      # First dispatch succeeds, but during it we flip the stop flag so the
      # NEXT boundary check trips. CommandBridge is only stubbed once because
      # the second call should never happen.
      call_count = 0
      allow(CommandBridge).to receive(:dispatch) do
        call_count += 1
        runner.request_stop if call_count == 1
        success_result
      end

      runner.run

      starts  = captured.select { |_, p| p[:type] == "tool_call_start" }
      skipped = captured.select { |_, p| p[:type] == "scenario_step_skipped" }
      dones   = captured.select { |_, p| p[:type] == "done" }

      expect(starts.length).to eq(1)
      expect(skipped.length).to eq(2)
      expect(skipped.map { |_, p| p[:reason] }.uniq).to eq([ "user_stopped" ])
      expect(dones.length).to eq(1)
      expect(dones.first[1][:stop_reason]).to eq("user_stopped")

      scenario_run.reload
      expect(scenario_run.status).to eq("user_stopped")
    end
  end

  describe "aborts on policy_deny at dispatch (v2.0.0 intent-based, real CommandPolicy)" do
    # Step 1 is a genuinely irreversible command (`rm -rf /`) — under the
    # intent-based model the runtime per-step re-eval denies it for
    # real, with no CommandPolicy stub. Step 0 (ls) and step 2 (whoami) are
    # read-only. Save-time write_classified_intent_at_save records the deny but
    # does not block creation, so the scenario persists and we exercise the
    # genuine handle_policy_deny path at run time.
    let(:scenario) do
      Scenario.create!(
        user:          owner,
        name:          "deny-#{SecureRandom.hex(4)}",
        command_steps: [
          { binary: "ls",     args: [ "-la" ],   cwd: "/tmp" },
          { binary: "rm",     args: [ "-rf", "/" ], cwd: "/" },
          { binary: "whoami", args: [],          cwd: "/tmp" }
        ]
      )
    end

    it "emits start+result for the denied step with policy_deny error result, persists policy_denied row, skips remainder, broadcasts done(policy_deny) with failed_step_index and reason :irreversible" do
      allow(CommandBridge).to receive(:dispatch).and_return(success_result)

      runner_for.run

      starts  = captured.select { |_, p| p[:type] == "tool_call_start" }
      results = captured.select { |_, p| p[:type] == "tool_call_result" }
      skipped = captured.select { |_, p| p[:type] == "scenario_step_skipped" }
      dones   = captured.select { |_, p| p[:type] == "done" }

      # Step 0 dispatched, step 1 denied (still emits start+result envelopes
      # so the operator sees the deny in-place), step 2 skipped.
      expect(starts.length).to eq(2)
      expect(results.length).to eq(2)
      expect(results.last[1][:result]).to include(error: /policy_deny/)
      expect(skipped.length).to eq(1)
      expect(skipped.first[1][:reason]).to eq("policy_deny")
      expect(skipped.first[1][:step_index]).to eq(2)

      expect(dones.length).to eq(1)
      expect(dones.first[1][:stop_reason]).to eq("policy_deny")
      expect(dones.first[1][:failed_step_index]).to eq(1)
      expect(dones.first[1][:reason]).to eq("irreversible")

      scenario_run.reload
      expect(scenario_run.status).to eq("policy_deny")

      step_rows = scenario_run.scenario_run_steps.order(:step_index)
      expect(step_rows[1].status).to eq("policy_denied")
      expect(step_rows[2].status).to eq("skipped")

      # CommandBridge should NOT have been called for the denied step.
      expect(CommandBridge).to have_received(:dispatch).exactly(1).time
    end
  end

  describe "dispatches a :needs_confirm step at run time (no per-step block)" do
    # v2.0.0: a :needs_confirm step (mv — not read-only, not irreversible) is
    # NOT gated at scenario run time. ScenarioRunner only halts on :deny; the
    # operator-confirmation gate is a live-agent concept, not a scenario-run one.
    # So every step here dispatches and the run completes.
    let(:scenario) do
      Scenario.create!(
        user:          owner,
        name:          "confirm-#{SecureRandom.hex(4)}",
        command_steps: [
          { binary: "ls", args: [ "-la" ],         cwd: "/tmp" },
          { binary: "mv", args: [ "/tmp/a", "/tmp/b" ], cwd: "/tmp" }
        ]
      )
    end

    it "dispatches the needs_confirm step and broadcasts done(completed)" do
      allow(CommandBridge).to receive(:dispatch).and_return(success_result, success_result)

      runner_for.run

      starts = captured.select { |_, p| p[:type] == "tool_call_start" }
      dones  = captured.select { |_, p| p[:type] == "done" }

      expect(starts.length).to eq(2)
      expect(dones.first[1][:stop_reason]).to eq("completed")
      expect(CommandBridge).to have_received(:dispatch).twice

      # Sanity: the mv step really is :needs_confirm under the live policy.
      v = CommandPolicy.evaluate(binary: "mv", args: [ "/tmp/a", "/tmp/b" ], cwd: "/tmp", device: device)
      expect(v.decision).to eq(:needs_confirm)

      scenario_run.reload
      expect(scenario_run.status).to eq("completed")
    end
  end

  describe "aborts on DeviceShare revocation for non-owner" do
    let(:recipient) { create(:user) }
    let(:permissions) { create(:permissions_group, user: owner, access_terminal: true) }
    let!(:share) { create(:device_share, device: device, user: recipient, permissions_group: permissions) }

    {
      "share revocation" => ->(example) { example.share.destroy! },
      "withdrawal of terminal access" => ->(example) { example.permissions.update!(access_terminal: false) }
    }.each do |change, revoke|
      it "after step 1 succeeds, mid-run #{change} aborts the run before step 2 with done(access_revoked)" do
        runner = runner_for(user_override: recipient)

        call_count = 0
        # Use a side_effect that revokes access AFTER the first dispatch returns.
        allow(CommandBridge).to receive(:dispatch) do
          call_count += 1
          revoke.call(self) if call_count == 1
          success_result
        end

        runner.run

        starts  = captured.select { |_, p| p[:type] == "tool_call_start" }
        skipped = captured.select { |_, p| p[:type] == "scenario_step_skipped" }
        dones   = captured.select { |_, p| p[:type] == "done" }

        expect(starts.length).to eq(1)
        expect(skipped.length).to eq(2)
        expect(captured.none? { |_, p| p[:type] == "tool_call_result" }).to be(true)
        expect(skipped.map { |_, p| p[:reason] }.uniq).to eq([ "access_revoked" ])
        expect(dones.length).to eq(1)
        expect(dones.first[1][:stop_reason]).to eq("access_revoked")

        scenario_run.reload
        expect(scenario_run.status).to eq("access_revoked")
      end
    end
  end

  describe "ensure-block releases registry slot and finalizes run row on simulated Thread#kill" do
    # We simulate Thread#kill by raising a non-StandardError exception from
    # inside CommandBridge.dispatch. Real Thread#kill raises a fatal that
    # bypasses StandardError-only rescue clauses but still triggers ensure
    # blocks — Interrupt (a subclass of Exception, not StandardError) has the
    # same semantics for spec purposes. This keeps the test single-threaded
    # so transactional fixtures behave normally; the structural assertion is
    # identical: ensure releases the registry slot AND finalizes the run row
    # AND emits the fail-safe terminal done envelope.
    it "releases the registry, finalizes the scenario_run row, and emits the fail-safe terminal done envelope when run is interrupted mid-step" do
      ScenarioRunRegistry.register(device.id, run_id: scenario_run.id, user_id: owner.id)
      expect(ScenarioRunRegistry.registered?(device.id)).to be(true)

      # Raise an Exception (not StandardError) so the runner's `rescue
      # StandardError` does NOT catch it — the ensure block still runs and
      # the @terminated guard then emits the fail-safe done envelope.
      allow(CommandBridge).to receive(:dispatch).and_raise(Interrupt)

      expect { runner_for.run }.to raise_error(Interrupt)

      expect(ScenarioRunRegistry.registered?(device.id)).to be(false)

      scenario_run.reload
      expect(scenario_run.status).to eq("error")
      expect(scenario_run.ended_at).to be_present

      dones = captured.select { |_, p| p[:type] == "done" }
      expect(dones).not_to be_empty
      expect(dones.last[1][:stop_reason]).to eq("error")
    end
  end

  describe "scenario_run_steps has no stdout column" do
    it "ScenarioRunStep.column_names does not include 'stdout'" do
      expect(ScenarioRunStep.column_names).not_to include("stdout")
    end
  end

  describe "broadcasts run_started before any step dispatch" do
    it "the first envelope is type run_started with required CONTEXT fields" do
      allow(CommandBridge).to receive(:dispatch).and_return(success_result)

      runner_for.run

      first = captured.first[1]
      expect(first[:type]).to eq("run_started")
      expect(first[:run_id]).to eq(scenario_run.id)
      expect(first[:scenario_id]).to eq(scenario.id)
      expect(first[:started_at]).to be_a(String)
      expect(first[:step_count]).to eq(3)
    end
  end

  describe "broadcast envelopes carry monotonically increasing seq and matching session_token" do
    it "all seq values are strictly increasing from 1 and every envelope has session_token == scenario_run.id" do
      allow(CommandBridge).to receive(:dispatch).and_return(success_result, success_result, success_result)

      runner_for.run

      seqs = captured.map { |_, p| p[:seq] }
      expect(seqs).to eq((1..seqs.length).to_a)

      session_tokens = captured.map { |_, p| p[:session_token] }.uniq
      expect(session_tokens).to eq([ scenario_run.id ])

      streams = captured.map(&:first).uniq
      expect(streams).to eq([ "scenario_run_#{owner.id}_to_#{device.id}" ])
    end
  end

  describe "stderr_first_line is truncated to 120 mb_chars-safe characters" do
    it "persists at most 120 multibyte characters and only the first \\n-delimited line" do
      long_first_line = "ы" * 200
      stderr = "#{long_first_line}\nsecond line should never appear"

      allow(CommandBridge).to receive(:dispatch).and_return(
        success_result,
        failure_result(stderr: stderr),
        success_result
      )

      runner_for.run

      scenario_run.reload
      failed_row = scenario_run.scenario_run_steps.find_by(step_index: 1)
      expect(failed_row.status).to eq("failed")
      expect(failed_row.stderr_first_line).to be_a(String)
      expect(failed_row.stderr_first_line.mb_chars.length).to be <= 120
      expect(failed_row.stderr_first_line).not_to include("second line")
    end
  end
end
