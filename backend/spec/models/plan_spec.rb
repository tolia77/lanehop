# frozen_string_literal: true

require "rails_helper"

RSpec.describe Plan, type: :model do
  describe "NAMES constant" do
    it "contains exactly the four lowercase tier names" do
      expect(described_class::NAMES).to eq(%w[free pro advanced business])
    end

    it "is frozen" do
      expect(described_class::NAMES).to be_frozen
    end
  end

  describe "validations" do
    it "is valid with name, monthly_price, and currency" do
      # The four tier names are seeded reference data, so a brand-new plan would
      # collide on the uniqueness index. Assert a seeded row passes validations.
      expect(Plan.find_by(name: "pro")).to be_valid
    end

    it "requires name to be present" do
      plan = build(:plan, name: nil)
      expect(plan).not_to be_valid
      expect(plan.errors[:name]).to be_present
    end

    it "rejects a name not in NAMES" do
      plan = build(:plan, name: "gold")
      expect(plan).not_to be_valid
      expect(plan.errors[:name]).to be_present
    end

    it "rejects a capitalised tier name (Pitfall 5 — PLAN_LIMITS key mismatch)" do
      plan = build(:plan, name: "Pro")
      expect(plan).not_to be_valid
    end

    it "requires monthly_price to be present" do
      plan = build(:plan, monthly_price: nil)
      expect(plan).not_to be_valid
      expect(plan.errors[:monthly_price]).to be_present
    end

    it "rejects negative monthly_price" do
      plan = build(:plan, monthly_price: -1)
      expect(plan).not_to be_valid
      expect(plan.errors[:monthly_price]).to be_present
    end

    it "rejects non-integer monthly_price" do
      plan = build(:plan, monthly_price: 199.50)
      expect(plan).not_to be_valid
      expect(plan.errors[:monthly_price]).to be_present
    end

    it "accepts monthly_price of 0 (free tier)" do
      # The seeded free tier has monthly_price 0 and is valid.
      expect(Plan.free).to be_valid
      expect(Plan.free.monthly_price).to eq(0)
    end

    it "requires currency to be present" do
      plan = build(:plan, currency: nil)
      expect(plan).not_to be_valid
      expect(plan.errors[:currency]).to be_present
    end
  end

  describe "uniqueness" do
    it "rejects a duplicate name at the model-validation level" do
      # free is already present as seeded reference data.
      duplicate = build(:plan, :free)
      expect(duplicate).not_to be_valid
      expect(duplicate.errors[:name]).to include("has already been taken")
    end

    it "raises ActiveRecord::RecordNotUnique at the DB level when validation is bypassed" do
      # free is already present as seeded reference data.
      duplicate = build(:plan, :free)
      # Skip model validations to hit the DB unique index directly.
      expect { duplicate.save!(validate: false) }.to raise_error(ActiveRecord::RecordNotUnique)
    end
  end

  describe "#free?" do
    it "returns true for the free tier" do
      plan = build(:plan, :free)
      expect(plan.free?).to be true
    end

    it "returns false for the pro tier" do
      plan = build(:plan)
      expect(plan.free?).to be false
    end

    it "returns false for the advanced tier" do
      plan = build(:plan, :advanced)
      expect(plan.free?).to be false
    end

    it "returns false for the business tier" do
      plan = build(:plan, :business)
      expect(plan.free?).to be false
    end
  end

  describe "NAMES covers all PLAN_LIMITS keys (Pitfall 5)" do
    it "Plan::NAMES matches PLAN_LIMITS keys exactly (prevents KeyError at runtime)" do
      expect(described_class::NAMES.sort).to eq(PlanEntitlements::PLAN_LIMITS.keys.sort)
    end
  end

  describe "dependent: :restrict_with_error" do
    it "prevents destroying a plan that has an associated user" do
      plan = Plan.find_by(name: "pro")
      create(:user, plan: plan)

      result = plan.destroy
      expect(result).to be false
      expect(plan.errors).to be_present
      expect(Plan.find_by(id: plan.id)).not_to be_nil
    end

    it "prevents destroying a plan that has an associated subscription" do
      plan = Plan.find_by(name: "pro")
      create(:subscription, plan: plan)

      result = plan.destroy
      expect(result).to be false
      expect(plan.errors).to be_present
      expect(Plan.find_by(id: plan.id)).not_to be_nil
    end
  end

  describe ".free" do
    it "returns the plan named 'free'" do
      expect(described_class.free).to eq(Plan.find_by(name: "free"))
    end

    it "returns a Plan instance" do
      expect(described_class.free).to be_a(Plan)
    end
  end
end
