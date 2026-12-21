# frozen_string_literal: true

class Plan < ApplicationRecord
  NAMES = %w[free pro advanced business].freeze

  has_many :users, foreign_key: :plan_id, dependent: :restrict_with_error
  has_many :subscriptions, foreign_key: :plan_id, dependent: :restrict_with_error

  validates :name, presence: true, inclusion: { in: NAMES }, uniqueness: true
  validates :monthly_price,
            presence: true,
            numericality: { greater_than_or_equal_to: 0, only_integer: true }
  validates :currency, presence: true

  # The default tier every new user lands on. Resolved by name, not by a
  # hardcoded UUID, so it survives plan re-seeds across environments.
  def self.free
    find_by(name: "free")
  end

  # Predicate consumed by the checkout guard (free plan has no LiqPay checkout).
  def free?
    name == "free"
  end
end
