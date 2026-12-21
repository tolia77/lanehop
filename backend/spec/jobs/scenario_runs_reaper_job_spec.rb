# frozen_string_literal: true

require "rails_helper"

RSpec.describe ScenarioRunsReaperJob, type: :job do
  let(:user)     { create(:user) }
  let(:device_a) { create(:device, user: user) }
  let(:device_b) { create(:device, user: user) }

  after do
    ScenarioRunRegistry.release(device_a.id)
    ScenarioRunRegistry.release(device_b.id)
  end

  def stale_running_run(device:)
    run = ScenarioRun.create!(
      user: user,
      device: device,
      scenario_name_snapshot: "stale",
      step_count: 3,
      status: "running",
      started_at: 10.minutes.ago
    )
    ScenarioRun.where(id: run.id).update_all(updated_at: 10.minutes.ago)
    run
  end

  def fresh_running_run(device:)
    ScenarioRun.create!(
      user: user,
      device: device,
      scenario_name_snapshot: "fresh",
      step_count: 3,
      status: "running",
      started_at: 30.seconds.ago
    )
  end

  describe "#perform" do
    it "sweeps stale running rows by transitioning them to abandoned" do
      run = stale_running_run(device: device_a)

      swept = described_class.new.perform

      expect(swept).to eq(1)
      run.reload
      expect(run.status).to eq("abandoned")
      expect(run.ended_at).to be_present
      expect(run.ended_at).to be_within(5.seconds).of(Time.current)
    end

    it "skips fresh running rows whose updated_at is within the 5-minute window" do
      run = fresh_running_run(device: device_a)

      swept = described_class.new.perform

      expect(swept).to eq(0)
      run.reload
      expect(run.status).to eq("running")
      expect(run.ended_at).to be_nil
    end

    it "skips already-terminal rows even when they are older than the threshold" do
      run = ScenarioRun.create!(
        user: user,
        device: device_a,
        scenario_name_snapshot: "completed",
        step_count: 1,
        status: "completed",
        started_at: 10.minutes.ago,
        ended_at: 9.minutes.ago
      )
      ScenarioRun.where(id: run.id).update_all(updated_at: 10.minutes.ago)

      swept = described_class.new.perform

      expect(swept).to eq(0)
      expect(run.reload.status).to eq("completed")
    end

    it "is idempotent on consecutive runs" do
      stale_running_run(device: device_a)

      first  = described_class.new.perform
      second = described_class.new.perform

      expect(first).to eq(1)
      expect(second).to eq(0)
    end

    it "releases the DB unique-partial-index slot after sweep so a new running row can start" do
      stale_running_run(device: device_a)
      expect(ScenarioRun.exists?(device_id: device_a.id, status: "running")).to be(true)

      described_class.new.perform

      expect(ScenarioRun.exists?(device_id: device_a.id, status: "running")).to be(false)

      # Fresh running row for the same device now succeeds — no RecordNotUnique.
      expect {
        ScenarioRun.create!(
          user: user,
          device: device_a,
          scenario_name_snapshot: "post-reap",
          step_count: 1,
          status: "running",
          started_at: Time.current
        )
      }.not_to raise_error
    end

    it "calls ScenarioRunRegistry.release for each swept device" do
      stale_running_run(device: device_a)
      ScenarioRunRegistry.register(device_a.id, run_id: SecureRandom.uuid, user_id: user.id)
      expect(ScenarioRunRegistry.registered?(device_a.id)).to be(true)

      described_class.new.perform

      expect(ScenarioRunRegistry.registered?(device_a.id)).to be(false)
    end

    it "sweeps multiple stale rows on different devices in one pass" do
      stale_running_run(device: device_a)
      stale_running_run(device: device_b)

      swept = described_class.new.perform

      expect(swept).to eq(2)
      expect(ScenarioRun.where(status: "running")).to be_empty
    end

    it "returns 0 when no rows match" do
      expect(described_class.new.perform).to eq(0)
    end
  end

  describe "ORPHAN_AFTER constant" do
    it "is set to 5.minutes" do
      expect(described_class::ORPHAN_AFTER).to eq(5.minutes)
    end
  end
end
