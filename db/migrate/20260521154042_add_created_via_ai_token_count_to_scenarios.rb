# frozen_string_literal: true

# Phase 23 / Plan 23-11 — AI-10 token persistence (RESEARCH.md Open Q #1 / Pitfall #8).
#
# Captures the OpenRouter `usage.total_tokens` value at Accept-and-save time on
# the persisted Scenario row so that `ScenarioRunner` can copy it onto
# `scenario_runs.total_ai_gen_tokens` at run start. The column is nullable —
# manually-created scenarios (`created_via_ai: false`) MUST carry NULL here,
# enforced via a `Scenario#before_save` guard that nullifies the value when
# `created_via_ai != true` (T-23-44 mitigation against operator-controlled
# misattribution).
#
# No default, no index — this is audit-trail metadata, not a query key.
class AddCreatedViaAiTokenCountToScenarios < ActiveRecord::Migration[8.0]
  def change
    add_column :scenarios, :created_via_ai_token_count, :integer, null: true
  end
end
