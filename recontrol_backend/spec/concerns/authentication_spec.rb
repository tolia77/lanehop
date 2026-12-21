# frozen_string_literal: true

require "rails_helper"

RSpec.describe Authentication do
  # ---------------------------------------------------------------------------
  # Helpers
  # ---------------------------------------------------------------------------

  # Build a lightweight request double that returns the given value from
  # the Authorization header (nil by default).
  def make_request(authorization: nil)
    headers = authorization ? { "Authorization" => authorization } : {}
    dbl = double("request")
    allow(dbl).to receive(:headers).and_return(headers)
    dbl
  end

  # Build a cookies double whose #encrypted hash returns the given token
  # (nil by default).
  def make_cookies(access_token: nil)
    encrypted = double("encrypted_cookies")
    allow(encrypted).to receive(:[]) do |key|
      key.to_sym == :access_token ? access_token : nil
    end
    dbl = double("cookies")
    allow(dbl).to receive(:encrypted).and_return(encrypted)
    dbl
  end

  # Build a cookies double whose #encrypted raises (simulates unavailable
  # encrypted cookies, e.g. missing secrets).
  def make_broken_cookies
    dbl = double("broken_cookies")
    allow(dbl).to receive(:encrypted).and_raise(StandardError, "key not found")
    dbl
  end

  # Mint a real access token whose exp is in the past (already expired).
  def expired_access_token(session)
    payload = {
      sub: session.user_id,
      jti: session.jti,
      session_key: session.session_key,
      exp: 1.minute.ago.to_i
    }
    JWTUtils.encode_access(payload)
  end

  # Mint a real access token with valid exp.
  def valid_access_token(session)
    payload = {
      sub: session.user_id,
      jti: session.jti,
      session_key: session.session_key,
      exp: 30.minutes.from_now.to_i
    }
    JWTUtils.encode_access(payload)
  end

  # A blank no-op params double (param token absent).
  let(:no_params) { nil }

  # ---------------------------------------------------------------------------
  # authorize_request — success path
  # ---------------------------------------------------------------------------

  describe ".authorize_request" do
    context "success: valid access token + matching active session" do
      it "returns authorized: true with payload and session" do
        user    = create(:user)
        session = create(:session, user: user, status: "active")
        token   = valid_access_token(session)

        request = make_request(authorization: "Bearer #{token}")
        cookies = make_cookies

        result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)

        expect(result[:authorized]).to be true
        expect(result[:session].id).to eq session.id
        expect(result[:payload]["sub"]).to eq user.id
      end
    end

    # -------------------------------------------------------------------------
    # missing_token
    # -------------------------------------------------------------------------

    context "missing_token: no header / cookie / param present" do
      it "returns authorized: false with reason missing_token" do
        request = make_request
        cookies = make_cookies

        result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)

        expect(result[:authorized]).to be false
        expect(result[:reason]).to eq "missing_token"
      end
    end

    # -------------------------------------------------------------------------
    # session_not_found
    # -------------------------------------------------------------------------

    context "session_not_found: valid token signature but no matching active session" do
      it "returns authorized: false when jti does not match any session" do
        user    = create(:user)
        session = create(:session, user: user, status: "active")

        # Build a token referencing a non-existent jti
        payload = {
          sub: user.id,
          jti: SecureRandom.uuid, # wrong jti — no session row for this
          session_key: session.session_key,
          exp: 30.minutes.from_now.to_i
        }
        token   = JWTUtils.encode_access(payload)
        request = make_request(authorization: "Bearer #{token}")
        cookies = make_cookies

        result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)

        expect(result[:authorized]).to be false
        expect(result[:reason]).to eq "session_not_found"
      end

      it "returns authorized: false when the matching session is revoked (not active)" do
        user    = create(:user)
        session = create(:session, user: user, status: "revoked")
        token   = valid_access_token(session)
        request = make_request(authorization: "Bearer #{token}")
        cookies = make_cookies

        result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)

        expect(result[:authorized]).to be false
        expect(result[:reason]).to eq "session_not_found"
      end
    end

    # -------------------------------------------------------------------------
    # session_expired
    # -------------------------------------------------------------------------

    context "session_expired: session exists but expires_at is in the past" do
      it "returns authorized: false with reason session_expired" do
        user    = create(:user)
        session = create(:session, user: user, status: "active")
        # Force expires_at into the past after creation to bypass the model
        # callback which sets it relative to now.
        session.update_columns(expires_at: 1.hour.ago)

        token   = valid_access_token(session)
        request = make_request(authorization: "Bearer #{token}")
        cookies = make_cookies

        result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)

        expect(result[:authorized]).to be false
        expect(result[:reason]).to eq "session_expired"
      end
    end

    # -------------------------------------------------------------------------
    # token_expired
    # -------------------------------------------------------------------------

    context "token_expired: well-formed JWT whose exp is in the past" do
      it "returns authorized: false with reason token_expired" do
        user    = create(:user)
        session = create(:session, user: user, status: "active")
        token   = expired_access_token(session)
        request = make_request(authorization: "Bearer #{token}")
        cookies = make_cookies

        result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)

        expect(result[:authorized]).to be false
        expect(result[:reason]).to eq "token_expired"
      end
    end

    # -------------------------------------------------------------------------
    # token_invalid
    # -------------------------------------------------------------------------

    context "token_invalid: garbage / malformed token string" do
      it "returns authorized: false with reason token_invalid" do
        request = make_request(authorization: "Bearer not.a.real.jwt")
        cookies = make_cookies

        result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)

        expect(result[:authorized]).to be false
        expect(result[:reason]).to eq "token_invalid"
      end
    end

    # -------------------------------------------------------------------------
    # token-source precedence  (header > cookie > param)
    # -------------------------------------------------------------------------

    describe "extract_token source precedence" do
      it "prefers the Authorization header over an encrypted cookie" do
        user          = create(:user)
        session       = create(:session, user: user, status: "active")
        good_token    = valid_access_token(session)
        garbage_token = "garbage.cookie.token"

        request = make_request(authorization: "Bearer #{good_token}")
        cookies = make_cookies(access_token: garbage_token)

        # With header present (good) and cookie present (bad), result must be
        # based on the header token (success).
        result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)

        expect(result[:authorized]).to be true
      end

      it "falls through to the param token when header and cookie are absent" do
        user    = create(:user)
        session = create(:session, user: user, status: "active")
        token   = valid_access_token(session)

        request = make_request           # no Authorization header
        cookies = make_cookies           # no cookie token
        params  = { access_token: token }

        result = Authentication.authorize_request(request: request, cookies: cookies, params: params)

        expect(result[:authorized]).to be true
      end
    end

    # -------------------------------------------------------------------------
    # encrypted-cookie-unavailable: raises inside extract_cookie_token
    # -------------------------------------------------------------------------

    context "encrypted-cookie-unavailable: cookies#encrypted raises" do
      it "gracefully returns nil from extract_cookie_token (no crash) and falls through to missing_token" do
        request = make_request      # no header token
        cookies = make_broken_cookies

        # Should not raise; should return missing_token since no other source
        expect {
          result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)
          expect(result[:authorized]).to be false
          expect(result[:reason]).to eq "missing_token"
        }.not_to raise_error
      end

      it "still authorizes via the header when cookies are broken" do
        user    = create(:user)
        session = create(:session, user: user, status: "active")
        token   = valid_access_token(session)

        request = make_request(authorization: "Bearer #{token}")
        cookies = make_broken_cookies

        result = Authentication.authorize_request(request: request, cookies: cookies, params: no_params)

        expect(result[:authorized]).to be true
      end
    end
  end

  # ---------------------------------------------------------------------------
  # extract_token (unit)
  # ---------------------------------------------------------------------------

  describe ".extract_token" do
    it "returns the header token when all three sources are present" do
      user    = create(:user)
      session = create(:session, user: user)
      good    = valid_access_token(session)
      bad1    = "cookie_token"
      bad2    = "param_token"

      request = make_request(authorization: "Bearer #{good}")
      cookies = make_cookies(access_token: bad1)
      params  = { access_token: bad2 }

      extracted = Authentication.extract_token(request, cookies, params)
      expect(extracted).to eq good
    end

    it "returns nil when all sources are absent" do
      request = make_request
      cookies = make_cookies
      extracted = Authentication.extract_token(request, cookies, nil)
      expect(extracted).to be_nil
    end
  end
end
