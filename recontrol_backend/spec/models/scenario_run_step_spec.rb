# frozen_string_literal: true

require "rails_helper"

RSpec.describe ScenarioRunStep, type: :model do
  let(:user) { create(:user) }
  let(:device) { create(:device, user: user) }
  let(:run) do
    ScenarioRun.create!(
      user:                   user,
      device:                 device,
      scenario_name_snapshot: "diag",
      step_count:             1,
      status:                 "running"
    )
  end

  def base_attrs(overrides = {})
    {
      scenario_run:    run,
      step_index:      0,
      binary_snapshot: "ls",
      status:          "running"
    }.merge(overrides)
  end

  describe "validations" do
    it "is valid with required attributes" do
      expect(described_class.new(base_attrs)).to be_valid
    end

    it "requires binary_snapshot" do
      step = described_class.new(base_attrs(binary_snapshot: nil))
      expect(step).not_to be_valid
      expect(step.errors[:binary_snapshot]).to be_present
    end

    it "rejects an unknown status" do
      step = described_class.new(base_attrs(status: "wat"))
      expect(step).not_to be_valid
      expect(step.errors[:status]).to be_present
    end

    it "accepts every value in STATUSES" do
      described_class::STATUSES.each_with_index do |s, idx|
        step = described_class.new(base_attrs(status: s, step_index: idx))
        expect(step).to be_valid, -> { "status=#{s} errors=#{step.errors.full_messages}" }
      end
    end

    it "rejects stderr_first_line longer than 120 chars" do
      step = described_class.new(base_attrs(stderr_first_line: "x" * 121))
      expect(step).not_to be_valid
      expect(step.errors[:stderr_first_line]).to be_present
    end

    it "accepts stderr_first_line at exactly 120 chars" do
      step = described_class.new(base_attrs(stderr_first_line: "x" * 120))
      expect(step).to be_valid
    end
  end

  describe "belongs_to :scenario_run, touch: true" do
    include ActiveSupport::Testing::TimeHelpers

    it "bumps the parent scenario_run updated_at when a step is created" do
      # Record updated_at at the point the run exists, then travel forward
      # so the DB timestamp on the touch is observably newer.
      original_updated_at = run.updated_at

      travel 10.seconds do
        described_class.create!(base_attrs(step_index: 1))
        run.reload
        expect(run.updated_at).to be > original_updated_at
      end
    end

    it "bumps the parent scenario_run updated_at when a step is updated" do
      step = described_class.create!(base_attrs(step_index: 2))
      original_updated_at = run.reload.updated_at

      travel 10.seconds do
        step.update!(status: "success")
        run.reload
        expect(run.updated_at).to be > original_updated_at
      end
    end
  end
end
