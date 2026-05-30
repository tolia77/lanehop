# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "/plans", type: :request do
  include AuthHelpers

  let(:password) { "Password123" }

  # Resolve seeded plans or create them so specs run against a known set.
  let!(:free_plan)     { Plan.find_by(name: "free")     || create(:plan, :free) }
  let!(:pro_plan)      { Plan.find_by(name: "pro")      || create(:plan) }
  let!(:advanced_plan) { Plan.find_by(name: "advanced") || create(:plan, :advanced) }
  let!(:business_plan) { Plan.find_by(name: "business") || create(:plan, :business) }

  let!(:user) { create(:user, plan: free_plan, password: password) }

  def auth_for(u)
    signed = sign_in_user(u, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  describe "GET /plans" do
    context "when authenticated" do
      it "returns 200 with a plans array" do
        get plans_path, headers: auth_for(user)

        expect(response).to have_http_status(:ok)
        body = JSON.parse(response.body)
        expect(body).to have_key("plans")
        expect(body["plans"]).to be_an(Array)
      end

      it "returns exactly the four seeded plans" do
        get plans_path, headers: auth_for(user)

        body = JSON.parse(response.body)
        names = body["plans"].map { |p| p["name"] }
        expect(names).to match_array(%w[free pro advanced business])
      end

      it "returns plans with id, name, monthly_price, and currency" do
        get plans_path, headers: auth_for(user)

        body = JSON.parse(response.body)
        body["plans"].each do |plan|
          expect(plan["id"]).to be_present
          expect(plan["name"]).to be_in(%w[free pro advanced business])
          expect(plan["monthly_price"]).to be_a(Integer)
          expect(plan["currency"]).to be_present
        end
      end

      it "returns plans ordered by monthly_price ascending (free first, business last)" do
        get plans_path, headers: auth_for(user)

        body = JSON.parse(response.body)
        prices = body["plans"].map { |p| p["monthly_price"] }
        expect(prices).to eq(prices.sort)
        expect(body["plans"].first["name"]).to eq("free")
        expect(body["plans"].last["name"]).to eq("business")
      end
    end

    context "when unauthenticated" do
      it "returns 401" do
        get plans_path

        expect(response).to have_http_status(:unauthorized)
      end
    end
  end
end
