# frozen_string_literal: true

# ProcessLiqPayCallback
# Idempotent dispatcher for all LiqPay server-to-server callback types.
#
# Entry point: ProcessLiqPayCallback.call(payload)
#   where payload is the decoded JSON hash from the LiqPay data blob.
#
# Dispatch matrix (status → action):
#   "subscribed" / "sandbox"             → subscribe success (pending→active, flip user.plan_id)
#   "success" + action=="regular"        → recurring success (extend period_end or past_due→active)
#   "failure" / "error"                  → payment failure (active→past_due, else →cancelled)
#   "unsubscribed"                       → unsubscribe (→cancelled; never reverts user.plan_id)
#
# Idempotency: looks up the subscription row by liqpay_order_id (the merchant's order_id
# from the callback), acquires a SELECT FOR UPDATE lock (with_lock), then checks current
# state before applying any transition. A duplicate callback serialises on the lock and
# hits the state guard, resulting in a no-op.
#
# The unsubscribe handler NEVER writes user.plan_id regardless of subscription state:
#   - upgrading → cancelled: the new subscription's subscribe-success will set the new plan.
#   - active    → cancelled: plan kept at current tier until the period-end reconciliation
#                            job applies the Free revert.

class ProcessLiqPayCallback
  def self.call(payload)
    new(payload).call
  end

  def initialize(payload)
    @payload  = payload
    @order_id = payload["order_id"]
    @status   = payload["status"]
    @action   = payload["action"]
  end

  def call
    subscription = Subscription.find_by(liqpay_order_id: @order_id)

    if subscription.nil?
      Rails.logger.warn "[LiqPay] Callback for unknown order_id: #{@order_id}"
      return
    end

    subscription.with_lock do
      dispatch(subscription)
    end
  end

  private

  # Dispatch on status first, then action as secondary discriminator.
  def dispatch(subscription)
    case @status
    when "subscribed", "sandbox"
      handle_subscribe_success(subscription)
    when "success"
      handle_recurring_success(subscription) if @action == "regular"
    when "failure", "error"
      handle_payment_failure(subscription)
    when "unsubscribed"
      handle_unsubscribe(subscription)
    else
      Rails.logger.warn "[LiqPay] Unknown callback status: #{@status} for order_id: #{@order_id}"
    end
  end

  # subscribed / sandbox → pending→active; also flips user.plan_id atomically.
  # The with_lock block is transactional, so user update + event create are atomic.
  def handle_subscribe_success(sub)
    # Idempotency guard: already activated by a prior duplicate callback.
    return if sub.active?

    sub.activate!(
      token:        @payload["token"],
      period_start: Time.current,
      period_end:   period_end_from_payload
    )
    sub.user.update!(plan_id: sub.plan_id)
    append_event(sub, "subscribed")
  end

  # recurring success → extend period_end (reuse same active row, never create new).
  # Branches on current state:
  #   active   → extend_period! (state stays active, only period_end updated)
  #   past_due → activate! (recover to active AND extend period_end in one transition)
  #
  # IMPORTANT: never call extend_period! on a past_due row — it leaves state unchanged
  # and would strand the subscription in past_due forever.
  def handle_recurring_success(sub)
    return unless sub.active? || sub.past_due?

    if sub.active?
      sub.extend_period!(period_end: period_end_from_payload)
    else
      # past_due → active recovery path: reuse activate! to change state + period in one call.
      # Pass the existing token (recurring charge carries no new token).
      sub.activate!(
        token:        sub.liqpay_token,
        period_start: Time.current,
        period_end:   period_end_from_payload
      )
    end

    append_event(sub, "renewed")
  end

  # failure / error → active becomes past_due; anything else becomes cancelled.
  def handle_payment_failure(sub)
    if sub.active?
      sub.mark_past_due!
    else
      sub.cancel!
    end
    append_event(sub, "payment_failed")
  end

  # unsubscribed → cancelled, unless already expired.
  #
  # CRITICAL: DO NOT write user.plan_id in either branch.
  #   - upgrading branch: the new subscription's subscribe-success callback sets the new plan.
  #   - active branch:    the current plan is kept until the period-end reconciliation job
  #                       reverts to Free when the period expires.
  # Touching user.plan_id here would cause a mid-upgrade Free flash or premature plan loss.
  #
  # An expired row stays expired: the reconciliation job unsubscribes before it
  # expires a row, so this callback can arrive afterwards.
  def handle_unsubscribe(sub)
    return if sub.expired?

    sub.cancel!
    append_event(sub, "cancelled")
  end

  # Append an audit row to subscription_events (create! only — append-only table).
  # state_before_last_save captures the from_state via AR dirty tracking after the update!.
  def append_event(sub, event_type)
    sub.subscription_events.create!(
      user_id:    sub.user_id,
      event_type: event_type,
      from_state: sub.state_before_last_save,
      to_state:   sub.state,
      metadata:   { liqpay_payload: @payload }
    )
  end

  # Parse the subscription period_end from the callback payload.
  # Preferred field: end_date (canonical per official LiqPay Go SDK Callback struct).
  # Fallback:        date_next (community-observed alias, not in official structs).
  # Last resort:     1.month.from_now (safe fallback; logs a warning so the anomaly is visible).
  #
  # LiqPay sends these dates as epoch MILLISECONDS — and as a JSON Integer, not a string
  # (confirmed live: subscribe_date_start => 1780166043000). Time.zone.parse only accepts
  # strings, so an integer raised "no implicit conversion of Integer into String" and rolled
  # back the whole activation. coerce_time handles integer/float epoch-ms, numeric strings,
  # and ISO-8601 strings.
  #
  # The parsed value must be in the FUTURE to be usable. LiqPay sandbox returns
  # end_date == the charge time (a zero-length period), which would otherwise present as
  # "renews today" and get auto-expired by SubscriptionReconciliationJob on the next run.
  # A present-but-non-future date is treated as unusable and falls through to the projection.
  def period_end_from_payload
    raw = @payload["end_date"].presence || @payload["date_next"].presence
    parsed = coerce_time(raw)

    return parsed if parsed && parsed > Time.current

    Rails.logger.warn "[LiqPay] No usable future end_date or date_next in callback for order_id: #{@order_id} (raw: #{raw.inspect}); falling back to 1.month.from_now"
    1.month.from_now
  end

  # Coerce a LiqPay date value to a Time. Returns nil if it cannot be parsed.
  #   Integer/Float  → treated as epoch milliseconds
  #   numeric String → treated as epoch milliseconds
  #   ISO-8601 String→ Time.zone.parse
  def coerce_time(raw)
    case raw
    when Numeric
      Time.zone.at(raw / 1000.0)
    when String
      if raw.match?(/\A\d+\z/)
        Time.zone.at(raw.to_i / 1000.0)
      else
        Time.zone.parse(raw)
      end
    end
  rescue ArgumentError, TypeError
    nil
  end
end
