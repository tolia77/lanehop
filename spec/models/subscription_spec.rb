# frozen_string_literal: true

require "rails_helper"

RSpec.describe Subscription, type: :model do
  let(:user) { create(:user) }
  let(:plan) { create(:plan) }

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
end
