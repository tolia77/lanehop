# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "/scenario_runs", type: :request do
  include AuthHelpers

  let!(:owner) { create(:user) }
  let!(:other) { create(:user) }
  let!(:admin) { create(:user, :admin) }

  def headers_for(u)
    signed = sign_in_user(u, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  let(:owner_headers) { headers_for(owner) }
  let(:other_headers) { headers_for(other) }
  let(:admin_headers) { headers_for(admin) }

  describe "GET /scenario_runs" do
    it "returns empty array when no runs exist" do
      get "/scenario_runs", headers: owner_headers
      expect(response).to have_http_status(:ok)
      body = JSON.parse(response.body)
      expect(body["scenario_runs"]).to eq([])
    end

    it "returns only the current_user's runs" do
      ScenarioRun.create!(user: owner, scenario_name_snapshot: "Mine", step_count: 1, started_at: 1.hour.ago, status: "completed")
      ScenarioRun.create!(user: other, scenario_name_snapshot: "Theirs", step_count: 1, started_at: 1.hour.ago, status: "completed")
      get "/scenario_runs", headers: owner_headers
      body = JSON.parse(response.body)
      names = body["scenario_runs"].map { |r| r["scenario_name_snapshot"] }
      expect(names).to eq(["Mine"])
    end
  end

  describe "GET /scenario_runs/:id" do
    let!(:other_run) {
      ScenarioRun.create!(user: other, scenario_name_snapshot: "OtherRun", step_count: 1, started_at: 1.hour.ago, status: "completed")
    }

    it "returns 404 for cross-user access (AUDIT-05 GDPR posture, not 403)" do
      get "/scenario_runs/#{other_run.id}", headers: owner_headers
      expect(response).to have_http_status(:not_found)
    end
  end

  describe "DELETE /scenario_runs/:id" do
    let!(:run) {
      ScenarioRun.create!(user: owner, scenario_name_snapshot: "DelRun", step_count: 2, started_at: 1.hour.ago, status: "completed")
    }
    let!(:step1) {
      ScenarioRunStep.create!(scenario_run: run, step_index: 0, binary_snapshot: "ls", status: "success")
    }
    let!(:step2) {
      ScenarioRunStep.create!(scenario_run: run, step_index: 1, binary_snapshot: "ps", status: "success")
    }

    it "deletes one run and cascade-deletes its scenario_run_steps" do
      expect {
        delete "/scenario_runs/#{run.id}", headers: owner_headers
      }.to change(ScenarioRun, :count).by(-1)
        .and change(ScenarioRunStep, :count).by(-2)
      expect(response).to have_http_status(:no_content)
    end
  end

  describe "DELETE /scenario_runs (destroy_all)" do
    before do
      3.times { ScenarioRun.create!(user: owner, scenario_name_snapshot: "Mine", step_count: 1, started_at: 1.hour.ago, status: "completed") }
      2.times { ScenarioRun.create!(user: other, scenario_name_snapshot: "Theirs", step_count: 1, started_at: 1.hour.ago, status: "completed") }
    end

    it "deletes ALL current_user's runs without touching other users' runs" do
      expect {
        delete "/scenario_runs/destroy_all", headers: owner_headers
      }.to change { ScenarioRun.where(user: owner).count }.from(3).to(0)
      expect(response).to have_http_status(:no_content)
      expect(ScenarioRun.where(user: other).count).to eq(2)
    end

    it "admin invoking destroy_all only deletes admin's own runs (cannot mass-purge others)" do
      ScenarioRun.create!(user: admin, scenario_name_snapshot: "AdminOwn", step_count: 1, started_at: 1.hour.ago, status: "completed")
      delete "/scenario_runs/destroy_all", headers: admin_headers
      expect(response).to have_http_status(:no_content)
      expect(ScenarioRun.where(user: admin).count).to eq(0)
      expect(ScenarioRun.where(user: owner).count).to eq(3)
      expect(ScenarioRun.where(user: other).count).to eq(2)
    end
  end
end
