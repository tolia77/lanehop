# frozen_string_literal: true

# SubscriptionsController
# -----------------------
# JWT-authenticated endpoints for subscription management.
#
# Actions in this plan (31-04):
#   POST /subscriptions/checkout  — creates a pending subscription row + returns signed LiqPay blob (PAY-01)
#   GET  /subscriptions/status    — returns the D-16 contract for frontend polling (D-15)
#
# Plan 31-05 appends cancel + upgrade-downgrade to this controller (see routes.rb marker).
class SubscriptionsController < ApplicationController
  before_action :authenticate_user!

  # POST /subscriptions/checkout
  #
  # Guards (in order):
  #   1. LiqPay keys must be configured (ENV guard — mirrors TurnCredentialsController)
  #   2. Plan must not be free (free has no checkout)
  #   3. Creates a NEW pending subscriptions row (D-08/D-09)
  #   4. Sets liqpay_order_id = subscription.id (server-generated — T-31-15)
  #   5. Returns {data, signature, action_url} — private key NEVER in response (PAY-01 / T-31-17)
  #
  # IMPORTANT: This action never sets state to active and never writes current_user.plan_id.
  # The webhook is the sole activation path (success criterion 2 / T-31-14).
  def checkout
    if ENV["LIQPAY_PUBLIC_KEY"].blank?
      Rails.logger.error "[LiqPay] LIQPAY_PUBLIC_KEY env var missing"
      render json: { error: "LiqPay not configured" }, status: :service_unavailable
      return
    end

    plan = Plan.find(params.require(:plan_id))

    if plan.free?
      render json: { error: "Free plan has no checkout" }, status: :unprocessable_entity
      return
    end

    # Create the pending subscription row before signing (D-09).
    subscription = current_user.subscriptions.create!(plan: plan, state: :pending)

    # Use the subscription UUID as the LiqPay order_id (Claude's Discretion / D-09).
    # Must be set before the blob is signed so the webhook can correlate the callback.
    subscription.update!(liqpay_order_id: subscription.id)

    amount_uah = plan.monthly_price / 100.0

    checkout_data = LiqPayClient.new.checkout_params(
      "action"                => "subscribe",
      "amount"                => format("%.2f", amount_uah),
      "currency"              => "UAH",
      "description"           => "ReControl #{plan.name.capitalize} — monthly",
      "order_id"              => subscription.id,
      "subscribe_date_start"  => Time.current.iso8601,
      "subscribe_periodicity" => "month",
      "result_url"            => params[:result_url],
      "server_url"            => liqpay_callback_url
    )

    render json: checkout_data, status: :ok
  end

  # GET /subscriptions/status
  #
  # Returns the D-16 contract for the current user's most relevant subscription.
  # Selection: most recently created subscription (covers the common single-subscription case;
  # an active row created last is the representative row).
  #
  # If no subscription exists: returns 404 with a stable error body.
  # The frontend polls this endpoint after the LiqPay redirect until state == "active".
  def status
    subscription = current_user.subscriptions.order(created_at: :desc).first

    if subscription.nil?
      render json: { error: "No subscription found" }, status: :not_found
      return
    end

    render json: subscription, serializer: SubscriptionStatusSerializer, status: :ok
  end
end
