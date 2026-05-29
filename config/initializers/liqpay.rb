# frozen_string_literal: true

# PAY-07: Block sandbox credentials in production at boot time.
# A startup assertion prevents accidentally routing real payments through the sandbox
# or exposing test credentials in production. Uses after_initialize so it runs after
# the full app stack is loaded, producing a traceable stack on failure (not abort).
Rails.application.config.after_initialize do
  next unless Rails.env.production?

  sandbox_key_pattern = /sandbox_/i
  public_key   = ENV.fetch("LIQPAY_PUBLIC_KEY", "")
  private_key  = ENV.fetch("LIQPAY_PRIVATE_KEY", "")
  sandbox_flag = ENV.fetch("LIQPAY_SANDBOX", "0")

  if sandbox_flag == "1" || public_key.match?(sandbox_key_pattern) || private_key.match?(sandbox_key_pattern)
    raise "FATAL: LiqPay sandbox keys or LIQPAY_SANDBOX=1 detected in production. Refusing to start."
  end
end
