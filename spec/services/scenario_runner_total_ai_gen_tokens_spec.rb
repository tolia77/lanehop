# frozen_string_literal: true

# Phase 23 / Plan 23-11 (AI-10) — ScenarioRunner stamps
# `scenario_runs.total_ai_gen_tokens` from `scenarios.created_via_ai_token_count`
# at run start when (and only when) the scenario originated from an AI draft.
#
# Spec idiom mirrors `spec/services/scenario_runner_spec.rb`: real Scenario +
# ScenarioRun rows, ActionCable broadcasts captured, CommandBridge.dispatch
# stubbed so the runner can exercise the full happy path without a live
# desktop. We only assert on `scenario_run.reload.total_ai_gen_tokens` after
# `runner.run` returns — the stamp must persist through the runner's terminal
# `update!` and survive the ensure block's finalization.

require "rails_helper"

RSpec.describe ScenarioRunner, "AI-10 total_ai_gen_tokens stamp" do
  let(:owner)  { create(:user) }
  let(:device) { create(:device, user: owner, platform_name: "linux") }

  def make_scenario(**attrs)
    Scenario.create!(
      {
        user:          owner,
        name:          "ai-stamp-#{SecureRandom.hex(4)}",
        command_steps: [ { binary: "ls", args: [ "-la" ], cwd: "/tmp" } ]
      }.merge(attrs)
    )
  end

  def make_run(scenario)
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

  def success_result
    { stdout: "ok", stderr: "", exit: 0, elapsed_seconds: 0.01 }
  end

  before do
    allow(ActionCable.server).to receive(:broadcast)
    allow(CommandBridge).to receive(:dispatch).and_return(success_result)
  end

  it "stamps total_ai_gen_tokens from created_via_ai_token_count when scenario is AI-originated" do
    scenario = make_scenario(created_via_ai: true, created_via_ai_token_count: 5000)
    scenario_run = make_run(scenario)

    described_class.new(user: owner, device: device, scenario: scenario, scenario_run: scenario_run).run

    scenario_run.reload
    expect(scenario_run.total_ai_gen_tokens).to eq(5000)
  end

  it "leaves total_ai_gen_tokens NULL when scenario is not AI-originated" do
    scenario = make_scenario(created_via_ai: false)
    scenario_run = make_run(scenario)

    described_class.new(user: owner, device: device, scenario: scenario, scenario_run: scenario_run).run

    scenario_run.reload
    expect(scenario_run.total_ai_gen_tokens).to be_nil
  end

  it "leaves total_ai_gen_tokens NULL when AI scenario has no captured token_count (graceful)" do
    scenario = make_scenario(created_via_ai: true, created_via_ai_token_count: nil)
    scenario_run = make_run(scenario)

    described_class.new(user: owner, device: device, scenario: scenario, scenario_run: scenario_run).run

    scenario_run.reload
    expect(scenario_run.total_ai_gen_tokens).to be_nil
  end
end
