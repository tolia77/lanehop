# frozen_string_literal: true

require "rails_helper"

RSpec.describe SubscriptionSerializer, type: :serializer do
  def pro_plan
    Plan.find_by(name: "pro") || create(:plan)
  end

  def free_plan
    Plan.find_by(name: "free") || create(:plan, :free)
  end

  def serialize(sub)
    ActiveModelSerializers::SerializableResource.new(sub, serializer: described_class).as_json
  end

  let(:user) { create(:user) }

  describe "#is_comp" do
    context "when liqpay_token is nil (comp/trial subscription)" do
      it "returns true" do
        plan = pro_plan
        sub  = create(:subscription, :active,
                      user:         user,
                      plan:         plan,
                      liqpay_token: nil)

        result = serialize(sub)

        expect(result[:is_comp]).to be(true)
      end
    end

    context "when liqpay_token is present (paid subscription)" do
      it "returns false" do
        plan = pro_plan
        sub  = create(:subscription, :active,
                      user:         user,
                      plan:         plan,
                      liqpay_token: "tok_abc123")

        result = serialize(sub)

        expect(result[:is_comp]).to be(false)
      end
    end
  end

  describe "rendered shape" do
    let(:plan) { pro_plan }

    it "exposes plan_name from the associated plan" do
      sub = create(:subscription, :active, user: user, plan: plan, liqpay_token: nil)

      result = serialize(sub)

      expect(result[:plan_name]).to eq(plan.name)
    end

    it "exposes price from plan.monthly_price" do
      sub = create(:subscription, :active, user: user, plan: plan, liqpay_token: nil)

      result = serialize(sub)

      expect(result[:price]).to eq(plan.monthly_price)
    end

    it "exposes currency from plan.currency" do
      sub = create(:subscription, :active, user: user, plan: plan, liqpay_token: nil)

      result = serialize(sub)

      expect(result[:currency]).to eq(plan.currency)
    end

    context "when scheduled_plan is set" do
      it "exposes scheduled_plan as the plan name" do
        advanced = Plan.find_by(name: "advanced") || create(:plan, :advanced)
        sub = create(:subscription, :active,
                     user:              user,
                     plan:              advanced,
                     scheduled_plan_id: plan.id,
                     liqpay_token:      "tok_x")

        result = serialize(sub)

        expect(result[:scheduled_plan]).to eq(plan.name)
      end
    end

    context "when no scheduled_plan is set" do
      it "exposes scheduled_plan as nil" do
        sub = create(:subscription, :active,
                     user:         user,
                     plan:         plan,
                     liqpay_token: nil)

        result = serialize(sub)

        expect(result[:scheduled_plan]).to be_nil
      end
    end
  end
end
