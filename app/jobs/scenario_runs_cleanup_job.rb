# frozen_string_literal: true

# AUDIT-06: deletes scenario_runs older than 90 days. Mirrors AiUsagesCleanupJob
# cadence (v1.4 precedent). scenario_run_steps cascade via FK on_delete: :cascade.
class ScenarioRunsCleanupJob < ApplicationJob
  queue_as :default

  CUTOFF = 90.days

  def perform
    ScenarioRun.where("created_at < ?", CUTOFF.ago).delete_all
  end
end
