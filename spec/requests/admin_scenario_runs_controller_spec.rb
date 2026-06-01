# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "GET /admin/scenario-runs", type: :request do
  include AuthHelpers

  let!(:admin)  { create(:user, :admin) }
  let!(:client) { create(:user) }
  let!(:device) { create(:device, user: client) }

  def headers_for(u)
    signed = sign_in_user(u, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  describe "authorization" do
    it "returns 403 for non-admin" do
      get "/admin/scenario-runs", headers: headers_for(client)
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end
  end

  describe "aggregates payload (AUDIT-07, SAFETY-06)" do
    let(:day) { Date.current }

    before do
      2.times do
        ScenarioRun.create!(
          user: client,
          device: device,
          scenario_name_snapshot: "Daily routine",
          step_count: 1,
          started_at: day.beginning_of_day + 1.hour,
          status: "completed"
        )
      end
      ScenarioRun.create!(
        user: client,
        device: device,
        scenario_name_snapshot: "Daily routine",
        step_count: 1,
        started_at: day.beginning_of_day + 2.hours,
        status: "failed"
      )
    end

    it "returns aggregates grouped by (user_id, device_id, status, day) with count" do
      get "/admin/scenario-runs", headers: headers_for(admin)
      expect(response).to have_http_status(:ok)
      expect_success_envelope

      body = json_body["data"]
      expect(body).to be_an(Array)
      completed_row = body.find { |r| r["status"] == "completed" && r["user_id"] == client.id }
      expect(completed_row).not_to be_nil
      expect(completed_row.keys).to include("user_id", "device_id", "status", "day", "count")
      expect(completed_row["count"]).to eq(2)
      failed_row = body.find { |r| r["status"] == "failed" && r["user_id"] == client.id }
      expect(failed_row["count"]).to eq(1)
    end

    it "response body NEVER contains scenario_name_snapshot (SAFETY-06)" do
      get "/admin/scenario-runs", headers: headers_for(admin)
      expect(response.body).not_to include("scenario_name_snapshot")
      expect(response.body).not_to include("Daily routine")
    end
  end
end
