# frozen_string_literal: true

# SubscriptionSerializer
# ----------------------
# Admin-facing serializer for subscription list and override endpoints.
# Extends SubscriptionStatusSerializer fields with admin-relevant identifiers.
#
# Fields:
#   id             — subscription UUID (admin needs to reference rows by id)
#   user_id        — owner's user UUID
#   state          — current state string
#   plan_name      — plan name string
#   period_start   — subscription start datetime
#   period_end     — next charge / expiry datetime
#   scheduled_plan — pending downgrade plan name (nil if none)
#   price          — monthly price in kopiyky
#   currency       — currency string
#   is_comp        — true when liqpay_token is nil (comp/trial row, no real billing)
#   created_at     — row creation timestamp
class SubscriptionSerializer < ActiveModel::Serializer
  attributes :id, :user_id, :state, :plan_name, :period_start, :period_end,
             :scheduled_plan, :price, :currency, :is_comp, :created_at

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

  def is_comp
    object.liqpay_token.nil?
  end
end
