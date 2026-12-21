# frozen_string_literal: true

require "rails_helper"

RSpec.describe ScenarioRunsCleanupJob do
  let(:user) { create(:user) }

  it "deletes scenario_runs older than 90 days and preserves newer rows" do
    old_run = ScenarioRun.create!(user: user, scenario_name_snapshot: "old", step_count: 1, status: "completed", started_at: 100.days.ago)
    ScenarioRun.where(id: old_run.id).update_all(created_at: 100.days.ago, updated_at: 100.days.ago)
    new_run = ScenarioRun.create!(user: user, scenario_name_snapshot: "new", step_count: 1, status: "completed", started_at: 1.day.ago)

    expect { described_class.new.perform }.to change(ScenarioRun, :count).by(-1)
    expect(ScenarioRun.exists?(old_run.id)).to be(false)
    expect(ScenarioRun.exists?(new_run.id)).to be(true)
  end

  it "cascades child scenario_run_steps via FK on_delete: :cascade" do
    run = ScenarioRun.create!(user: user, scenario_name_snapshot: "old", step_count: 1, status: "completed", started_at: 100.days.ago)
    run.scenario_run_steps.create!(step_index: 0, binary_snapshot: "ls", status: "success")
    ScenarioRun.where(id: run.id).update_all(created_at: 100.days.ago)

    described_class.new.perform
    expect(ScenarioRunStep.where(scenario_run_id: run.id)).to be_empty
  end
end
