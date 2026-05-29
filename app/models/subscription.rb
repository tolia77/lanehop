# frozen_string_literal: true

class Subscription < ApplicationRecord
  STATES = %w[pending active upgrading past_due cancelled expired].freeze

  belongs_to :user
  belongs_to :plan
  belongs_to :scheduled_plan, class_name: "Plan", optional: true
  has_many :subscription_events, dependent: :delete_all

  enum :state, { pending: 0, active: 1, upgrading: 2, past_due: 3, cancelled: 4, expired: 5 }
  attribute :state, default: 0

  validates :state, presence: true
end
