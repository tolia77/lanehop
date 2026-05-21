# frozen_string_literal: true

# Phase 23 / Plan 23-11 (AI-10) — Accept-time AI token persistence on the
# scenarios row. Verifies:
#   (a) created_via_ai: true + created_via_ai_token_count: N persists N
#   (b) created_via_ai: false + created_via_ai_token_count: N persists nil
#       (Scenario#before_save guard — T-23-44 mitigation)
#   (c) created_via_ai: true with no token_count persists nil (graceful)

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "/scenarios AI origin token persistence", type: :request do
  include AuthHelpers

  let!(:owner) { create(:user) }
  let(:owner_headers) do
    signed = sign_in_user(owner, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  def valid_step(binary: "ls", args: [ "-la" ], cwd: "/tmp")
    { binary: binary, args: args, cwd: cwd }
  end

  def post_scenario(extras)
    post "/scenarios",
         headers: owner_headers,
         params:  { scenario: { name: "ai-origin-#{SecureRandom.hex(4)}", description: "d",
                                command_steps: [ valid_step ] }.merge(extras) },
         as: :json
  end

  describe "POST /scenarios with created_via_ai_token_count" do
    it "persists created_via_ai_token_count when created_via_ai: true" do
      post_scenario(created_via_ai: true, created_via_ai_token_count: 1234)

      expect(response).to have_http_status(:created)
      body = JSON.parse(response.body)
      scenario = Scenario.find(body["scenario"]["id"])
      expect(scenario.created_via_ai).to be true
      expect(scenario.created_via_ai_token_count).to eq(1234)
    end

    it "nullifies created_via_ai_token_count when created_via_ai: false (T-23-44 guard)" do
      post_scenario(created_via_ai: false, created_via_ai_token_count: 9999)

      expect(response).to have_http_status(:created)
      body = JSON.parse(response.body)
      scenario = Scenario.find(body["scenario"]["id"])
      expect(scenario.created_via_ai).to be false
      expect(scenario.created_via_ai_token_count).to be_nil
    end

    it "persists nil when created_via_ai: true but no token_count supplied (graceful)" do
      post_scenario(created_via_ai: true)

      expect(response).to have_http_status(:created)
      body = JSON.parse(response.body)
      scenario = Scenario.find(body["scenario"]["id"])
      expect(scenario.created_via_ai).to be true
      expect(scenario.created_via_ai_token_count).to be_nil
    end
  end
end
