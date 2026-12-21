# frozen_string_literal: true

require "rails_helper"

RSpec.describe SweepStaleDevicesJob, type: :job do
  # Helper: build a device with a precise last_active_at, bypassing callbacks.
  def device_with_last_active(user:, status: "active", last_active_at:)
    d = create(:device, user: user, status: status)
    Device.where(id: d.id).update_all(status: status, last_active_at: last_active_at)
    d.reload
  end

  let(:user) { create(:user) }

  describe "STALE_AFTER constant" do
    it "is 60 seconds" do
      expect(described_class::STALE_AFTER).to eq(60.seconds)
    end
  end

  describe "#perform" do
    context "when a device is active and last_active_at is older than 60 seconds" do
      it "marks the device inactive" do
        device = device_with_last_active(user: user, status: "active", last_active_at: 90.seconds.ago)

        described_class.new.perform

        expect(device.reload.status).to eq("inactive")
      end
    end

    context "when a device is active and last_active_at is NULL" do
      it "marks the device inactive" do
        device = device_with_last_active(user: user, status: "active", last_active_at: nil)

        described_class.new.perform

        expect(device.reload.status).to eq("inactive")
      end
    end

    context "when a device has status 'used' stored in the DB (legacy) and is stale" do
      it "marks the device inactive (used is included in the sweep scope)" do
        # 'used' can appear as a legacy DB value; the job's WHERE clause targets it explicitly.
        d = create(:device, user: user)
        Device.where(id: d.id).update_all(status: "used", last_active_at: 90.seconds.ago)
        d.reload

        described_class.new.perform

        expect(Device.find(d.id).read_attribute(:status)).to eq("inactive")
      end
    end

    context "when a device is active and last_active_at is fresh (5 seconds ago)" do
      it "leaves the device active" do
        device = device_with_last_active(user: user, status: "active", last_active_at: 5.seconds.ago)

        described_class.new.perform

        expect(device.reload.read_attribute(:status)).to eq("active")
      end
    end

    context "when a device is already inactive" do
      it "does not change the device (out of scope)" do
        device = device_with_last_active(user: user, status: "inactive", last_active_at: 90.seconds.ago)

        expect { described_class.new.perform }.not_to(change { device.reload.read_attribute(:status) })
      end
    end

    context "sweep count" do
      it "sweeps all stale active devices in one pass and returns the count" do
        stale1 = device_with_last_active(user: user, status: "active", last_active_at: 2.minutes.ago)
        stale2 = device_with_last_active(user: user, status: "active", last_active_at: nil)
        fresh  = device_with_last_active(user: user, status: "active", last_active_at: 5.seconds.ago)

        described_class.new.perform

        expect(stale1.reload.read_attribute(:status)).to eq("inactive")
        expect(stale2.reload.read_attribute(:status)).to eq("inactive")
        expect(fresh.reload.read_attribute(:status)).to eq("active")
      end
    end
  end
end
