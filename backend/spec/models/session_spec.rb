# frozen_string_literal: true

require "rails_helper"

RSpec.describe Session, type: :model do
  describe "associations" do
    it "is invalid without a user" do
      session = build(:session, user: nil)
      expect(session).not_to be_valid
      expect(session.errors[:user]).to be_present
    end
  end

  describe "status attribute" do
    it "defaults to 'active'" do
      session = described_class.new
      expect(session.status).to eq("active")
    end
  end

  describe "#set_initial_values (before_create)" do
    context "when jti, session_key, and expires_at are blank" do
      it "generates a UUID jti" do
        session = create(:session)
        expect(session.jti).to match(/\A[0-9a-f-]{36}\z/i)
      end

      it "generates a UUID session_key" do
        session = create(:session)
        expect(session.session_key).to match(/\A[0-9a-f-]{36}\z/i)
      end

      it "sets expires_at in the future" do
        session = create(:session)
        expect(session.expires_at).to be > Time.current
      end

      it "sets expires_at approximately ENV['JWT_REFRESH_EXPIRATION_DAYS'] days from now" do
        days = ENV["JWT_REFRESH_EXPIRATION_DAYS"].to_i
        session = create(:session)
        expected = days.days.from_now
        # Allow 5-second tolerance for test execution time
        expect(session.expires_at).to be_within(5.seconds).of(expected)
      end
    end

    context "when values are provided explicitly" do
      it "preserves a pre-set jti" do
        explicit_jti = SecureRandom.uuid
        session = build(:session)
        session.jti = explicit_jti
        session.save!
        expect(session.jti).to eq(explicit_jti)
      end

      it "preserves a pre-set session_key" do
        explicit_key = SecureRandom.uuid
        session = build(:session)
        session.session_key = explicit_key
        session.save!
        expect(session.session_key).to eq(explicit_key)
      end

      it "preserves a pre-set expires_at" do
        explicit_time = 99.days.from_now
        session = build(:session)
        session.expires_at = explicit_time
        session.save!
        expect(session.expires_at).to be_within(1.second).of(explicit_time)
      end
    end
  end
end
