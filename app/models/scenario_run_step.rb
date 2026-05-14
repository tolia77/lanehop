# frozen_string_literal: true

class ScenarioRunStep < ApplicationRecord
  STATUSES = %w[running success failed skipped policy_denied timeout].freeze

  belongs_to :scenario_run

  validates :step_index, presence: true, numericality: { greater_than_or_equal_to: 0 }
  validates :binary_snapshot, presence: true, length: { maximum: 128 }
  validates :status, presence: true, inclusion: { in: STATUSES }
  validates :stderr_first_line, length: { maximum: 120 }, allow_nil: true
end
