# frozen_string_literal: true

# SubscriptionStatusSerializer
# ----------------------------
# D-16 stable contract for the subscription status endpoint.
# Consumed by the frontend polling endpoint (D-15) and Phase 33 management UI.
#
# Fields:
#   state          — current subscription state string (e.g. "pending", "active")
#   plan_name      — name of the current plan (e.g. "pro")
#   period_end     — datetime of next charge / expiry
#   scheduled_plan — name of the pending downgrade target plan (if any)
#   price          — monthly price in kopiyky (integer minor-units)
#   currency       — currency string (e.g. "UAH")
class SubscriptionStatusSerializer < ActiveModel::Serializer
  attributes :state, :plan_name, :period_end, :scheduled_plan, :price, :currency

  def plan_name
    object.plan&.name
  end

  def scheduled_plan
    object.scheduled_plan&.name
  end

  def price
    object.plan&.monthly_price
  end

  def currency
    object.plan&.currency
  end
end
