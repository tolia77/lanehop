# frozen_string_literal: true

require "rails_helper"

# POST /liqpay/callback — unauthenticated, signature-verified endpoint (PAY-02).
#
# The controller always returns 200 (head :ok) regardless of outcome:
#   - Invalid signature  → 200, no state change (T-31-13)
#   - Unknown order_id   → 200, ProcessLiqPayCallback logs + no-ops
#   - Valid callback     → 200, subscription transitioned
#   - Internal error     → 200, exception rescued (Pitfall 2)
#
# No Authorization / Refresh-Token headers needed (anonymous endpoint).

RSpec.describe "POST /liqpay/callback", type: :request do
  let(:private_key) { "test_private_key_liqpay" }
  let(:public_key)  { "test_public_key_liqpay" }

  before do
    allow(ENV).to receive(:fetch).and_call_original
    allow(ENV).to receive(:fetch).with("LIQPAY_PRIVATE_KEY").and_return(private_key)
    allow(ENV).to receive(:fetch).with("LIQPAY_PUBLIC_KEY").and_return(public_key)
    allow(ENV).to receive(:fetch).with("LIQPAY_SANDBOX", "0").and_return("0")
  end

  # Helper: sign a callback payload hash the same way LiqPay would.
  def signed_callback(payload_hash)
    data      = Base64.strict_encode64(payload_hash.to_json)
    signature = Base64.strict_encode64(Digest::SHA1.digest("#{private_key}#{data}#{private_key}"))
    { data: data, signature: signature }
  end

  describe "invalid signature" do
    it "returns 200 and does not change subscription state" do
      free_plan = Plan.find_by(name: "free") || create(:plan, :free)
      user = create(:user, plan: free_plan)
      pro_plan = Plan.find_by(name: "pro") || create(:plan)
      subscription = create(:subscription, user: user, plan: pro_plan, state: :pending,
                            liqpay_order_id: SecureRandom.uuid)

      post liqpay_callback_path, params: { data: "bad_data", signature: "bad_signature" }

      expect(response).to have_http_status(:ok)
      expect(subscription.reload.state).to eq("pending")
    end

    it "returns 200 even with completely bogus params" do
      post liqpay_callback_path, params: { data: "!!!", signature: "!!!" }
      expect(response).to have_http_status(:ok)
    end
  end

  describe "valid signature — known pending order" do
    let!(:free_plan) { Plan.find_by(name: "free") || create(:plan, :free) }
    let!(:pro_plan)  { Plan.find_by(name: "pro")  || create(:plan) }
    let!(:user)       { create(:user, plan: free_plan) }
    let!(:subscription) do
      sub = create(:subscription, user: user, plan: pro_plan, state: :pending)
      sub.update!(liqpay_order_id: sub.id)
      sub
    end

    let(:subscribe_payload) do
      {
        "status"   => "subscribed",
        "action"   => "subscribe",
        "order_id" => subscription.liqpay_order_id,
        "token"    => "tok_abc123"
      }
    end

    it "returns 200" do
      post liqpay_callback_path, params: signed_callback(subscribe_payload)
      expect(response).to have_http_status(:ok)
    end

    it "transitions subscription from pending to active" do
      post liqpay_callback_path, params: signed_callback(subscribe_payload)
      expect(subscription.reload.state).to eq("active")
    end

    it "updates user plan_id to the subscription plan" do
      post liqpay_callback_path, params: signed_callback(subscribe_payload)
      expect(user.reload.plan_id).to eq(pro_plan.id)
    end

    it "appends a subscription_event" do
      expect {
        post liqpay_callback_path, params: signed_callback(subscribe_payload)
      }.to change { subscription.subscription_events.count }.by(1)
    end
  end

  describe "valid signature — sandbox status" do
    let!(:free_plan) { Plan.find_by(name: "free") || create(:plan, :free) }
    let!(:pro_plan)  { Plan.find_by(name: "pro")  || create(:plan) }
    let!(:user)      { create(:user, plan: free_plan) }
    let!(:subscription) do
      sub = create(:subscription, user: user, plan: pro_plan, state: :pending)
      sub.update!(liqpay_order_id: sub.id)
      sub
    end

    it "activates subscription on sandbox status" do
      payload = {
        "status"   => "sandbox",
        "action"   => "subscribe",
        "order_id" => subscription.liqpay_order_id,
        "token"    => "sandbox_tok"
      }
      post liqpay_callback_path, params: signed_callback(payload)
      expect(response).to have_http_status(:ok)
      expect(subscription.reload.state).to eq("active")
    end
  end

  describe "valid signature — unknown order_id" do
    it "returns 200 even for an order that doesn't exist" do
      payload = {
        "status"   => "subscribed",
        "action"   => "subscribe",
        "order_id" => SecureRandom.uuid,
        "token"    => "tok_unknown"
      }
      post liqpay_callback_path, params: signed_callback(payload)
      expect(response).to have_http_status(:ok)
    end
  end

  describe "error during processing" do
    it "returns 200 even when ProcessLiqPayCallback raises" do
      allow(ProcessLiqPayCallback).to receive(:call).and_raise(StandardError, "boom")

      free_plan = Plan.find_by(name: "free") || create(:plan, :free)
      user = create(:user, plan: free_plan)
      pro_plan = Plan.find_by(name: "pro") || create(:plan)
      sub = create(:subscription, user: user, plan: pro_plan, state: :pending)
      sub.update!(liqpay_order_id: sub.id)

      payload = {
        "status"   => "subscribed",
        "action"   => "subscribe",
        "order_id" => sub.liqpay_order_id,
        "token"    => "tok_err"
      }
      post liqpay_callback_path, params: signed_callback(payload)
      expect(response).to have_http_status(:ok)
    end
  end

  describe "no JWT required" do
    it "returns 200 without any Authorization header" do
      payload = {
        "status"   => "subscribed",
        "action"   => "subscribe",
        "order_id" => SecureRandom.uuid,
        "token"    => "tok_noauth"
      }
      # POST with no headers — must still succeed (not 401)
      post liqpay_callback_path, params: signed_callback(payload)
      expect(response).to have_http_status(:ok)
    end
  end
end
