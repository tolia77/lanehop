# frozen_string_literal: true

module PlanLimitRenderable
  extend ActiveSupport::Concern

  AI_DAILY_LIMITS = %w[ai_token_limit ai_draft_limit].freeze

  # Maps limit_name (wire name) to the Entitlements struct field.
  LIMIT_FIELD = {
    "device_limit"   => :device_limit,
    "scenario_limit" => :scenario_limit,
    "ai_token_limit" => :ai_daily_token_limit,
    "ai_draft_limit" => :ai_draft_daily_limit
    # Boolean gates (device_sharing, ai_access) have no numeric field — limit is nil.
  }.freeze

  private

  # Renders the unified 402 plan_limit_reached envelope (D-01..D-04, ENF-06).
  #
  # Parameters:
  #   limit_name:    String — one of device_limit | scenario_limit | ai_token_limit |
  #                           ai_draft_limit | device_sharing | ai_access
  #   entitlements:  PlanEntitlements::Entitlements — value object from PlanEntitlements.for(user)
  #   current:       Integer — caller-supplied current usage count (or 0 for boolean gates)
  #
  # Envelope shape (D-03):
  #   { error:, limit_name:, limit:, current:, plan_name: } + reset_at only for AI daily limits
  # HTTP status: 402 Payment Required (D-02)
  # No human message key (D-04) — i18n lives in the frontend.
  def render_plan_limit_reached(limit_name:, entitlements:, current:)
    field = LIMIT_FIELD[limit_name]
    raw_limit = field ? entitlements.public_send(field) : nil

    # Float::INFINITY → nil (D-11 / D-03): unlimited dimensions never trip this
    # error in practice, but coerce defensively for serialisation safety.
    limit = (raw_limit.is_a?(Float) && raw_limit.infinite?) ? nil : raw_limit

    details = {
      limit_name: limit_name,
      limit:      limit,
      current:    current,
      plan_name:  current_user.plan.name
    }

    # reset_at is present ONLY on AI daily dimensions (D-03).
    if AI_DAILY_LIMITS.include?(limit_name)
      details[:reset_at] = Date.current.next_day.beginning_of_day.iso8601
    end

    render_error("plan_limit_reached", "Plan limit reached: #{limit_name}",
                 details: details, status: :payment_required)
  end
end
