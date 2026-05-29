# frozen_string_literal: true

# SubscriptionsController
# -----------------------
# JWT-authenticated endpoints for subscription management.
#
# Actions (31-04):
#   POST   /subscriptions/checkout          — creates a pending row + returns signed LiqPay blob (PAY-01)
#   GET    /subscriptions/status            — returns the D-16 contract for frontend polling (D-15)
#
# Actions (31-05):
#   DELETE /subscriptions/cancel            — calls LiqPay unsubscribe; plan retained until period end (PAY-05)
#   POST   /subscriptions/upgrade-downgrade — upgrade (immediate, upgrading guard) or downgrade (deferred, scheduled_plan) (PAY-06)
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

  # DELETE /subscriptions/cancel (PAY-05)
  #
  # Stops future LiqPay charges by calling the LiqPay unsubscribe API.
  # The user's plan is NOT immediately reverted to Free; the Phase 32 period-end job
  # reverts the plan when the period expires (D-11 / terminal-at-period-end).
  #
  # Ownership is enforced by resolving the subscription via current_user.subscriptions —
  # a subscription belonging to another user is never in scope (T-31-18).
  #
  # State transition: cancel! is called ONLY after a successful API call.
  # A Faraday::Error leaves the row untouched and returns 502 (T-31-20).
  def cancel
    subscription = set_active_subscription
    return unless subscription

    begin
      LiqPayClient.new.api_call("unsubscribe", "order_id" => subscription.liqpay_order_id)
    rescue Faraday::Error => e
      Rails.logger.error "[LiqPay] unsubscribe API error: #{e.class}: #{e.message}"
      render json: { error: "LiqPay unreachable" }, status: :bad_gateway
      return
    end

    subscription.cancel!
    render json: { status: "cancellation_requested" }, status: :ok
  end

  # POST /subscriptions/upgrade-downgrade (PAY-06)
  #
  # Upgrade (target price > current): immediate.
  #   1. mark_upgrading! BEFORE api_call (D-13 / anti-race-condition linchpin).
  #   2. Call LiqPay unsubscribe on the old row.
  #   3. Create a new pending subscription for the target plan and return the checkout blob.
  #   On Faraday failure: explicitly restore to active via activate! (committed-before-HTTP;
  #   cannot rely on transaction rollback — T-31-20).
  #
  # Downgrade (target price < current, or target == free): deferred at period end (D-11/D-14).
  #   1. Set scheduled_plan_id to the target plan (D-14).
  #   2. Call LiqPay unsubscribe.
  #   3. Return downgrade_scheduled; user.plan and subscription serving tier unchanged.
  #   On Faraday failure: explicitly revert scheduled_plan to nil (T-31-20).
  #
  # Ownership enforced via set_active_subscription (T-31-18).
  def upgrade_downgrade
    subscription = set_active_subscription
    return unless subscription

    target = Plan.find(params.require(:plan_id))

    if target.id == subscription.plan_id
      render json: { error: "Already on this plan" }, status: :unprocessable_entity
      return
    end

    if target.monthly_price > subscription.plan.monthly_price
      perform_upgrade(subscription, target)
    else
      # target.monthly_price <= subscription.plan.monthly_price — downgrade (or downgrade-to-free)
      # D-14: treat target == free as a downgrade via scheduled_plan (not a cancel).
      perform_downgrade(subscription, target)
    end
  end

  private

  # Resolves the current_user's cancellable (active or past_due) subscription.
  # Scoped entirely to current_user — cross-user access is impossible by construction (T-31-18).
  # Returns nil and renders 404 if no qualifying subscription exists.
  def set_active_subscription
    subscription = current_user.subscriptions
                               .where(state: [ :active, :past_due ])
                               .order(created_at: :desc)
                               .first

    if subscription.nil?
      render json: { error: "No active subscription" }, status: :not_found
      return nil
    end

    subscription
  end

  # UPGRADE: immediate (D-11/D-12).
  # Critical invariant: mark_upgrading! BEFORE api_call (D-13).
  # On Faraday failure: activate! restores the row to active explicitly (T-31-20).
  def perform_upgrade(subscription, target)
    # D-13 / T-31-19: set upgrading state BEFORE the unsubscribe API call so that
    # the incoming unsubscribe callback (ProcessLiqPayCallback#handle_unsubscribe) sees
    # the upgrading state and does NOT revert user.plan_id to Free.
    subscription.mark_upgrading!

    begin
      LiqPayClient.new.api_call("unsubscribe", "order_id" => subscription.liqpay_order_id)
    rescue Faraday::Error => e
      Rails.logger.error "[LiqPay] upgrade unsubscribe error: #{e.class}: #{e.message}"
      # mark_upgrading! committed to the DB BEFORE the HTTP call; a DB transaction wrapping
      # both cannot undo a committed state after an out-of-transaction HTTP failure.
      # Explicitly restore via activate! (reuses existing transition — T-31-20).
      subscription.activate!(
        token:        subscription.liqpay_token,
        period_start: subscription.period_start,
        period_end:   subscription.period_end
      )
      render json: { error: "LiqPay unreachable" }, status: :bad_gateway
      return
    end

    # Create a new pending subscription for the target plan (D-08/D-09).
    new_sub = current_user.subscriptions.create!(plan: target, state: :pending)
    new_sub.update!(liqpay_order_id: new_sub.id)

    amount_uah = target.monthly_price / 100.0

    checkout_data = LiqPayClient.new.checkout_params(
      "action"                => "subscribe",
      "amount"                => format("%.2f", amount_uah),
      "currency"              => "UAH",
      "description"           => "ReControl #{target.name.capitalize} — monthly",
      "order_id"              => new_sub.id,
      "subscribe_date_start"  => Time.current.iso8601,
      "subscribe_periodicity" => "month",
      "result_url"            => params[:result_url],
      "server_url"            => liqpay_callback_url
    )

    render json: checkout_data, status: :ok
  end

  # DOWNGRADE: deferred to period end (D-11/D-14).
  # Sets scheduled_plan_id; unsubscribes; current tier serves until period_end.
  # Phase 32 period-end job applies the swap.
  # target.free? is treated as a downgrade to free via scheduled_plan (not a cancel call).
  # On Faraday failure: explicitly revert scheduled_plan to nil (T-31-20).
  def perform_downgrade(subscription, target)
    # D-14: set the scheduled_plan FK before the API call.
    subscription.update!(scheduled_plan: target)

    begin
      LiqPayClient.new.api_call("unsubscribe", "order_id" => subscription.liqpay_order_id)
    rescue Faraday::Error => e
      Rails.logger.error "[LiqPay] downgrade unsubscribe error: #{e.class}: #{e.message}"
      # scheduled_plan was committed before the HTTP call; cannot rely on transaction rollback.
      # Explicitly revert (T-31-20).
      subscription.update!(scheduled_plan: nil)
      render json: { error: "LiqPay unreachable" }, status: :bad_gateway
      return
    end

    render json: { status: "downgrade_scheduled", scheduled_plan: target.name }, status: :ok
  end
end
