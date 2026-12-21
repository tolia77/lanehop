# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "/turn-credentials", type: :request do
  include AuthHelpers

  let(:password) { "Password123" }
  let!(:user)    { create(:user, password: password) }

  def auth_for(u)
    signed = sign_in_user(u, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  let(:token_id)  { "test_token_id" }
  let(:api_token) { "test_api_token" }
  let(:provider_url) do
    "https://rtc.live.cloudflare.com/v1/turn/keys/#{token_id}/credentials/generate-ice-servers"
  end

  describe "GET /turn-credentials" do
    context "when TURN env vars are not configured" do
      before do
        allow(ENV).to receive(:[]).and_call_original
        allow(ENV).to receive(:[]).with("CLOUDFLARE_TURN_TOKEN_ID").and_return(nil)
        allow(ENV).to receive(:[]).with("CLOUDFLARE_TURN_API_TOKEN").and_return(nil)
      end

      it "returns 503 with service_unavailable error envelope" do
        get "/turn-credentials", headers: auth_for(user)
        expect(response).to have_http_status(:service_unavailable)
        expect_error_envelope(code: "service_unavailable")
      end
    end

    context "when TURN env vars are configured" do
      before do
        allow(ENV).to receive(:[]).and_call_original
        allow(ENV).to receive(:[]).with("CLOUDFLARE_TURN_TOKEN_ID").and_return(token_id)
        allow(ENV).to receive(:[]).with("CLOUDFLARE_TURN_API_TOKEN").and_return(api_token)
      end

      context "when Cloudflare API returns a successful response" do
        let(:cf_ice_servers) do
          [
            { "urls" => "turn:turn.example.com:3478", "username" => "user", "credential" => "pass" }
          ]
        end

        before do
          stub_request(:post, provider_url)
            .to_return(
              status: 200,
              body: { "iceServers" => cf_ice_servers }.to_json,
              headers: { "Content-Type" => "application/json" }
            )
        end

        it "returns 200 with ice_servers in success envelope" do
          get "/turn-credentials", headers: auth_for(user)
          expect(response).to have_http_status(:ok)
          data = expect_success_envelope
          expect(data).to have_key("ice_servers")
          ice_servers = data["ice_servers"]
          expect(ice_servers).to be_an(Array)
          # Should include the Google STUN server prepended
          expect(ice_servers.first).to include("urls" => "stun:stun.l.google.com:19302")
          # Should also include the Cloudflare TURN server
          expect(ice_servers.length).to eq(2)
        end
      end

      context "when Cloudflare API returns a non-success status" do
        before do
          stub_request(:post, provider_url)
            .to_return(status: 403, body: "Forbidden")
        end

        it "returns 502 with upstream_unavailable error envelope" do
          get "/turn-credentials", headers: auth_for(user)
          expect(response).to have_http_status(:bad_gateway)
          expect_error_envelope(code: "upstream_unavailable")
        end
      end

      context "when Cloudflare API raises a Faraday::Error" do
        before do
          stub_request(:post, provider_url)
            .to_raise(Faraday::ConnectionFailed.new("connection refused"))
        end

        it "returns 502 with upstream_unavailable error envelope" do
          get "/turn-credentials", headers: auth_for(user)
          expect(response).to have_http_status(:bad_gateway)
          expect_error_envelope(code: "upstream_unavailable")
        end
      end

      context "when Cloudflare API returns invalid JSON" do
        before do
          stub_request(:post, provider_url)
            .to_return(status: 200, body: "not-json", headers: { "Content-Type" => "application/json" })
        end

        it "returns 502 with upstream_unavailable error envelope" do
          get "/turn-credentials", headers: auth_for(user)
          expect(response).to have_http_status(:bad_gateway)
          expect_error_envelope(code: "upstream_unavailable")
        end
      end
    end

    context "when not authenticated" do
      it "returns 401" do
        get "/turn-credentials"
        expect(response).to have_http_status(:unauthorized)
        expect_error_envelope(code: "unauthorized")
      end
    end
  end
end
