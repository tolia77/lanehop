# frozen_string_literal: true

require "rails_helper"

RSpec.describe ProcessLiqPayCallback, type: :model do
  # Plans are seeded inline in the migration but schema.rb does not capture seed rows.
  # Use find_or_create to ensure they exist in the test DB regardless of setup method.
  let(:free_plan) { Plan.find_by(name: "free")  || create(:plan, :free) }
  let(:pro_plan)  { Plan.find_by(name: "pro")   || create(:plan) }

  let(:user) { create(:user, plan: free_plan) }
  let(:subscription) do
    create(:subscription, user: user, plan: pro_plan, state: :pending,
           liqpay_order_id: "order-123")
  end

  # Call subscription to materialise it before each example
  before { subscription }

  def subscribe_payload(status: "subscribed", token: "tok_abc")
    {
      "status"   => status,
      "action"   => "subscribe",
      "order_id" => "order-123",
      "token"    => token
    }
  end

  def recurring_payload(period_end: 1.month.from_now.iso8601)
    {
      "status"   => "success",
      "action"   => "regular",
      "order_id" => "order-123",
      "end_date" => period_end
    }
  end

  def failure_payload
    {
      "status"   => "failure",
      "action"   => "subscribe",
      "order_id" => "order-123"
    }
  end

  def unsubscribe_payload
    {
      "status"   => "unsubscribed",
      "action"   => "subscribe",
      "order_id" => "order-123"
    }
  end

  # ── subscribed / sandbox ──────────────────────────────────────────────────

  describe "subscribed callback" do
    it "transitions pending → active" do
      described_class.call(subscribe_payload)
      expect(subscription.reload.state).to eq("active")
    end

    it "sets user.plan_id to the subscription's plan" do
      described_class.call(subscribe_payload)
      expect(user.reload.plan).to eq(pro_plan)
    end

    it "sets liqpay_token on the subscription" do
      described_class.call(subscribe_payload(token: "my_token"))
      expect(subscription.reload.liqpay_token).to eq("my_token")
    end

    it "appends a 'subscribed' subscription_event" do
      described_class.call(subscribe_payload)
      expect(subscription.subscription_events.count).to eq(1)
      expect(subscription.subscription_events.first.event_type).to eq("subscribed")
    end

    it "is idempotent — second identical payload does not change subscription_events.count" do
      described_class.call(subscribe_payload)
      expect { described_class.call(subscribe_payload) }
        .not_to change { subscription.subscription_events.count }
    end

    it "also accepts 'sandbox' status (for sandbox payments)" do
      described_class.call(subscribe_payload(status: "sandbox"))
      expect(subscription.reload.state).to eq("active")
    end
  end

  # ── recurring success ─────────────────────────────────────────────────────

  describe "recurring success callback" do
    context "when subscription is active" do
      before do
        subscription.update!(state: :active, liqpay_token: "tok_existing",
                             period_start: 1.month.ago, period_end: Time.current)
      end

      it "keeps state as active" do
        described_class.call(recurring_payload)
        expect(subscription.reload.state).to eq("active")
      end

      it "extends period_end" do
        new_end = 2.months.from_now
        described_class.call(recurring_payload(period_end: new_end.iso8601))
        expect(subscription.reload.period_end).to be_within(5.seconds).of(new_end)
      end

      it "appends a 'renewed' subscription_event" do
        described_class.call(recurring_payload)
        expect(subscription.subscription_events.last.event_type).to eq("renewed")
      end

      it "does not create a new subscription row" do
        expect { described_class.call(recurring_payload) }
          .not_to change { Subscription.count }
      end
    end

    context "when subscription is past_due" do
      before do
        subscription.update!(state: :past_due, liqpay_token: "tok_existing",
                             period_start: 2.months.ago, period_end: 1.month.ago)
      end

      it "transitions past_due → active" do
        described_class.call(recurring_payload)
        expect(subscription.reload.state).to eq("active")
      end

      it "extends period_end" do
        new_end = 1.month.from_now
        described_class.call(recurring_payload(period_end: new_end.iso8601))
        expect(subscription.reload.period_end).to be_within(5.seconds).of(new_end)
      end

      it "appends a 'renewed' subscription_event" do
        described_class.call(recurring_payload)
        expect(subscription.subscription_events.last.event_type).to eq("renewed")
      end
    end

    context "when subscription is in an unhandled state" do
      before { subscription.update!(state: :cancelled) }

      it "does not change state" do
        described_class.call(recurring_payload)
        expect(subscription.reload.state).to eq("cancelled")
      end
    end
  end

  # ── payment failure ───────────────────────────────────────────────────────

  describe "payment failure callback" do
    context "when subscription is active" do
      before { subscription.update!(state: :active) }

      it "transitions active → past_due" do
        described_class.call(failure_payload)
        expect(subscription.reload.state).to eq("past_due")
      end

      it "appends a 'payment_failed' event" do
        described_class.call(failure_payload)
        expect(subscription.subscription_events.last.event_type).to eq("payment_failed")
      end
    end

    context "when subscription is pending" do
      it "transitions pending → cancelled" do
        described_class.call(failure_payload)
        expect(subscription.reload.state).to eq("cancelled")
      end
    end

    context "with 'error' status" do
      it "also handles 'error' status as a failure" do
        payload = failure_payload.merge("status" => "error")
        subscription.update!(state: :active)
        described_class.call(payload)
        expect(subscription.reload.state).to eq("past_due")
      end
    end
  end

  # ── unsubscribe ───────────────────────────────────────────────────────────

  describe "unsubscribe callback" do
    context "when subscription is upgrading (D-13 guard)" do
      before do
        subscription.update!(state: :upgrading)
        user.update!(plan: pro_plan)  # user already on new plan mid-upgrade
      end

      it "transitions upgrading → cancelled" do
        described_class.call(unsubscribe_payload)
        expect(subscription.reload.state).to eq("cancelled")
      end

      it "does NOT revert user.plan_id to Free" do
        described_class.call(unsubscribe_payload)
        expect(user.reload.plan).to eq(pro_plan)
      end

      it "appends a 'cancelled' event" do
        described_class.call(unsubscribe_payload)
        expect(subscription.subscription_events.last.event_type).to eq("cancelled")
      end
    end

    context "when subscription is active" do
      before do
        subscription.update!(state: :active)
        user.update!(plan: pro_plan)
      end

      it "transitions active → cancelled" do
        described_class.call(unsubscribe_payload)
        expect(subscription.reload.state).to eq("cancelled")
      end

      it "does NOT revert user.plan_id (plan kept until period end)" do
        described_class.call(unsubscribe_payload)
        expect(user.reload.plan).to eq(pro_plan)
      end

      it "appends a 'cancelled' event" do
        described_class.call(unsubscribe_payload)
        expect(subscription.subscription_events.last.event_type).to eq("cancelled")
      end
    end
  end

  # ── unknown order_id ─────────────────────────────────────────────────────

  describe "unknown order_id" do
    it "logs a warning and does not raise" do
      payload = { "status" => "subscribed", "order_id" => "nonexistent-order" }
      expect(Rails.logger).to receive(:warn).with(/unknown order_id/)
      expect { described_class.call(payload) }.not_to raise_error
    end

    it "does not change any subscription state" do
      payload = { "status" => "subscribed", "order_id" => "nonexistent-order" }
      allow(Rails.logger).to receive(:warn)
      expect { described_class.call(payload) }.not_to change { subscription.reload.state }
    end
  end

  # ── subscription_event audit fields ──────────────────────────────────────

  describe "subscription_event audit fields" do
    it "records from_state and to_state on the event" do
      described_class.call(subscribe_payload)
      event = subscription.subscription_events.first
      expect(event.from_state).to eq("pending")
      expect(event.to_state).to eq("active")
    end

    it "stores liqpay_payload in event metadata" do
      described_class.call(subscribe_payload)
      event = subscription.subscription_events.first
      expect(event.metadata["liqpay_payload"]).to include("order_id" => "order-123")
    end
  end

  # ── period_end fallback ───────────────────────────────────────────────────

  describe "period_end_from_payload" do
    it "falls back to date_next when end_date is absent" do
      payload = subscribe_payload.merge("date_next" => 1.month.from_now.iso8601)
      described_class.call(payload)
      expect(subscription.reload.period_end).to be_within(5.seconds).of(1.month.from_now)
    end

    it "falls back to 1.month.from_now when neither end_date nor date_next is present" do
      allow(Rails.logger).to receive(:warn)
      described_class.call(subscribe_payload)
      expect(subscription.reload.period_end).to be_within(5.seconds).of(1.month.from_now)
    end

    # LiqPay sends dates as epoch-milliseconds INTEGERS (not strings). This previously
    # raised "no implicit conversion of Integer into String" and rolled back activation.
    it "parses an integer epoch-millisecond end_date" do
      target = 1.month.from_now
      payload = subscribe_payload.merge("end_date" => (target.to_f * 1000).to_i)
      described_class.call(payload)
      expect(subscription.reload.period_end).to be_within(5.seconds).of(target)
    end

    it "parses a numeric-string epoch-millisecond end_date" do
      target = 1.month.from_now
      payload = subscribe_payload.merge("end_date" => (target.to_f * 1000).to_i.to_s)
      described_class.call(payload)
      expect(subscription.reload.period_end).to be_within(5.seconds).of(target)
    end

    it "activates (does not roll back) on an integer-date subscribe callback" do
      payload = subscribe_payload.merge("end_date" => (1.month.from_now.to_f * 1000).to_i)
      described_class.call(payload)
      expect(subscription.reload.state).to eq("active")
    end

    # LiqPay sandbox returns end_date == the charge time (a zero-length period). Trusting it
    # verbatim presents as "renews today" and gets auto-expired by the reconciliation job.
    # A present-but-non-future end_date must fall through to the 1.month.from_now projection.
    it "falls back to 1.month.from_now when end_date is not in the future (sandbox)" do
      allow(Rails.logger).to receive(:warn)
      payload = subscribe_payload.merge("end_date" => (Time.current.to_f * 1000).to_i)
      described_class.call(payload)
      expect(subscription.reload.period_end).to be_within(5.seconds).of(1.month.from_now)
    end

    it "ignores a past date_next and projects a future period_end" do
      allow(Rails.logger).to receive(:warn)
      payload = subscribe_payload.merge("date_next" => 1.day.ago.iso8601)
      described_class.call(payload)
      expect(subscription.reload.period_end).to be_within(5.seconds).of(1.month.from_now)
    end
  end
end
