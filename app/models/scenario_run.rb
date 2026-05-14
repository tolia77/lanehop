# frozen_string_literal: true

class ScenarioRun < ApplicationRecord
  STATUSES = %w[running completed failed user_stopped policy_deny tab_closed access_revoked abandoned error].freeze

  belongs_to :user
  belongs_to :device, optional: true
  belongs_to :scenario, optional: true
  has_many :scenario_run_steps, -> { order(:step_index) }, dependent: :destroy

  validates :scenario_name_snapshot, presence: true, length: { maximum: 80 }
  validates :step_count, presence: true, numericality: { greater_than_or_equal_to: 0 }
  validates :status, presence: true, inclusion: { in: STATUSES }
end
