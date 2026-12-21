# frozen_string_literal: true

require "rails_helper"

RSpec.describe Device, type: :model do
  let(:user) { create(:user) }

  describe "validations" do
    describe "name" do
      it "requires presence" do
        device = build(:device, user: user, name: nil)
        expect(device).not_to be_valid
        expect(device.errors[:name]).to be_present
      end

      it "rejects an empty string" do
        device = build(:device, user: user, name: "")
        expect(device).not_to be_valid
        expect(device.errors[:name]).to be_present
      end

      it "accepts length 1 (minimum boundary)" do
        device = build(:device, user: user, name: "A")
        expect(device).to be_valid
      end

      it "accepts length 32 (maximum boundary)" do
        device = build(:device, user: user, name: "A" * 32)
        expect(device).to be_valid
      end

      it "rejects length 33 (above maximum of 32)" do
        device = build(:device, user: user, name: "A" * 33)
        expect(device).not_to be_valid
        expect(device.errors[:name]).to be_present
      end
    end

    describe "status" do
      it "accepts 'active'" do
        device = build(:device, user: user, status: "active")
        expect(device).to be_valid
      end

      it "accepts 'used'" do
        device = build(:device, user: user, status: "used")
        expect(device).to be_valid
      end

      it "accepts 'inactive'" do
        device = build(:device, user: user, status: "inactive")
        expect(device).to be_valid
      end

      it "rejects a status outside the allowed set" do
        device = build(:device, user: user, status: "broken")
        expect(device).not_to be_valid
        expect(device.errors[:status]).to be_present
      end

      it "defaults to 'inactive' on Device.new" do
        device = described_class.new
        expect(device.status).to eq("inactive")
      end
    end
  end

  # NOTE: config/environments/test.rb uses cache_store :null_store, which means
  # Rails.cache.write always no-ops and Rails.cache.exist? always returns false.
  # To observe mark_web_present / web_present? behaviour we must substitute a real
  # in-memory store for the duration of these examples.  We do this by stubbing
  # Rails.cache with a fresh ActiveSupport::Cache::MemoryStore instance.
  describe "#status override (active → used when web client present)" do
    let(:memory_cache) { ActiveSupport::Cache::MemoryStore.new }

    before do
      allow(Rails).to receive(:cache).and_return(memory_cache)
    end

    it "returns 'used' when raw status is 'active' and web_present? is true" do
      device = create(:device, user: user, status: "active")
      described_class.mark_web_present(device.id)
      expect(device.status).to eq("used")
    end

    it "returns 'active' when raw status is 'active' and web_present? is false" do
      device = create(:device, user: user, status: "active")
      # no mark_web_present call
      expect(device.status).to eq("active")
    end

    it "returns 'inactive' regardless of web presence when raw status is 'inactive'" do
      device = create(:device, user: user, status: "inactive")
      described_class.mark_web_present(device.id)
      expect(device.status).to eq("inactive")
    end
  end

  describe ".mark_web_present / .web_present? cache helpers" do
    let(:memory_cache) { ActiveSupport::Cache::MemoryStore.new }

    before do
      allow(Rails).to receive(:cache).and_return(memory_cache)
    end

    it "web_present? returns false before marking" do
      device = create(:device, user: user)
      expect(described_class.web_present?(device.id)).to be false
    end

    it "web_present? returns true after mark_web_present" do
      device = create(:device, user: user)
      described_class.mark_web_present(device.id)
      expect(described_class.web_present?(device.id)).to be true
    end

    it "writes a TTL-bound cache entry (exists? true immediately after write)" do
      device = create(:device, user: user)
      described_class.mark_web_present(device.id)
      key = described_class.web_presence_key(device.id)
      expect(Rails.cache.exist?(key)).to be true
    end
  end
end
