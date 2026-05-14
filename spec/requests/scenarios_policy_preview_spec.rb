# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "GET /scenarios/:id/policy_preview", type: :request do
  include AuthHelpers

  let!(:owner)   { create(:user) }
  let!(:stranger) { create(:user) }
  let!(:device)  { create(:device, user: owner) }

  before do
    device.update!(platform_name: "linux")
  end

  let(:owner_headers) {
    signed = sign_in_user(owner, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  }
  let(:stranger_headers) {
    signed = sign_in_user(stranger, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  }

  let!(:scenario) {
    Scenario.create!(
      user: owner,
      name: "PolicyTest",
      command_steps: [
        { binary: "ls",     args: ["-la"], cwd: "/tmp" },
        { binary: "weirdo", args: [],       cwd: "/tmp" }
      ]
    )
  }

  it "returns per-step verdicts using platform-specific resolution (POLICY-01)" do
    get "/scenarios/#{scenario.id}/policy_preview", headers: owner_headers, params: { device_id: device.id }
    expect(response).to have_http_status(:ok)
    body = JSON.parse(response.body)
    expect(body["steps"].length).to eq(2)
    expect(body["steps"][0]["decision"]).to eq("allow")
    expect(body["steps"][0]["resolved_binary"]).to eq("/usr/bin/ls")
    # second step: unknown binary on linux pathmap → :needs_confirm / :unverified
    expect(body["steps"][1]["decision"]).to eq("needs_confirm")
  end

  it "returns current_policy_version matching CommandPolicy::VERSION" do
    get "/scenarios/#{scenario.id}/policy_preview", headers: owner_headers, params: { device_id: device.id }
    body = JSON.parse(response.body)
    expect(body["current_policy_version"]).to eq(CommandPolicy::VERSION)
  end

  it "returns policy_drift: true when a step's snapshot policy_version differs from current (POLICY-06)" do
    # Mutate snapshot directly in DB to simulate a stale policy version.
    scenario.reload
    drifted_steps = scenario.command_steps.map do |step|
      step = step.dup
      step["classified_intent_at_save"] = {
        "decision" => "allow",
        "reason" => "allowlisted",
        "policy_version" => "v0.0.0-old"
      }
      step
    end
    scenario.update_column(:command_steps, drifted_steps)

    get "/scenarios/#{scenario.id}/policy_preview", headers: owner_headers, params: { device_id: device.id }
    body = JSON.parse(response.body)
    expect(body["policy_drift"]).to be(true)
  end

  it "returns 404 when stranger (not in visible_to scope) tries to preview (SHARE-05)" do
    get "/scenarios/#{scenario.id}/policy_preview", headers: stranger_headers, params: { device_id: device.id }
    expect(response).to have_http_status(:not_found)
  end
end
