# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "/subscriptions/usage", type: :request do
  include AuthHelpers

  let(:password) { "Password123" }

  let!(:free_plan)     { Plan.find_by(name: "free")     || create(:plan, :free) }
  let!(:pro_plan)      { Plan.find_by(name: "pro")      || create(:plan) }
  let!(:advanced_plan) { Plan.find_by(name: "advanced") || create(:plan, :advanced) }
  let!(:business_plan) { Plan.find_by(name: "business") || create(:plan, :business) }

  let!(:free_user)     { create(:user, plan: free_plan,     password: password) }
  let!(:advanced_user) { create(:user, plan: advanced_plan, password: password) }
  let!(:business_user) { create(:user, plan: business_plan, password: password) }

  def auth_for(u)
    signed = sign_in_user(u, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  describe "GET /subscriptions/usage" do
    context "when authenticated" do
      it "returns 200 with all expected keys" do
        get usage_subscriptions_path, headers: auth_for(free_user)

        expect(response).to have_http_status(:ok)
        data = expect_success_envelope

        expected_keys = %w[
          devices_used device_limit
          scenarios_used scenario_limit
          ai_tokens_used ai_token_limit
          ai_drafts_used ai_draft_limit
          device_sharing ai_access
        ]
        expected_keys.each do |key|
          expect(data).to have_key(key), "missing key: #{key}"
        end
      end

      context "for a Free-plan user" do
        it "returns the correct Free-tier limits" do
          get usage_subscriptions_path, headers: auth_for(free_user)

          data = expect_success_envelope
          expect(data["device_limit"]).to eq(2)
          expect(data["scenario_limit"]).to eq(3)
          expect(data["ai_token_limit"]).to eq(2_000)
          expect(data["ai_draft_limit"]).to eq(0)
          expect(data["device_sharing"]).to eq(false)
          expect([true, false]).to include(data["ai_access"])
        end
      end

      context "for an Advanced-plan user" do
        it "serializes unlimited scenario_limit as JSON null" do
          get usage_subscriptions_path, headers: auth_for(advanced_user)

          data = expect_success_envelope
          # Advanced has Float::INFINITY for scenario_limit — must be null on the wire (D-11).
          expect(data["scenario_limit"]).to be_nil
          # Advanced has device_limit 50.
          expect(data["device_limit"]).to eq(50)
        end

        it "does not serialize Infinity as the string 'Infinity' or a number" do
          get usage_subscriptions_path, headers: auth_for(advanced_user)

          raw = response.body
          expect(raw).not_to include("Infinity")
        end
      end

      context "for a Business-plan user" do
        it "serializes unlimited device_limit as JSON null" do
          get usage_subscriptions_path, headers: auth_for(business_user)

          data = expect_success_envelope
          expect(data["device_limit"]).to be_nil
        end
      end

      context "used counts reflect actual data" do
        it "reflects the actual number of the user's devices" do
          create(:device, user: free_user)

          get usage_subscriptions_path, headers: auth_for(free_user)

          data = expect_success_envelope
          expect(data["devices_used"]).to eq(1)
        end

        it "does not expose another user's device count" do
          create(:device, user: advanced_user)

          get usage_subscriptions_path, headers: auth_for(free_user)

          data = expect_success_envelope
          expect(data["devices_used"]).to eq(0)
        end
      end
    end

    context "when unauthenticated" do
      it "returns 401" do
        get usage_subscriptions_path

        expect(response).to have_http_status(:unauthorized)
        expect_error_envelope(code: "unauthorized")
      end
    end
  end
end
