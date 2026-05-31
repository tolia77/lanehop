# frozen_string_literal: true

require "digest/sha1"
require "base64"
require "json"

# LiqPayClient
# ------------
# Thin hand-rolled wrapper for the LiqPay payment API.
#
# Signing primitive (confirmed from liqpay/sdk-ruby lib/liqpay/coder.rb):
#   Base64.strict_encode64(Digest::SHA1.digest("#{private_key}#{data}#{private_key}"))
#   - .digest = raw binary output (NOT .hexdigest)
#   - strict_encode64 = no newlines (NOT encode64 which inserts \n every 60 chars)
#   - data in the formula is the ALREADY base64-encoded JSON string
#
# All three LiqPay ENV vars are read via ENV.fetch (raise on missing key).
# The private key is NEVER returned to callers.
class LiqPayClient
  LIQPAY_API_URL = "https://www.liqpay.ua/api/request".freeze
  CHECKOUT_URL   = "https://www.liqpay.ua/api/3/checkout".freeze

  OPEN_TIMEOUT_S = 10
  READ_TIMEOUT_S = 30

  def initialize
    @public_key  = ENV.fetch("LIQPAY_PUBLIC_KEY")
    @private_key = ENV.fetch("LIQPAY_PRIVATE_KEY")
    @sandbox     = ENV.fetch("LIQPAY_SANDBOX", "0") == "1"
  end

  # Build the checkout blob for the LiqPay hosted payment page.
  # Returns { data:, signature:, action_url: } — the private key is never included.
  def checkout_params(params)
    payload = params.merge(
      "version"    => "3",
      "public_key" => @public_key,
      "sandbox"    => @sandbox ? "1" : "0"
    )
    data      = Base64.strict_encode64(payload.to_json)
    signature = sign(data)
    { data: data, signature: signature, action_url: CHECKOUT_URL }
  end

  # Verify a callback's signature. Timing-safe via secure_compare (T-31-07).
  # Returns true/false.
  def valid_signature?(data, signature)
    expected = sign(data)
    ActiveSupport::SecurityUtils.secure_compare(expected, signature)
  end

  # Decode the base64-encoded JSON data blob from a LiqPay callback.
  def decode(data)
    JSON.parse(Base64.strict_decode64(data))
  end

  # Server-to-server API call (e.g. action="unsubscribe").
  # Merges version, action, public_key; signs; POSTs to LIQPAY_API_URL.
  # Returns parsed JSON response hash.
  def api_call(action, params = {})
    payload   = params.merge(
      "version"    => "3",
      "action"     => action,
      "public_key" => @public_key
    )
    data      = Base64.strict_encode64(payload.to_json)
    signature = sign(data)

    conn     = build_connection
    response = conn.post do |req|
      req.body = { data: data, signature: signature }
    end
    JSON.parse(response.body)
  rescue Faraday::Error => e
    Rails.logger.error "[LiqPay] api_call(#{action}) error: #{e.class}: #{e.message}"
    raise
  end

  private

  # SHA1 raw binary + strict Base64 — the exact scheme from the official LiqPay Ruby SDK.
  def sign(data)
    Base64.strict_encode64(Digest::SHA1.digest("#{@private_key}#{data}#{@private_key}"))
  end

  def build_connection
    Faraday.new(url: LIQPAY_API_URL) do |f|
      # LiqPay's API expects application/x-www-form-urlencoded with `data` + `signature`
      # fields. Without this middleware the Hash body reaches the adapter raw and raises
      # "undefined method 'bytesize' for an instance of Hash".
      f.request :url_encoded
      f.options.open_timeout = OPEN_TIMEOUT_S
      f.options.timeout      = READ_TIMEOUT_S
      f.response :raise_error
      f.adapter Faraday.default_adapter
    end
  end
end
