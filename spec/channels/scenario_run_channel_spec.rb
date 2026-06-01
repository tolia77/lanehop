# frozen_string_literal: true

require "rails_helper"

RSpec.describe ScenarioRunChannel, type: :channel do
  let(:owner)        { create(:user) }
  let(:recipient)    { create(:user) }
  let(:stranger)     { create(:user) }
  let(:device)       { create(:device, user: owner) }

  def step_attrs(overrides = {})
    { binary: "ls", args: [ "-la" ], cwd: "/tmp" }.merge(overrides)
  end

  let(:scenario) do
    Scenario.create!(
      user: owner,
      name: "Run channel scenario",
      command_steps: [ step_attrs ]
    )
  end

  # ScenarioRunner is fully covered in spec/services/scenario_runner_spec.rb;
  # we stub it here so the channel spec doesn't actually spawn worker threads.
  let(:runner_double) do
    instance_double(
      ScenarioRunner,
      run:          nil,
      request_stop: nil,
      scenario_run: nil
    )
  end

  before do
    # Reset the in-process registry between examples so state doesn't bleed.
    ScenarioRunRegistry.release(device.id)
    allow(ScenarioRunner).to receive(:new).and_return(runner_double)
  end

  after do
    ScenarioRunRegistry.release(device.id)
  end

  # ──────────────────────────────────────────────────────────────────────────
  # #subscribed
  # ──────────────────────────────────────────────────────────────────────────
  describe "#subscribed" do
    it "rejects the subscription when current_user is nil" do
      stub_connection current_user: nil, target_device: device
      allow(Rails.logger).to receive(:warn)
      subscribe
      expect(subscription).to be_rejected
    end

    it "rejects the subscription when target_device is nil" do
      stub_connection current_user: owner, target_device: nil
      allow(Rails.logger).to receive(:warn)
      subscribe
      expect(subscription).to be_rejected
    end

    it "accepts the subscription for the device owner and streams from scenario_run_<user>_to_<device>" do
      stub_connection current_user: owner, target_device: device
      subscribe
      expect(subscription).to be_confirmed
      expect(subscription).to have_stream_for("scenario_run_#{owner.id}_to_#{device.id}")
    end

    it "accepts the subscription for a DeviceShare recipient" do
      create(:device_share, device: device, user: recipient)
      stub_connection current_user: recipient, target_device: device
      subscribe
      expect(subscription).to be_confirmed
      expect(subscription).to have_stream_for("scenario_run_#{recipient.id}_to_#{device.id}")
    end

    it "rejects a non-owner with no DeviceShare" do
      stub_connection current_user: stranger, target_device: device
      expect(Rails.logger).to receive(:warn).with(/Rejecting subscription/).at_least(:once)
      subscribe
      expect(subscription).to be_rejected
    end
  end

  # ──────────────────────────────────────────────────────────────────────────
  # #start_run — visibility scope
  # ──────────────────────────────────────────────────────────────────────────
  describe "#start_run visibility scope" do
    it "transmits not_found when the scenario is not visible to the current user" do
      # Stranger owns a separate device of their own, has access via no share to anyone else.
      stranger_device = create(:device, user: stranger)
      stub_connection current_user: stranger, target_device: stranger_device
      subscribe

      transmitted = []
      allow(subscription).to receive(:transmit) { |payload| transmitted << payload }

      # `scenario` is owned by `owner`; stranger should NOT see it.
      expect do
        perform :start_run, "scenario_id" => scenario.id
      end.not_to change(ScenarioRun, :count)

      err = transmitted.find { |t| t[:type] == "error" }
      expect(err).not_to be_nil
      expect(err[:message]).to eq("not_found")
    end

    it "transmits invalid_scenario_id when scenario_id is blank" do
      stub_connection current_user: owner, target_device: device
      subscribe

      transmitted = []
      allow(subscription).to receive(:transmit) { |payload| transmitted << payload }

      expect do
        perform :start_run, "scenario_id" => ""
      end.not_to change(ScenarioRun, :count)

      err = transmitted.find { |t| t[:type] == "error" }
      expect(err).not_to be_nil
      expect(err[:message]).to eq("invalid_scenario_id")
    end
  end

  describe "#start_run access_terminal gate (Task 6)" do
    let(:shared_scenario) do
      Scenario.create!(
        user: owner,
        name: "Shared scenario",
        command_steps: [ step_attrs ],
        is_shared: true,
        pinned_device_id: device.id
      )
    end

    it "denies a recipient whose share lacks access_terminal" do
      pg = create(:permissions_group, user: owner, access_terminal: false)
      create(:device_share, user: recipient, device: device, permissions_group: pg)
      stub_connection current_user: recipient, target_device: device
      subscribe

      transmitted = []
      allow(subscription).to receive(:transmit) { |p| transmitted << p }

      expect do
        perform :start_run, "scenario_id" => shared_scenario.id
      end.not_to change(ScenarioRun, :count)

      err = transmitted.find { |t| t[:type] == "error" }
      expect(err).not_to be_nil
      expect(err[:message]).to eq("permission_denied")
      expect(ScenarioRunner).not_to have_received(:new)
    end

    it "allows a recipient whose share grants access_terminal" do
      pg = create(:permissions_group, user: owner, access_terminal: true)
      create(:device_share, user: recipient, device: device, permissions_group: pg)
      stub_connection current_user: recipient, target_device: device
      subscribe

      expect do
        perform :start_run, "scenario_id" => shared_scenario.id
      end.to change(ScenarioRun, :count).by(1)
      subscription.instance_variable_get(:@runner_thread)&.join(1.0)
    end

    it "allows the owner regardless of share state" do
      stub_connection current_user: owner, target_device: device
      subscribe
      expect do
        perform :start_run, "scenario_id" => shared_scenario.id
      end.to change(ScenarioRun, :count).by(1)
      subscription.instance_variable_get(:@runner_thread)&.join(1.0)
    end
  end

  # ──────────────────────────────────────────────────────────────────────────
  # #start_run — happy path
  # ──────────────────────────────────────────────────────────────────────────
  describe "#start_run happy path" do
    before do
      stub_connection current_user: owner, target_device: device
      subscribe
    end

    it "creates a running scenario_run, registers the slot, and spawns ScenarioRunner" do
      expect do
        perform :start_run, "scenario_id" => scenario.id
      end.to change(ScenarioRun, :count).by(1)

      run = ScenarioRun.where(scenario_id: scenario.id, device_id: device.id).order(:created_at).last
      expect(run.status).to eq("running")
      expect(run.scenario_name_snapshot).to eq(scenario.name)
      expect(run.step_count).to eq(scenario.command_steps.length)
      expect(ScenarioRunRegistry.registered?(device.id)).to be(true)
      expect(ScenarioRunner).to have_received(:new).once.with(
        hash_including(user: owner, device: device, scenario: scenario)
      )

      # Let the runner thread (which just calls our stubbed `runner_double.run`)
      # unwind so it doesn't leak across examples.
      subscription.instance_variable_get(:@runner_thread)&.join(1.0)
    end
  end

  # ──────────────────────────────────────────────────────────────────────────
  # #start_run — single-in-flight tier 1 (in-memory registry + DB row)
  # ──────────────────────────────────────────────────────────────────────────
  describe "#start_run single-in-flight tier 1 (in-memory registry)" do
    before do
      stub_connection current_user: owner, target_device: device
      subscribe
    end

    it "rejects with run_in_progress when registry slot AND running DB row both exist" do
      existing_run = ScenarioRun.create!(
        user_id:                owner.id,
        device_id:              device.id,
        scenario_id:            scenario.id,
        scenario_name_snapshot: scenario.name,
        step_count:             scenario.command_steps.length,
        started_at:             Time.current,
        status:                 "running"
      )
      ScenarioRunRegistry.register(
        device.id,
        run_id: existing_run.id,
        user_id: owner.id
      )

      transmitted = []
      allow(subscription).to receive(:transmit) { |payload| transmitted << payload }

      expect do
        perform :start_run, "scenario_id" => scenario.id
      end.not_to change(ScenarioRun, :count)

      err = transmitted.find { |t| t[:type] == "error" }
      expect(err).not_to be_nil
      expect(err[:message]).to eq("run_in_progress")
      expect(ScenarioRunner).not_to have_received(:new)
    end
  end

  # ──────────────────────────────────────────────────────────────────────────
  # #start_run — single-in-flight tier 2 (DB unique partial index race)
  # ──────────────────────────────────────────────────────────────────────────
  describe "#start_run single-in-flight tier 2 (DB RecordNotUnique)" do
    before do
      stub_connection current_user: owner, target_device: device
      subscribe
    end

    it "rejects with run_in_progress when DB has a running row but registry is empty" do
      # Pre-create a running row WITHOUT registering the in-memory slot. This
      # is the cross-process race path: another Puma worker won the registry
      # but its in-process Concurrent::Map is invisible to us. The DB unique
      # partial index is the second tier of defense.
      ScenarioRun.create!(
        user_id:                owner.id,
        device_id:              device.id,
        scenario_id:            scenario.id,
        scenario_name_snapshot: scenario.name,
        step_count:             scenario.command_steps.length,
        started_at:             Time.current,
        status:                 "running"
      )

      transmitted = []
      allow(subscription).to receive(:transmit) { |payload| transmitted << payload }

      starting_count = ScenarioRun.where(device_id: device.id).count
      perform :start_run, "scenario_id" => scenario.id
      ending_count = ScenarioRun.where(device_id: device.id).count

      expect(ending_count).to eq(starting_count)
      err = transmitted.find { |t| t[:type] == "error" }
      expect(err).not_to be_nil
      expect(err[:message]).to eq("run_in_progress")
      expect(ScenarioRunner).not_to have_received(:new)
    end
  end

  # ──────────────────────────────────────────────────────────────────────────
  # #start_run — stale registry slot (Pitfall 1 cross-check)
  # ──────────────────────────────────────────────────────────────────────────
  describe "#start_run stale registry slot (post-reaper Pitfall 1)" do
    before do
      stub_connection current_user: owner, target_device: device
      subscribe
    end

    it "force-releases the stale slot and proceeds when no running DB row exists" do
      # Registry says occupied, but the DB has no running row — this is the
      # post-reaper / process-restart state described in RESEARCH Pitfall 1.
      ScenarioRunRegistry.register(
        device.id,
        run_id: SecureRandom.uuid,
        user_id: owner.id
      )
      expect(ScenarioRunRegistry.registered?(device.id)).to be(true)

      expect do
        perform :start_run, "scenario_id" => scenario.id
      end.to change(ScenarioRun, :count).by(1)

      run = ScenarioRun.where(scenario_id: scenario.id, device_id: device.id, status: "running").order(:created_at).last
      expect(run).not_to be_nil

      # Slot should now reference the freshly-created run.
      slot = ScenarioRunRegistry.fetch(device.id)
      expect(slot).not_to be_nil
      expect(slot.run_id).to eq(run.id)

      subscription.instance_variable_get(:@runner_thread)&.join(1.0)
    end
  end

  # ──────────────────────────────────────────────────────────────────────────
  # #stop_run
  # ──────────────────────────────────────────────────────────────────────────
  describe "#stop_run" do
    before do
      stub_connection current_user: owner, target_device: device
      subscribe
    end

    it "delegates to the runner's request_stop after start_run has spawned a runner" do
      perform :start_run, "scenario_id" => scenario.id
      subscription.instance_variable_get(:@runner_thread)&.join(1.0)

      expect(runner_double).to receive(:request_stop)
      perform :stop_run
    end

    it "is a silent no-op when called before start_run" do
      expect { perform :stop_run }.not_to raise_error
    end
  end

  # ──────────────────────────────────────────────────────────────────────────
  # #unsubscribed
  # ──────────────────────────────────────────────────────────────────────────
  describe "#unsubscribed" do
    before do
      stub_connection current_user: owner, target_device: device
      subscribe
    end

    it "finalizes the scenario_run row to status=tab_closed when ended_at is still nil" do
      run = ScenarioRun.create!(
        user_id:                owner.id,
        device_id:              device.id,
        scenario_id:            scenario.id,
        scenario_name_snapshot: scenario.name,
        step_count:             scenario.command_steps.length,
        started_at:             Time.current,
        status:                 "running"
      )

      runner = double("ScenarioRunner", scenario_run: run, request_stop: nil)
      subscription.instance_variable_set(:@scenario_runner, runner)
      subscription.instance_variable_set(:@runner_thread, nil)

      unsubscribe

      run.reload
      expect(run.status).to eq("tab_closed")
      expect(run.ended_at).to be_present
    end

    it "is a no-op when the scenario_run row is already finalized" do
      run = ScenarioRun.create!(
        user_id:                owner.id,
        device_id:              device.id,
        scenario_id:            scenario.id,
        scenario_name_snapshot: scenario.name,
        step_count:             scenario.command_steps.length,
        started_at:             1.minute.ago,
        ended_at:               30.seconds.ago,
        status:                 "completed"
      )
      runner = double("ScenarioRunner", scenario_run: run, request_stop: nil)
      subscription.instance_variable_set(:@scenario_runner, runner)
      subscription.instance_variable_set(:@runner_thread, nil)

      unsubscribe

      run.reload
      expect(run.status).to eq("completed")
    end

    it "kills the runner thread and joins for up to 1.0 seconds" do
      fake_thread = instance_double(Thread)
      expect(fake_thread).to receive(:kill)
      expect(fake_thread).to receive(:join).with(1.0).and_return(fake_thread)
      subscription.instance_variable_set(:@runner_thread, fake_thread)
      subscription.instance_variable_set(:@scenario_runner, nil)

      subscription.unsubscribe_from_channel
    end

    it "logs a warn when join times out (thread did not unwind in 1s)" do
      fake_thread = instance_double(Thread)
      allow(fake_thread).to receive(:kill)
      allow(fake_thread).to receive(:join).with(1.0).and_return(nil)
      subscription.instance_variable_set(:@runner_thread, fake_thread)
      subscription.instance_variable_set(:@scenario_runner, nil)
      expect(Rails.logger).to receive(:warn).with(/unsubscribed timeout/)

      subscription.unsubscribe_from_channel
    end

    it "is a no-op when both @runner_thread and @scenario_runner are nil" do
      expect { subscription.unsubscribe_from_channel }.not_to raise_error
    end
  end
end
