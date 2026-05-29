# frozen_string_literal: true

# Spec: Plan Limit 402 Envelope Contract
# ----------------------------------------
# Asserts that the unified plan_limit_reached envelope (D-01..D-04, ENF-06)
# is emitted with the exact key set on HTTP 402 Payment Required.
#
# The device-create gate that exercises this contract lands in Plan 03.
# Until then, the gate-specific example is explicitly skipped so CI stays green.
#
# The shared example group can be reused by Plan 03's device spec to DRY up
# the envelope-shape assertion.

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.shared_examples "a plan_limit_reached 402 envelope" do |limit_name:, expected_limit:, expect_reset_at: false|
  it "returns HTTP 402" do
    expect(response).to have_http_status(:payment_required)
  end

  it "sets error to plan_limit_reached" do
    body = JSON.parse(response.body)
    expect(body["error"]).to eq("plan_limit_reached")
  end

  it "sets limit_name to #{limit_name}" do
    body = JSON.parse(response.body)
    expect(body["limit_name"]).to eq(limit_name)
  end

  it "sets limit to #{expected_limit.inspect}" do
    body = JSON.parse(response.body)
    expect(body["limit"]).to eq(expected_limit)
  end

  it "includes current usage" do
    body = JSON.parse(response.body)
    expect(body).to have_key("current")
  end

  it "includes plan_name" do
    body = JSON.parse(response.body)
    expect(body).to have_key("plan_name")
  end

  if expect_reset_at
    it "includes reset_at for AI daily limit" do
      body = JSON.parse(response.body)
      expect(body).to have_key("reset_at")
    end
  else
    it "omits reset_at for count/sharing limits" do
      body = JSON.parse(response.body)
      expect(body).not_to have_key("reset_at")
    end
  end

  it "carries exactly the correct D-03 keys (no extra keys)" do
    body = JSON.parse(response.body)
    required_keys = %w[error limit_name limit current plan_name]
    expect(body.keys).to include(*required_keys)
    # reset_at is the only optional key — disallow anything else
    allowed_keys = required_keys + ["reset_at"]
    unexpected = body.keys - allowed_keys
    expect(unexpected).to be_empty, "unexpected keys in envelope: #{unexpected.inspect}"
  end
end

RSpec.describe "Plan limit 402 envelope (device_limit gate)", type: :request do
  include AuthHelpers

  let(:password) { "Password123" }
  # Free tier: device_limit = 2 (PlanEntitlements::PLAN_LIMITS["free"])
  let!(:free_user) { create(:user, plan_name: "free", password: password) }

  # Pre-populate 2 devices so the user is at the Free limit
  before do
    create_list(:device, 2, user: free_user)
  end

  describe "POST /devices when free user is at device limit", skip: "device_limit gate lands in Plan 03" do
    before do
      signed = sign_in_user(free_user, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])
      post devices_url, params: { name: "ExtraDevice" }, headers: headers, as: :json
    end

    include_examples "a plan_limit_reached 402 envelope",
                     limit_name:      "device_limit",
                     expected_limit:  2,
                     expect_reset_at: false
  end
end
