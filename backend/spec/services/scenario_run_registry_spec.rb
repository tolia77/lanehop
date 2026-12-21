# frozen_string_literal: true

require "rails_helper"

RSpec.describe ScenarioRunRegistry do
  # The registry is process-global; clean up the device_id used in each example.
  # See agent_tool_call_registry_spec.rb for the analog pattern.
  let(:device_id) { SecureRandom.uuid }
  let(:run_id)    { SecureRandom.uuid }
  let(:user_id)   { SecureRandom.uuid }

  after { described_class.release(device_id) }

  describe ".register" do
    it "returns a RunRegistration Struct populated with the keyword args when the slot is free" do
      reg = described_class.register(device_id, run_id: run_id, user_id: user_id)
      expect(reg).to be_a(ScenarioRunRegistry::RunRegistration)
      expect(reg.run_id).to eq(run_id)
      expect(reg.user_id).to eq(user_id)
      expect(reg.registered_at).to be_within(2).of(Time.current)
    end

    it "returns nil when a slot is already taken for the same device_id (single-in-flight)" do
      first = described_class.register(device_id, run_id: run_id, user_id: user_id)
      expect(first).not_to be_nil

      second_run_id = SecureRandom.uuid
      second = described_class.register(device_id, run_id: second_run_id, user_id: user_id)
      expect(second).to be_nil
      # First registration is still the one in the slot.
      expect(described_class.fetch(device_id).run_id).to eq(run_id)
    end
  end

  describe ".registered?" do
    it "is false before register, true after register, false after release" do
      expect(described_class.registered?(device_id)).to be false
      described_class.register(device_id, run_id: run_id, user_id: user_id)
      expect(described_class.registered?(device_id)).to be true
      described_class.release(device_id)
      expect(described_class.registered?(device_id)).to be false
    end
  end

  describe ".fetch" do
    it "returns the Struct after register, nil after release" do
      described_class.register(device_id, run_id: run_id, user_id: user_id)
      expect(described_class.fetch(device_id)).to be_a(ScenarioRunRegistry::RunRegistration)
      described_class.release(device_id)
      expect(described_class.fetch(device_id)).to be_nil
    end

    it "returns nil for an unknown device_id (does not raise)" do
      expect(described_class.fetch("does-not-exist-#{SecureRandom.uuid}")).to be_nil
    end
  end

  describe ".release" do
    it "returns the removed Struct" do
      registered = described_class.register(device_id, run_id: run_id, user_id: user_id)
      released = described_class.release(device_id)
      expect(released).to equal(registered)
    end

    it "returns nil when releasing an unregistered device_id" do
      expect(described_class.release("does-not-exist-#{SecureRandom.uuid}")).to be_nil
    end
  end

  describe "concurrency soak" do
    it "does not leak entries when 50 threads register-then-release distinct device_ids" do
      start_size = described_class.size
      threads = 50.times.map do
        Thread.new do
          id = SecureRandom.uuid
          described_class.register(id, run_id: SecureRandom.uuid, user_id: SecureRandom.uuid)
          described_class.release(id)
        end
      end
      threads.each(&:join)
      expect(described_class.size).to eq(start_size)
    end
  end

  describe "race on same device" do
    it "lets exactly one of 50 concurrent register calls win; the other 49 receive nil" do
      results = Concurrent::Array.new
      threads = 50.times.map do
        Thread.new do
          results << described_class.register(device_id, run_id: SecureRandom.uuid, user_id: SecureRandom.uuid)
        end
      end
      threads.each(&:join)

      winners = results.compact
      losers  = results.select(&:nil?)
      expect(winners.size).to eq(1)
      expect(losers.size).to eq(49)
    end
  end
end
