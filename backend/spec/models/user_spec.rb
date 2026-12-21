# frozen_string_literal: true

require "rails_helper"

RSpec.describe User, type: :model do
  describe "#assign_default_plan (before_validation on: :create)" do
    it "assigns Plan.free when no plan is given" do
      user = described_class.new(username: "alice", email: "alice@example.com", password: "Password123")
      user.valid?
      expect(user.plan).to eq(Plan.free)
    end

    it "preserves an explicitly provided plan" do
      pro_plan = Plan.find_by(name: "pro")
      user = described_class.new(username: "bob", email: "bob@example.com", password: "Password123", plan: pro_plan)
      user.valid?
      expect(user.plan).to eq(pro_plan)
    end
  end

  describe "role enum" do
    it "defaults to 'client'" do
      user = described_class.new
      expect(user.role).to eq("client")
    end

    it "admin? returns true for admin role" do
      user = build(:user, :admin)
      expect(user.admin?).to be true
    end

    it "client? returns true for client role" do
      user = build(:user)
      expect(user.client?).to be true
    end
  end

  describe "validations" do
    describe "username" do
      it "requires presence" do
        user = build(:user, username: nil)
        expect(user).not_to be_valid
        expect(user.errors[:username]).to be_present
      end

      it "rejects length 2 (below minimum of 3)" do
        user = build(:user, username: "ab")
        expect(user).not_to be_valid
        expect(user.errors[:username]).to be_present
      end

      it "accepts length 3 (minimum boundary)" do
        user = build(:user, username: "abc")
        expect(user).to be_valid
      end

      it "accepts length 20 (maximum boundary)" do
        user = build(:user, username: "a" * 20)
        expect(user).to be_valid
      end

      it "rejects length 21 (above maximum of 20)" do
        user = build(:user, username: "a" * 21)
        expect(user).not_to be_valid
        expect(user.errors[:username]).to be_present
      end

      it "rejects duplicate username" do
        create(:user, username: "taken")
        user = build(:user, username: "taken")
        expect(user).not_to be_valid
        expect(user.errors[:username]).to include("has already been taken")
      end
    end

    describe "email" do
      it "requires presence" do
        user = build(:user, email: nil)
        expect(user).not_to be_valid
        expect(user.errors[:email]).to be_present
      end

      it "rejects an invalid format" do
        user = build(:user, email: "not-an-email")
        expect(user).not_to be_valid
        expect(user.errors[:email]).to be_present
      end

      it "rejects a duplicate email" do
        create(:user, email: "taken@example.com")
        user = build(:user, email: "taken@example.com")
        expect(user).not_to be_valid
        expect(user.errors[:email]).to include("has already been taken")
      end

      it "accepts a valid email" do
        user = build(:user, email: "valid@example.com")
        expect(user).to be_valid
      end
    end

    describe "password (on: :create)" do
      it "requires presence on create" do
        user = described_class.new(username: "newuser", email: "new@example.com", password: nil)
        expect(user).not_to be_valid
        expect(user.errors[:password]).to be_present
      end

      it "rejects password shorter than 8 chars on create" do
        user = described_class.new(username: "newuser", email: "new@example.com", password: "short")
        expect(user).not_to be_valid
        expect(user.errors[:password]).to be_present
      end

      it "accepts password of exactly 8 chars on create" do
        user = described_class.new(username: "newuser2", email: "new2@example.com", password: "12345678")
        expect(user).to be_valid
      end

      it "does NOT require password when updating an existing user" do
        user = create(:user)
        user.username = "updatedname"
        # do not set password — should still be valid
        expect(user).to be_valid
        expect(user.save).to be true
      end
    end
  end

  describe "has_secure_password" do
    let(:user) { create(:user, password: "Password123") }

    it "authenticate returns the user when the correct password is given" do
      expect(user.authenticate("Password123")).to eq(user)
    end

    it "authenticate returns false when the wrong password is given" do
      expect(user.authenticate("WrongPassword")).to be false
    end
  end
end
