# frozen_string_literal: true

# CancelSubscriptionService
# -------------------------
# Shared cancel logic for both the user-facing cancel endpoint (PAY-05) and the
# admin cancel/supersede paths (D-07, D-08).
#
# immediate: false  — graceful (D-07): call LiqPay unsubscribe if liqpay_token present,
#                     then cancel!; user retains access until period_end (reconciliation
#                     job handles Free revert).
# immediate: true   — supersede path (D-06): same LiqPay step, but the caller wraps this
#                     in a transaction that immediately creates a replacement active row,
#                     so no grace window applies. The service itself is stateless about
#                     grace — the caller controls what happens after.
#
# Raises Faraday::Error if LiqPay call fails (caller decides how to render the error).
class CancelSubscriptionService
  def self.call(subscription, immediate: false)
    new(subscription, immediate: immediate).call
  end

  def initialize(subscription, immediate: false)
    @subscription = subscription
    @immediate    = immediate
  end

  def call
    if @subscription.liqpay_token.present?
      LiqPayClient.new.api_call("unsubscribe", "order_id" => @subscription.liqpay_order_id)
    end
    # Faraday::Error propagates to caller uninhibited — caller renders 502.

    @subscription.cancel!
  end
end
