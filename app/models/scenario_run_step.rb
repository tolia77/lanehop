# frozen_string_literal: true

class ScenarioRunStep < ApplicationRecord
  STATUSES = %w[running success failed skipped policy_denied timeout].freeze

  # touch: true makes every per-step write bump scenario_runs.updated_at, so the
  # parent row's updated_at is a REAL liveness signal. ScenarioRunsReaperJob
  # measures ORPHAN_AFTER against it — without the touch, updated_at froze at
  # run creation and a legitimate long run (approaching 20 steps x 15s bridge
  # timeout) could be reaped mid-flight, voiding the RUN-04 single-in-flight
  # guarantee.
  belongs_to :scenario_run, touch: true

  validates :step_index, presence: true, numericality: { greater_than_or_equal_to: 0 }
  validates :binary_snapshot, presence: true, length: { maximum: 128 }
  validates :status, presence: true, inclusion: { in: STATUSES }
  validates :stderr_first_line, length: { maximum: 120 }, allow_nil: true
end
