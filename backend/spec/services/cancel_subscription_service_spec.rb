# frozen_string_literal: true

require "rails_helper"

RSpec.describe CancelSubscriptionService, type: :service do
  let!(:free_plan) { Plan.find_by(name: "free") || create(:plan, :free) }
  let!(:pro_plan)  { Plan.find_by(name: "pro")  || create(:plan) }

  # A paid subscription with a liqpay_token and liqpay_order_id present.
  let!(:paid_user) { create(:user, plan: pro_plan) }
  let!(:paid_sub) do
    create(:subscription, :active,
           user:             paid_user,
           plan:             pro_plan,
           liqpay_token:     "tok_test_123",
           liqpay_order_id:  "order_test_456")
  end

  # A comp subscription: admin-granted, no liqpay_token / no liqpay_order_id.
  let!(:comp_user) { create(:user, plan: pro_plan) }
  let!(:comp_sub) do
    create(:subscription, :active,
           user:             comp_user,
           plan:             pro_plan,
           liqpay_token:     nil,
           liqpay_order_id:  nil)
  end

  # Silence real LiqPay ENV wiring so stubs are not overridden by env guards
  before do
    allow(ENV).to receive(:[]).and_call_original
    allow(ENV).to receive(:fetch).and_call_original
    allow(ENV).to receive(:[]).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
    allow(ENV).to receive(:fetch).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
    allow(ENV).to receive(:fetch).with("LIQPAY_PRIVATE_KEY").and_return("test_priv")
    allow(ENV).to receive(:fetch).with("LIQPAY_SANDBOX", "0").and_return("0")
  end

  # ──────────────────────────────────────────────────────────────────────────────
  # LiqPay call — token-bearing rows
  # ──────────────────────────────────────────────────────────────────────────────

  describe "when liqpay_token is present (paid subscription)" do
    it "calls LiqPayClient#api_call with 'unsubscribe' and the order_id (immediate: false)" do
      expect_any_instance_of(LiqPayClient)
        .to receive(:api_call)
        .with("unsubscribe", "order_id" => paid_sub.liqpay_order_id)
        .and_return({ "result" => "ok" })

      described_class.call(paid_sub, immediate: false)
    end

    it "calls LiqPayClient#api_call with 'unsubscribe' and the order_id (immediate: true)" do
      expect_any_instance_of(LiqPayClient)
        .to receive(:api_call)
        .with("unsubscribe", "order_id" => paid_sub.liqpay_order_id)
        .and_return({ "result" => "ok" })

      described_class.call(paid_sub, immediate: true)
    end

    it "transitions the subscription to cancelled after a successful LiqPay call" do
      allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "result" => "ok" })

      described_class.call(paid_sub, immediate: false)

      expect(paid_sub.reload.state).to eq("cancelled")
    end

    it "transitions the subscription to cancelled after a successful LiqPay call (immediate: true)" do
      allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "result" => "ok" })

      described_class.call(paid_sub, immediate: true)

      expect(paid_sub.reload.state).to eq("cancelled")
    end
  end

  # ──────────────────────────────────────────────────────────────────────────────
  # No LiqPay call — comp rows (nil liqpay_token)
  # ──────────────────────────────────────────────────────────────────────────────

  describe "when liqpay_token is nil (comp subscription)" do
    it "does NOT call LiqPayClient#api_call" do
      expect_any_instance_of(LiqPayClient).not_to receive(:api_call)

      described_class.call(comp_sub)
    end

    it "still runs cancel! and transitions the subscription to cancelled" do
      described_class.call(comp_sub)

      expect(comp_sub.reload.state).to eq("cancelled")
    end
  end

  # ──────────────────────────────────────────────────────────────────────────────
  # Error propagation
  # ──────────────────────────────────────────────────────────────────────────────

  describe "Faraday::Error propagation" do
    it "propagates a Faraday::Error raised by LiqPayClient" do
      allow_any_instance_of(LiqPayClient)
        .to receive(:api_call)
        .and_raise(Faraday::Error, "connection failed")

      expect {
        described_class.call(paid_sub, immediate: false)
      }.to raise_error(Faraday::Error, /connection failed/)
    end

    it "raises and leaves the subscription active when LiqPay refuses to unsubscribe" do
      allow_any_instance_of(LiqPayClient)
        .to receive(:api_call)
        .and_return({ "status" => "error", "err_code" => "err_access" })

      expect { described_class.call(paid_sub) }.to raise_error(Faraday::Error)
      expect(paid_sub.reload.state).to eq("active")
    end

    it "does NOT run cancel! when LiqPay raises (error propagates before cancel!)" do
      allow_any_instance_of(LiqPayClient)
        .to receive(:api_call)
        .and_raise(Faraday::Error, "connection failed")

      begin
        described_class.call(paid_sub, immediate: false)
      rescue Faraday::Error
        nil
      end

      # subscription must NOT have transitioned — still active
      expect(paid_sub.reload.state).to eq("active")
    end
  end

  # ──────────────────────────────────────────────────────────────────────────────
  # cancel! always runs after successful / skipped unsubscribe
  # ──────────────────────────────────────────────────────────────────────────────

  describe "cancel! always runs after a successful or skipped unsubscribe" do
    it "cancel! runs after a successful LiqPay unsubscribe" do
      allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "result" => "ok" })

      expect(paid_sub).to receive(:cancel!).and_call_original

      described_class.call(paid_sub)

      expect(paid_sub.reload.state).to eq("cancelled")
    end

    it "cancel! runs when there is no LiqPay call (comp row)" do
      expect(comp_sub).to receive(:cancel!).and_call_original

      described_class.call(comp_sub)

      expect(comp_sub.reload.state).to eq("cancelled")
    end
  end
end
