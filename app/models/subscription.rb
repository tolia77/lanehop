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

  # Transitions to active from any prior state (pending→active on first subscribe,
  # or past_due→active on recurring-success recovery). Sets token + period fields.
  def activate!(token:, period_start:, period_end:)
    update!(
      state:        :active,
      liqpay_token: token,
      period_start: period_start,
      period_end:   period_end
    )
  end

  # Transitions to past_due (active→past_due on payment failure).
  def mark_past_due!
    update!(state: :past_due)
  end

  # Transitions to cancelled (from active or upgrading).
  def cancel!
    update!(state: :cancelled)
  end

  # Transitions to upgrading (active→upgrading before a plan change).
  # Used by the upgrade orchestration (Plan 06) to guard against mid-upgrade Free revert.
  def mark_upgrading!
    update!(state: :upgrading)
  end

  # Transitions to expired (used by the period-end reconciliation job, Phase 32).
  def expire!
    update!(state: :expired)
  end

  # Updates period_end only; state is left unchanged (active row stays active).
  # Only for recurring-success on an already-active row (D-10).
  # Do NOT call this on a past_due row — use activate! instead to recover state.
  def extend_period!(period_end:)
    update!(period_end: period_end)
  end
end
