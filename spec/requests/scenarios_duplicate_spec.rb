# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "POST /scenarios/:id/duplicate (LIB-05/LIB-07)", type: :request do
  include AuthHelpers

  let!(:owner) { create(:user, plan: Plan.find_by(name: "pro") || create(:plan)) }
  let(:owner_headers) {
    signed = sign_in_user(owner, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  }

  let!(:src) {
    Scenario.create!(
      user: owner,
      name: "Routine",
      command_steps: [
        { binary: "ls",   args: ["-la"], cwd: "/tmp" },
        { binary: "ps",   args: ["aux"], cwd: "/" }
      ]
    )
  }

  it "bumps (copy) suffix through (copy 2) and (copy 3)" do
    post "/scenarios/#{src.id}/duplicate", headers: owner_headers
    expect(response).to have_http_status(:created)
    data1 = expect_success_envelope
    expect(data1["scenario"]["name"]).to eq("Routine (copy)")

    post "/scenarios/#{src.id}/duplicate", headers: owner_headers
    data2 = expect_success_envelope
    expect(data2["scenario"]["name"]).to eq("Routine (copy 2)")

    post "/scenarios/#{src.id}/duplicate", headers: owner_headers
    data3 = expect_success_envelope
    expect(data3["scenario"]["name"]).to eq("Routine (copy 3)")
  end

  it "assigns fresh per-step UUIDs (LIB-07)" do
    src.reload
    original_ids = src.command_steps.map { |s| s["id"] }
    post "/scenarios/#{src.id}/duplicate", headers: owner_headers
    data = expect_success_envelope
    copy_ids = data["scenario"]["command_steps"].map { |s| s["id"] }
    expect(copy_ids).not_to include(*original_ids)
    expect(copy_ids).to all(match(/\A[0-9a-f-]{36}\z/i))
  end

  it "carries verdict_at_save on each duplicated step" do
    post "/scenarios/#{src.id}/duplicate", headers: owner_headers
    data = expect_success_envelope
    data["scenario"]["command_steps"].each do |s|
      expect(s).to have_key("verdict_at_save")
      expect(s["verdict_at_save"]).to have_key("decision")
    end
  end
end
