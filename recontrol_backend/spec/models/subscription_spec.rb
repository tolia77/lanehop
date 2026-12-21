# frozen_string_literal: true

require "rails_helper"

RSpec.describe Subscription, type: :model do
  let(:user) { create(:user) }
  let(:plan) { Plan.find_by(name: "pro") }

  describe "enum states" do
    it "maps the six states to integers 0..5" do
      expect(described_class.states).to eq(
        "pending"    => 0,
        "active"     => 1,
        "upgrading"  => 2,
        "past_due"   => 3,
        "cancelled"  => 4,
        "expired"    => 5
      )
    end

    it "defaults state to pending" do
      sub = described_class.new(user: user, plan: plan)
      expect(sub.state).to eq("pending")
    end
  end

  describe "validations" do
    it "is valid with user, state, and plan" do
      sub = build(:subscription, user: user)
      expect(sub).to be_valid
    end

    it "requires plan association to be present" do
      sub = build(:subscription, user: user, plan: nil)
      expect(sub).not_to be_valid
      expect(sub.errors[:plan]).to be_present
    end
  end

  describe "partial unique index on liqpay_order_id" do
    it "allows two subscriptions with liqpay_order_id: nil" do
      create(:subscription, user: user, liqpay_order_id: nil)
      sub2 = build(:subscription, user: user, liqpay_order_id: nil)
      expect { sub2.save! }.not_to raise_error
    end

    it "raises ActiveRecord::RecordNotUnique for duplicate non-null liqpay_order_id" do
      create(:subscription, user: user, liqpay_order_id: "order-123")
      duplicate = build(:subscription, user: user, liqpay_order_id: "order-123")
      expect { duplicate.save! }.to raise_error(ActiveRecord::RecordNotUnique)
    end
  end

  describe "transition methods" do
    let(:period_start) { Time.current }
    let(:period_end)   { 1.month.from_now }
    let(:token)        { "tok_abc123" }

    describe "#activate!" do
      it "transitions a pending subscription to active" do
        sub = create(:subscription, user: user, plan: plan, state: :pending)
        sub.activate!(token: token, period_start: period_start, period_end: period_end)
        expect(sub.reload.state).to eq("active")
      end

      it "sets liqpay_token, period_start, and period_end" do
        sub = create(:subscription, user: user, plan: plan, state: :pending)
        sub.activate!(token: token, period_start: period_start, period_end: period_end)
        sub.reload
        expect(sub.liqpay_token).to eq(token)
        expect(sub.period_start).to be_within(1.second).of(period_start)
        expect(sub.period_end).to be_within(1.second).of(period_end)
      end

      it "transitions a past_due subscription back to active" do
        sub = create(:subscription, user: user, plan: plan, state: :past_due)
        sub.activate!(token: token, period_start: period_start, period_end: period_end)
        expect(sub.reload.state).to eq("active")
      end
    end

    describe "#mark_past_due!" do
      it "transitions an active subscription to past_due" do
        sub = create(:subscription, user: user, plan: plan, state: :active)
        sub.mark_past_due!
        expect(sub.reload.state).to eq("past_due")
      end
    end

    describe "#cancel!" do
      it "transitions an active subscription to cancelled" do
        sub = create(:subscription, user: user, plan: plan, state: :active)
        sub.cancel!
        expect(sub.reload.state).to eq("cancelled")
      end

      it "transitions an upgrading subscription to cancelled" do
        sub = create(:subscription, user: user, plan: plan, state: :upgrading)
        sub.cancel!
        expect(sub.reload.state).to eq("cancelled")
      end
    end

    describe "#mark_upgrading!" do
      it "transitions an active subscription to upgrading" do
        sub = create(:subscription, user: user, plan: plan, state: :active)
        sub.mark_upgrading!
        expect(sub.reload.state).to eq("upgrading")
      end
    end

    describe "#expire!" do
      it "transitions a subscription to expired" do
        sub = create(:subscription, user: user, plan: plan, state: :active)
        sub.expire!
        expect(sub.reload.state).to eq("expired")
      end
    end

    describe "#extend_period!" do
      it "updates period_end without changing state" do
        new_end = 2.months.from_now
        sub = create(:subscription, user: user, plan: plan, state: :active,
                     period_end: period_end)
        sub.extend_period!(period_end: new_end)
        sub.reload
        expect(sub.period_end).to be_within(1.second).of(new_end)
        expect(sub.state).to eq("active")
      end
    end
  end
end
