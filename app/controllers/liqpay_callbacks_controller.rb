# frozen_string_literal: true

# LiqpayCallbacksController
# -------------------------
# Handles the server-to-server POST callback from LiqPay (PAY-02).
#
# Authentication: LiqPay authenticates via SHA1 signature — no JWT required.
# authenticate_user! is NOT declared here (ApplicationController does not set it globally).
#
# CSRF: ActionController::API excludes CSRF protection by default — no skip_forgery_protection needed.
#
# Always returns head :ok — LiqPay retries on non-200 responses, so we never return an error
# status even for invalid signatures or internal errors (Pitfall 2).
class LiqpayCallbacksController < ApplicationController
  def create
    data      = params.require(:data)
    signature = params.require(:signature)

    unless liqpay_client.valid_signature?(data, signature)
      Rails.logger.warn "[LiqPay] Invalid signature on callback"
      head :ok
      return
    end

    payload = liqpay_client.decode(data)
    ProcessLiqPayCallback.call(payload)
    head :ok
  rescue StandardError => e
    Rails.logger.error "[LiqPay] Callback error: #{e.class}: #{e.message}"
    head :ok
  end

  private

  def liqpay_client
    @liqpay_client ||= LiqPayClient.new
  end
end
