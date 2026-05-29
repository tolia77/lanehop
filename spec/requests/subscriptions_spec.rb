# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "/subscriptions", type: :request do
  include AuthHelpers

  let(:password) { "Password123" }
  let!(:free_plan)     { Plan.find_by(name: "free")     || create(:plan, :free) }
  let!(:pro_plan)      { Plan.find_by(name: "pro")      || create(:plan) }
  let!(:advanced_plan) { Plan.find_by(name: "advanced") || create(:plan, :advanced) }
  let!(:user)          { create(:user, plan: free_plan, password: password) }

  def auth_for(u)
    signed = sign_in_user(u, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  # Stub LiqPay ENV keys so LiqPayClient.new doesn't raise in checkout tests.
  # Sets both [] and fetch variants so the controller guard and client both work.
  def with_liqpay_keys
    allow(ENV).to receive(:[]).and_call_original
    allow(ENV).to receive(:[]).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
    allow(ENV).to receive(:fetch).and_call_original
    allow(ENV).to receive(:fetch).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
    allow(ENV).to receive(:fetch).with("LIQPAY_PRIVATE_KEY").and_return("test_priv")
    allow(ENV).to receive(:fetch).with("LIQPAY_SANDBOX", "0").and_return("0")
  end

  # ─────────────────────────────────────────────────────────────────────────────
  # POST /subscriptions/checkout
  # ─────────────────────────────────────────────────────────────────────────────

  describe "POST /subscriptions/checkout" do
    context "when LiqPay keys are configured" do
      before { with_liqpay_keys }

      context "with a paid plan" do
        it "returns 200 with data, signature, and action_url" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          expect(response).to have_http_status(:ok)
          body = JSON.parse(response.body)
          expect(body).to have_key("data")
          expect(body).to have_key("signature")
          expect(body).to have_key("action_url")
        end

        it "creates a pending subscription row" do
          headers = auth_for(user)
          expect {
            post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          }.to change(Subscription, :count).by(1)

          sub = user.subscriptions.last
          expect(sub.state).to eq("pending")
        end

        it "sets liqpay_order_id to the subscription's own UUID" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          sub = user.subscriptions.last
          expect(sub.liqpay_order_id).to eq(sub.id)
        end

        it "assigns the subscription to current_user with the chosen plan" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          sub = user.subscriptions.last
          expect(sub.user_id).to eq(user.id)
          expect(sub.plan_id).to eq(pro_plan.id)
        end

        it "never sets the subscription state to active" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          sub = user.subscriptions.last
          expect(sub.state).not_to eq("active")
        end

        it "does not change current_user.plan (sole-activation-path invariant)" do
          headers = auth_for(user)
          original_plan_id = user.plan_id
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          expect(user.reload.plan_id).to eq(original_plan_id)
        end

        it "does not include the private key in the response" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          body = response.body
          expect(body).not_to include("test_priv")
          expect(body).not_to include("LIQPAY_PRIVATE_KEY")
        end

        it "action_url is the LiqPay checkout URL" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          body = JSON.parse(response.body)
          expect(body["action_url"]).to eq("https://www.liqpay.ua/api/3/checkout")
        end

        it "returns 401 without auth headers" do
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, as: :json
          expect(response).to have_http_status(:unauthorized)
        end
      end

      context "with the free plan" do
        it "returns 422 and creates no subscription row" do
          headers = auth_for(user)
          expect {
            post checkout_subscriptions_path, params: { plan_id: free_plan.id }, headers: headers, as: :json
          }.not_to change(Subscription, :count)

          expect(response).to have_http_status(:unprocessable_entity)
          body = JSON.parse(response.body)
          expect(body["error"]).to include("Free plan")
        end
      end
    end

    context "when LiqPay keys are missing" do
      before do
        allow(ENV).to receive(:[]).and_call_original
        allow(ENV).to receive(:[]).with("LIQPAY_PUBLIC_KEY").and_return(nil)
      end

      it "returns 503 service_unavailable" do
        headers = auth_for(user)
        post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
        expect(response).to have_http_status(:service_unavailable)
        body = JSON.parse(response.body)
        expect(body["error"]).to include("LiqPay")
      end
    end
  end

  # ─────────────────────────────────────────────────────────────────────────────
  # GET /subscriptions/status
  # ─────────────────────────────────────────────────────────────────────────────

  describe "GET /subscriptions/status" do
    it "returns 401 without auth headers" do
      get status_subscriptions_path, as: :json
      expect(response).to have_http_status(:unauthorized)
    end

    context "when user has no subscription" do
      it "returns 404 with a stable error body" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        expect(response).to have_http_status(:not_found)
        body = JSON.parse(response.body)
        expect(body).to have_key("error")
      end
    end

    context "when user has a pending subscription" do
      let!(:subscription) do
        sub = create(:subscription, user: user, plan: pro_plan, state: :pending)
        sub.update!(liqpay_order_id: sub.id)
        sub
      end

      it "returns 200" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        expect(response).to have_http_status(:ok)
      end

      it "returns state, plan_name, period_end, scheduled_plan, price, currency" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        body = JSON.parse(response.body)
        expect(body).to have_key("state")
        expect(body).to have_key("plan_name")
        expect(body).to have_key("period_end")
        expect(body).to have_key("scheduled_plan")
        expect(body).to have_key("price")
        expect(body).to have_key("currency")
      end

      it "returns correct values for the D-16 contract fields" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        body = JSON.parse(response.body)
        expect(body["state"]).to eq("pending")
        expect(body["plan_name"]).to eq("pro")
        expect(body["price"]).to eq(19900)
        expect(body["currency"]).to eq("UAH")
        expect(body["scheduled_plan"]).to be_nil
      end
    end

    context "when user has an active subscription with a scheduled downgrade" do
      let!(:subscription) do
        sub = create(:subscription, user: user, plan: pro_plan, state: :active,
                     scheduled_plan: free_plan,
                     period_end: 1.month.from_now)
        sub.update!(liqpay_order_id: sub.id)
        sub
      end

      it "returns the scheduled_plan name" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        body = JSON.parse(response.body)
        expect(body["scheduled_plan"]).to eq("free")
        expect(body["state"]).to eq("active")
      end

      it "returns period_end" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        body = JSON.parse(response.body)
        expect(body["period_end"]).to be_present
      end
    end

    context "when user has multiple subscriptions" do
      it "returns the most recently created one" do
        old_sub = create(:subscription, user: user, plan: pro_plan, state: :cancelled,
                         created_at: 2.months.ago)
        old_sub.update!(liqpay_order_id: old_sub.id)

        new_sub = create(:subscription, user: user, plan: advanced_plan, state: :active,
                         created_at: 1.day.ago)
        new_sub.update!(liqpay_order_id: new_sub.id)

        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        body = JSON.parse(response.body)
        expect(body["plan_name"]).to eq("advanced")
        expect(body["state"]).to eq("active")
      end
    end
  end
end
