# frozen_string_literal: true

require "rails_helper"

RSpec.describe PlanEntitlements do
  # --------------------------------------------------------------------------
  # Helpers
  # --------------------------------------------------------------------------
  def user_with_plan(plan_name, admin: false)
    role = admin ? :admin : :client
    plan = Plan.find_by(name: plan_name) || create(:plan, name: plan_name, monthly_price: 0, currency: "UAH")
    create(:user, plan: plan, role: role)
  end

  # --------------------------------------------------------------------------
  # Free tier
  # --------------------------------------------------------------------------
  describe ".for — free tier" do
    subject(:ent) { described_class.for(user_with_plan("free")) }

    it "returns device_limit 2" do
      expect(ent.device_limit).to eq(2)
    end

    it "returns scenario_limit 3" do
      expect(ent.scenario_limit).to eq(3)
    end

    it "returns ai_daily_token_limit 2000" do
      expect(ent.ai_daily_token_limit).to eq(2000)
    end

    it "returns ai_draft_daily_limit 0" do
      expect(ent.ai_draft_daily_limit).to eq(0)
    end

    it "returns device_sharing false" do
      expect(ent.device_sharing).to eq(false)
    end

    it "returns ai_access true" do
      expect(ent.ai_access).to eq(true)
    end
  end

  # --------------------------------------------------------------------------
  # Pro tier
  # --------------------------------------------------------------------------
  describe ".for — pro tier" do
    subject(:ent) { described_class.for(user_with_plan("pro")) }

    it "returns device_limit 10" do
      expect(ent.device_limit).to eq(10)
    end

    it "returns scenario_limit 25" do
      expect(ent.scenario_limit).to eq(25)
    end

    it "returns ai_daily_token_limit 10000" do
      expect(ent.ai_daily_token_limit).to eq(10_000)
    end

    it "returns ai_draft_daily_limit 30" do
      expect(ent.ai_draft_daily_limit).to eq(30)
    end

    it "returns device_sharing true" do
      expect(ent.device_sharing).to eq(true)
    end

    it "returns ai_access true" do
      expect(ent.ai_access).to eq(true)
    end
  end

  # --------------------------------------------------------------------------
  # Advanced tier
  # --------------------------------------------------------------------------
  describe ".for — advanced tier" do
    subject(:ent) { described_class.for(user_with_plan("advanced")) }

    it "returns device_limit 50" do
      expect(ent.device_limit).to eq(50)
    end

    it "returns scenario_limit Float::INFINITY" do
      expect(ent.scenario_limit).to eq(Float::INFINITY)
    end

    it "returns ai_daily_token_limit 50000" do
      expect(ent.ai_daily_token_limit).to eq(50_000)
    end

    it "returns ai_draft_daily_limit 30" do
      expect(ent.ai_draft_daily_limit).to eq(30)
    end

    it "returns device_sharing true" do
      expect(ent.device_sharing).to eq(true)
    end

    it "returns ai_access true" do
      expect(ent.ai_access).to eq(true)
    end
  end

  # --------------------------------------------------------------------------
  # Business tier
  # --------------------------------------------------------------------------
  describe ".for — business tier" do
    subject(:ent) { described_class.for(user_with_plan("business")) }

    it "returns device_limit Float::INFINITY" do
      expect(ent.device_limit).to eq(Float::INFINITY)
    end

    it "returns scenario_limit Float::INFINITY" do
      expect(ent.scenario_limit).to eq(Float::INFINITY)
    end

    it "returns ai_daily_token_limit 200000" do
      expect(ent.ai_daily_token_limit).to eq(200_000)
    end

    it "returns ai_draft_daily_limit 100" do
      expect(ent.ai_draft_daily_limit).to eq(100)
    end

    it "returns device_sharing true" do
      expect(ent.device_sharing).to eq(true)
    end

    it "returns ai_access true" do
      expect(ent.ai_access).to eq(true)
    end
  end

  # --------------------------------------------------------------------------
  # Admin short-circuit — truly unlimited regardless of plan_name (D-04)
  # --------------------------------------------------------------------------
  describe ".for — admin short-circuit" do
    it "gives unlimited device_limit for admin with plan_name free" do
      ent = described_class.for(user_with_plan("free", admin: true))
      expect(ent.device_limit).to eq(Float::INFINITY)
    end

    it "gives unlimited scenario_limit for admin" do
      ent = described_class.for(user_with_plan("free", admin: true))
      expect(ent.scenario_limit).to eq(Float::INFINITY)
    end

    it "gives unlimited ai_daily_token_limit for admin" do
      ent = described_class.for(user_with_plan("free", admin: true))
      expect(ent.ai_daily_token_limit).to eq(Float::INFINITY)
    end

    it "gives unlimited ai_draft_daily_limit for admin" do
      ent = described_class.for(user_with_plan("free", admin: true))
      expect(ent.ai_draft_daily_limit).to eq(Float::INFINITY)
    end

    it "gives device_sharing true for admin" do
      ent = described_class.for(user_with_plan("free", admin: true))
      expect(ent.device_sharing).to eq(true)
    end

    it "gives ai_access true for admin" do
      ent = described_class.for(user_with_plan("free", admin: true))
      expect(ent.ai_access).to eq(true)
    end

    it "is unlimited for admin even when plan_name is a paid tier" do
      ent = described_class.for(user_with_plan("pro", admin: true))
      expect(ent.ai_daily_token_limit).to eq(Float::INFINITY)
    end

    it "is unlimited for admin even when plan_name is business (superset, not equivalent)" do
      ent = described_class.for(user_with_plan("business", admin: true))
      expect(ent.ai_draft_daily_limit).to eq(Float::INFINITY)
    end
  end

  # --------------------------------------------------------------------------
  # Float::INFINITY encoding (D-11)
  # --------------------------------------------------------------------------
  describe "Float::INFINITY encoding" do
    it "advanced scenario_limit is the Ruby constant Float::INFINITY" do
      ent = described_class.for(user_with_plan("advanced"))
      expect(ent.scenario_limit).to be(Float::INFINITY)
    end

    it "business device_limit is the Ruby constant Float::INFINITY" do
      ent = described_class.for(user_with_plan("business"))
      expect(ent.device_limit).to be(Float::INFINITY)
    end
  end

  # --------------------------------------------------------------------------
  # PLAN_LIMITS catalog — frozen (T-29-06)
  # --------------------------------------------------------------------------
  describe "PLAN_LIMITS catalog" do
    it "is frozen at the top level" do
      expect(PlanEntitlements::PLAN_LIMITS).to be_frozen
    end

    it "has each tier hash frozen" do
      PlanEntitlements::PLAN_LIMITS.each_value do |tier_hash|
        expect(tier_hash).to be_frozen
      end
    end
  end

  # --------------------------------------------------------------------------
  # Unknown plan raises KeyError (D-03 / T-29-07)
  # --------------------------------------------------------------------------
  describe ".for — unknown plan_name" do
    it "raises KeyError for an unrecognised plan name" do
      # Stub user.plan to simulate a DB row with an invalid name (edge-case guard).
      plan = instance_double(Plan, name: "gold")
      user = instance_double(User, admin?: false, plan: plan)
      expect { described_class.for(user) }.to raise_error(KeyError)
    end

    it "does not return nil for unknown plan" do
      plan = instance_double(Plan, name: "platinum")
      user = instance_double(User, admin?: false, plan: plan)
      expect { described_class.for(user) }.to raise_error(KeyError)
    end
  end
end
