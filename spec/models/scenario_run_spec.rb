# frozen_string_literal: true

require "rails_helper"

RSpec.describe ScenarioRun, type: :model do
  let(:user) { create(:user) }
  let(:device) { create(:device, user: user) }

  def base_attrs(overrides = {})
    {
      user:                   user,
      device:                 device,
      scenario_name_snapshot: "diag",
      step_count:             1,
      status:                 "running"
    }.merge(overrides)
  end

  describe "validations" do
    it "is valid with required attributes" do
      run = described_class.new(base_attrs)
      expect(run).to be_valid
    end

    it "rejects an unknown status" do
      run = described_class.new(base_attrs(status: "exploded"))
      expect(run).not_to be_valid
      expect(run.errors[:status]).to be_present
    end

    it "accepts every value in STATUSES" do
      described_class::STATUSES.each do |s|
        run = described_class.new(base_attrs(status: s))
        expect(run).to be_valid, -> { "status=#{s} errors=#{run.errors.full_messages}" }
      end
    end
  end

  describe "associations and cascade" do
    it "destroys its scenario_run_steps via dependent: :destroy (cascade)" do
      run = described_class.create!(base_attrs(status: "completed"))
      run.scenario_run_steps.create!(
        step_index:      0,
        binary_snapshot: "ls",
        status:          "success"
      )
      expect { run.destroy }.to change(ScenarioRunStep, :count).by(-1)
    end

    it "nullifies scenario_id when the parent Scenario is destroyed (dependent: :nullify)" do
      scenario = Scenario.create!(
        user: user,
        name: "to-be-deleted",
        command_steps: [ { binary: "ls", args: [ "-la" ], cwd: "/tmp" } ]
      )
      run = described_class.create!(base_attrs(
        scenario:               scenario,
        scenario_name_snapshot: scenario.name,
        status:                 "completed"
      ))
      expect { scenario.destroy }.not_to change(described_class, :count)
      run.reload
      expect(run.scenario_id).to be_nil
      # AUDIT-01 / LIB-06: snapshot preserved across hard-delete of parent
      expect(run.scenario_name_snapshot).to eq("to-be-deleted")
    end
  end
end
