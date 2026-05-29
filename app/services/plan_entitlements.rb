# frozen_string_literal: true

# PlanEntitlements
# ----------------
# Single authoritative source for per-tier plan limits (PLAN-01, PLAN-03).
#
# Stateless module_function service. Single public entry point:
#   PlanEntitlements.for(user) #=> Entitlements
#
# Entitlements struct fields:
#   - device_limit          :: Integer | Float::INFINITY
#   - ai_daily_token_limit  :: Integer | Float::INFINITY
#   - scenario_limit        :: Integer | Float::INFINITY
#   - ai_draft_daily_limit  :: Integer | Float::INFINITY
#   - device_sharing        :: Boolean
#   - ai_access             :: Boolean
#
# Unlimited numeric dimensions are encoded as Float::INFINITY (D-11).
# Comparison expressions like `count >= limit` work without special-casing.
# Caveat for Phase 33: Float::INFINITY serialises to JSON as `null` — the
# frontend usage indicators must handle the unlimited case at the API edge.
module PlanEntitlements
  module_function

  Entitlements = Struct.new(
    :device_limit,
    :ai_daily_token_limit,
    :scenario_limit,
    :ai_draft_daily_limit,
    :device_sharing,
    :ai_access,
    keyword_init: true
  )

  INF = Float::INFINITY

  # Per-tier limit catalog (D-05 through D-11).
  # PLAN_LIMITS and each nested hash are frozen to prevent runtime mutation
  # (T-29-06 — Tampering mitigation).
  PLAN_LIMITS = {
    "free" => {
      device_limit:         2,
      scenario_limit:       3,
      ai_daily_token_limit: 2_000,
      ai_draft_daily_limit: 0,
      device_sharing:       false,
      ai_access:            true
    }.freeze,
    "pro" => {
      device_limit:         10,
      scenario_limit:       25,
      ai_daily_token_limit: 10_000,
      ai_draft_daily_limit: 30,
      device_sharing:       true,
      ai_access:            true
    }.freeze,
    "advanced" => {
      device_limit:         50,
      scenario_limit:       INF,
      ai_daily_token_limit: 50_000,
      ai_draft_daily_limit: 30,
      device_sharing:       true,
      ai_access:            true
    }.freeze,
    "business" => {
      device_limit:         INF,
      scenario_limit:       INF,
      ai_daily_token_limit: 200_000,
      ai_draft_daily_limit: 100,
      device_sharing:       true,
      ai_access:            true
    }.freeze
  }.freeze

  # Truly-unlimited entitlements for admin users (D-04).
  # A superset of Business — NOT Business-equivalent.
  ADMIN_ENTITLEMENTS = Entitlements.new(
    device_limit:         INF,
    ai_daily_token_limit: INF,
    scenario_limit:       INF,
    ai_draft_daily_limit: INF,
    device_sharing:       true,
    ai_access:            true
  ).freeze

  # Returns an Entitlements value object for the given user.
  #
  # Admin short-circuit (D-04 / T-29-05): the unlimited branch reads
  # user.admin? which derives from the role enum (server-controlled, not a
  # request param). user.plan.name cannot influence the admin branch.
  #
  # Raises KeyError for an unknown plan name (T-29-07 — accepted risk; a bad
  # plan row is a data bug and should surface loudly, not grant nil limits).
  def for(user)
    return ADMIN_ENTITLEMENTS if user.admin?

    attrs = PLAN_LIMITS.fetch(user.plan.name)
    Entitlements.new(**attrs).freeze
  end
end
