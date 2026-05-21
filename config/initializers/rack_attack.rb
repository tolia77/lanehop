# frozen_string_literal: true

# Phase 23 (AI-08): per-user rate limit for POST /scenarios/drafts.
#
# The throttle fires BEFORE the controller's `authenticate_user!` runs, so the
# discriminator (user identity) is derived directly from the JWT bearer token
# inside the throttle block. When the token is absent / malformed / expired,
# the throttle falls back to the client IP — accepted per T-23-04 because the
# controller itself returns 401 without consuming OpenRouter tokens.
#
# Mounted in config/application.rb via `config.middleware.use Rack::Attack`.

class Rack::Attack
  THROTTLE_NAME      = "scenarios/drafts/per_user"
  THROTTLE_LIMIT     = 10
  THROTTLE_PERIOD_S  = 60
  THROTTLE_PATH      = "/scenarios/drafts"

  # Throttle: 10 POST /scenarios/drafts per user per 60s window.
  # Discriminator: JWT `sub` claim (per-user). Fallback: req.ip.
  throttle(THROTTLE_NAME, limit: THROTTLE_LIMIT, period: THROTTLE_PERIOD_S) do |req|
    next nil unless req.post? && req.path == THROTTLE_PATH

    # The app's Authentication concern (app/controllers/concerns/authentication.rb)
    # accepts both "Bearer <token>" and bare "<token>" forms — mirror that here so
    # the throttle keys on the same identity the controller will resolve.
    header = req.env["HTTP_AUTHORIZATION"].to_s
    token  = header.split(" ").last unless header.empty?

    discriminator = nil
    if token && !token.empty?
      begin
        payload, _header = JWTUtils.decode_access(token)
        discriminator = payload["sub"] if payload.is_a?(Hash)
      rescue StandardError
        discriminator = nil
      end
    end

    discriminator || req.ip
  end

  # 429 responder: JSON body + Retry-After header (T-23-01).
  # `match_data` shape per rack-attack: { discriminator:, count:, limit:, period:, epoch_time:, ... }
  self.throttled_responder = lambda do |request|
    match_data  = request.env["rack.attack.match_data"] || {}
    now         = match_data[:epoch_time] || Time.now.to_i
    period      = match_data[:period] || THROTTLE_PERIOD_S
    retry_after = (period - (now % period)).to_i
    retry_after = 1 if retry_after < 1

    [
      429,
      {
        "Content-Type" => "application/json",
        "Retry-After"  => retry_after.to_s
      },
      [ { error: "rate_limited", retry_after: retry_after }.to_json ]
    ]
  end
end
