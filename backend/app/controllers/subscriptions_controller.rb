# frozen_string_literal: true

# SubscriptionsController
# JWT-authenticated endpoints for subscription management.
#
# Actions:
#   POST   /subscriptions/checkout          — creates a pending row + returns signed LiqPay blob
#   GET    /subscriptions/status            — returns the subscription status contract for frontend polling
#   DELETE /subscriptions/cancel            — calls LiqPay unsubscribe; plan retained until period end
#   POST   /subscriptions/upgrade-downgrade — upgrade (immediate, upgrading guard) or downgrade (deferred, scheduled_plan)
class SubscriptionsController < ApplicationController
  before_action :authenticate_user!

  # POST /subscriptions/checkout
  #
  # Guards (in order):
  #   1. LiqPay keys must be configured (ENV guard — mirrors TurnCredentialsController)
  #   2. Plan must not be free (free has no checkout)
  #   3. Creates a NEW pending subscriptions row
  #   4. Sets liqpay_order_id = subscription.id (server-generated)
  #   5. Returns {data, signature, action_url} — private key NEVER in response
  #
  # IMPORTANT: This action never sets state to active and never writes current_user.plan_id.
  # The webhook is the sole activation path.
  def checkout
    if ENV["LIQPAY_PUBLIC_KEY"].blank?
      Rails.logger.error "[LiqPay] LIQPAY_PUBLIC_KEY env var missing"
      render_error("service_unavailable", "LiqPay not configured", status: :service_unavailable)
      return
    end

    plan = Plan.find(params.require(:plan_id))

    if plan.free?
      render_error("validation_failed", "Free plan has no checkout", status: :unprocessable_entity)
      return
    end

    subscription = create_pending_subscription!(plan)

    render_success(checkout_blob_for(plan, subscription))
  end

  # GET /subscriptions/status
  #
  # Returns the status contract for the current user's most relevant subscription.
  # Selection: most recently created NON-pending subscription. A pending row is a
  # checkout-in-progress that has not been paid for — it must never be presented as the
  # user's current plan (the webhook is the sole activation path). While only a pending
  # row exists, this returns 404, which the frontend treats as "on Free / no subscription".
  # The return-polling page tolerates that 404 and keeps polling until the webhook flips
  # the row to active, at which point it becomes the representative (non-pending) row.
  #
  # If no non-pending subscription exists: returns 404 with a stable error body.
  def status
    subscription = current_user.subscriptions.where.not(state: :pending).order(created_at: :desc).first

    if subscription.nil?
      render_error("not_found", "No subscription found", status: :not_found)
      return
    end

    render_success(ActiveModelSerializers::SerializableResource.new(subscription, serializer: SubscriptionStatusSerializer).as_json)
  end

  # GET /subscriptions/usage
  #
  # Returns a single flat object with the current user's usage counts and
  # per-resource limits in one call, so the frontend usage bars never duplicate
  # PlanEntitlements::PLAN_LIMITS client-side.
  #
  # All counts are scoped to current_user only — user_id is never accepted as a
  # request param (information disclosure mitigation).
  #
  # Float::INFINITY limits are coerced to nil on the wire.
  def usage
    entitlements = PlanEntitlements.for(current_user)

    render_success({
      devices_used:   current_user.devices.count,
      device_limit:   coerce_limit(entitlements.device_limit),
      scenarios_used: Scenario.where(user_id: current_user.id).count,
      scenario_limit: coerce_limit(entitlements.scenario_limit),
      ai_tokens_used: AiUsage.current_total(current_user),
      ai_token_limit: coerce_limit(entitlements.ai_daily_token_limit),
      ai_drafts_used: AiUsage.current_drafts_count(current_user),
      ai_draft_limit: coerce_limit(entitlements.ai_draft_daily_limit),
      device_sharing: entitlements.device_sharing,
      ai_access:      entitlements.ai_access
    })
  end

  # DELETE /subscriptions/cancel
  #
  # Stops future LiqPay charges by calling the LiqPay unsubscribe API.
  # The user's plan is NOT immediately reverted to Free; the period-end
  # reconciliation job reverts the plan when the period expires.
  #
  # Ownership is enforced by resolving the subscription via current_user.subscriptions —
  # a subscription belonging to another user is never in scope.
  #
  # State transition: cancel! is called ONLY after a successful API call.
  # A Faraday::Error leaves the row untouched and returns 502.
  def cancel
    subscription = set_active_subscription
    return unless subscription

    begin
      CancelSubscriptionService.call(subscription, immediate: false)
    rescue Faraday::Error => e
      Rails.logger.error "[LiqPay] unsubscribe API error: #{e.class}: #{e.message}"
      render_error("upstream_unavailable", "LiqPay unreachable", status: :bad_gateway)
      return
    end

    render_success({ status: "cancellation_requested" })
  end

  # POST /subscriptions/upgrade-downgrade
  #
  # Upgrade (target price > current): immediate.
  #   1. mark_upgrading! BEFORE api_call (anti-race-condition linchpin).
  #   2. Call LiqPay unsubscribe on the old row.
  #   3. Create a new pending subscription for the target plan and return the checkout blob.
  #   On Faraday failure: explicitly restore to active via activate! (committed-before-HTTP;
  #   cannot rely on transaction rollback).
  #
  # Downgrade (target price < current, or target == free): deferred at period end.
  #   1. Set scheduled_plan_id to the target plan.
  #   2. Call LiqPay unsubscribe.
  #   3. Return downgrade_scheduled; user.plan and subscription serving tier unchanged.
  #   On Faraday failure: explicitly revert scheduled_plan to nil.
  #
  # Ownership enforced via set_active_subscription.
  def upgrade_downgrade
    subscription = set_active_subscription
    return unless subscription

    target = Plan.find(params.require(:plan_id))

    if target.id == subscription.plan_id
      render_error("validation_failed", "Already on this plan", status: :unprocessable_entity)
      return
    end

    if target.monthly_price > subscription.plan.monthly_price
      perform_upgrade(subscription, target)
    else
      # target.monthly_price <= subscription.plan.monthly_price — downgrade (or downgrade-to-free)
      # Treat target == free as a downgrade via scheduled_plan (not a cancel).
      perform_downgrade(subscription, target)
    end
  end

  private

  # Coerces Float::INFINITY to nil for JSON serialisation.
  # Mirrors the same rule used in PlanLimitRenderable#render_plan_limit_reached.
  def coerce_limit(value)
    value.is_a?(Float) && value.infinite? ? nil : value
  end

  # Resolves the current_user's cancellable (active or past_due) subscription.
  # Scoped entirely to current_user — cross-user access is impossible by construction.
  # Returns nil and renders 404 if no qualifying subscription exists.
  def set_active_subscription
    subscription = current_user.subscriptions
                               .where(state: [ :active, :past_due ])
                               .order(created_at: :desc)
                               .first

    if subscription.nil?
      render_error("not_found", "No active subscription", status: :not_found)
      return nil
    end

    subscription
  end

  # UPGRADE: immediate.
  # Critical invariant: mark_upgrading! BEFORE api_call.
  # On Faraday failure: activate! restores the row to active explicitly.
  def perform_upgrade(subscription, target)
    # Set upgrading state BEFORE the unsubscribe API call so that
    # the incoming unsubscribe callback (ProcessLiqPayCallback#handle_unsubscribe) sees
    # the upgrading state and does NOT revert user.plan_id to Free.
    subscription.mark_upgrading!

    begin
      LiqPayClient.new.api_call("unsubscribe", "order_id" => subscription.liqpay_order_id)
    rescue Faraday::Error => e
      Rails.logger.error "[LiqPay] upgrade unsubscribe error: #{e.class}: #{e.message}"
      # mark_upgrading! committed to the DB BEFORE the HTTP call; a DB transaction wrapping
      # both cannot undo a committed state after an out-of-transaction HTTP failure.
      # Explicitly restore via activate! (reuses existing transition).
      subscription.activate!(
        token:        subscription.liqpay_token,
        period_start: subscription.period_start,
        period_end:   subscription.period_end
      )
      render_error("upstream_unavailable", "LiqPay unreachable", status: :bad_gateway)
      return
    end

    # Create a new pending subscription for the target plan.
    new_sub = create_pending_subscription!(target)

    render_success(checkout_blob_for(target, new_sub))
  end

  # DOWNGRADE: deferred to period end.
  # Sets scheduled_plan_id; unsubscribes; current tier serves until period_end.
  # The period-end reconciliation job applies the swap.
  # target.free? is treated as a downgrade to free via scheduled_plan (not a cancel call).
  # On Faraday failure: explicitly revert scheduled_plan to nil.
  def perform_downgrade(subscription, target)
    # Set the scheduled_plan FK before the API call.
    subscription.update!(scheduled_plan: target)

    begin
      LiqPayClient.new.api_call("unsubscribe", "order_id" => subscription.liqpay_order_id)
    rescue Faraday::Error => e
      Rails.logger.error "[LiqPay] downgrade unsubscribe error: #{e.class}: #{e.message}"
      # scheduled_plan was committed before the HTTP call; cannot rely on transaction rollback.
      # Explicitly revert.
      subscription.update!(scheduled_plan: nil)
      render_error("upstream_unavailable", "LiqPay unreachable", status: :bad_gateway)
      return
    end

    render_success({ status: "downgrade_scheduled", scheduled_plan: target.name })
  end

  # Creates a pending subscription whose id IS its liqpay_order_id, in a single INSERT.
  # A non-atomic create-then-update could die between statements and strand a pending
  # row with a NULL order_id the webhook can never correlate.
  def create_pending_subscription!(plan)
    order_id = SecureRandom.uuid
    current_user.subscriptions.create!(
      id: order_id, liqpay_order_id: order_id, plan: plan, state: :pending
    )
  end

  # Builds the server-signed LiqPay checkout blob. Amount is formatted straight from
  # integer kopiyky (no intermediate float) to avoid money rounding drift.
  def checkout_blob_for(plan, subscription)
    LiqPayClient.new.checkout_params(
      "action"                => "subscribe",
      "amount"                => format("%d.%02d", plan.monthly_price / 100, plan.monthly_price % 100),
      "currency"              => "UAH",
      "description"           => "ReControl #{plan.name.capitalize} — monthly",
      "order_id"              => subscription.id,
      # LiqPay requires "YYYY-MM-DD HH:MM:SS" in UTC (not ISO-8601 — it rejects the
      # "T"/offset with err_code "Wrong date format. Use 2016-12-31 00:00:00").
      "subscribe_date_start"  => Time.current.utc.strftime("%Y-%m-%d %H:%M:%S"),
      "subscribe_periodicity" => "month",
      "result_url"            => safe_result_url,
      "server_url"            => liqpay_server_url
    )
  end

  # The server-to-server callback target LiqPay POSTs activation to. Defaults
  # to the request-derived route (correct for prod behind a real domain), but an explicit
  # LIQPAY_CALLBACK_URL overrides it for tunneled/proxied dev — where the app is reached
  # via localhost yet LiqPay must POST to a public tunnel forwarding back to it.
  def liqpay_server_url
    ENV["LIQPAY_CALLBACK_URL"].presence || liqpay_callback_url
  end

  # The browser post-payment redirect target. Taken from the client but validated
  # against a host allowlist before signing — an attacker-controlled result_url is an
  # open-redirect/phishing vector. Returns nil (LiqPay omits the redirect) when
  # the URL is malformed or its host is not allowlisted. Status polling does not depend
  # on it, so dropping it degrades gracefully.
  def safe_result_url
    raw = params[:result_url].to_s.strip
    return nil if raw.blank?

    uri = URI.parse(raw)
    return nil unless %w[http https].include?(uri.scheme) && uri.host.present?

    allowed = ENV.fetch("LIQPAY_RESULT_URL_HOSTS", "localhost,127.0.0.1,kokhan.me")
                 .split(",").map(&:strip).reject(&:blank?)
    return raw if allowed.any? { |h| uri.host == h || uri.host.end_with?(".#{h}") }

    Rails.logger.warn "[LiqPay] rejected result_url with disallowed host: #{uri.host}"
    nil
  rescue URI::InvalidURIError
    nil
  end
end
