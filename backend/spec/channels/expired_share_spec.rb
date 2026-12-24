# frozen_string_literal: true

require "rails_helper"

# An expired share gives as little as no share. The share works in every example until it expires,
# so that nothing else can be the reason for a refusal.
RSpec.describe "An expired share" do
  include ActiveSupport::Testing::TimeHelpers

  after { travel_back }

  let(:owner) { create(:user) }
  let(:guest) { create(:user) }
  let(:device) { create(:device, user: owner) }
  let(:permissions) do
    create(:permissions_group, user: owner, see_screen: true, access_terminal: true, access_clipboard: true)
  end
  let!(:share) do
    create(:device_share, user: guest, device:, permissions_group: permissions, expires_at: 10.minutes.from_now)
  end

  def expire = travel(11.minutes)

  describe CommandChannel, type: :channel do
    before { stub_connection current_user: guest, client_type: "web", target_device: device }

    def sent_by(command)
      messages = []
      allow(ActionCable.server).to receive(:broadcast) { |_, message| messages << message }
      perform :receive, { "command" => command, "payload" => {}, "id" => "1" }
      messages
    end

    it "gives no subscription" do
      subscribe
      expect(subscription).to be_confirmed

      expire
      subscribe
      expect(subscription).to be_rejected
    end

    it "passes on no command, also on a connection that is already open" do
      subscribe
      expect(sent_by("terminal.runCommand")).not_to be_empty

      expire
      expect(sent_by("terminal.runCommand")).to be_empty
      expect(sent_by("webrtc.offer")).to be_empty
    end

    it "shows no message from the device" do
      subscribe
      message = { "command" => "terminal.output", "payload" => {} }
      expect(subscription.send(:visible_to_viewer, message)).to eq(message)

      expire
      expect(subscription.send(:visible_to_viewer, message)).to be_nil
    end

    it "tells the device who connects and for how long" do
      subscribe
      travel(4.minutes)

      expect(sent_by("webrtc.offer").first[:permissions])
        .to include(see_screen: true, viewer_id: guest.id, expires_in: be_within(2).of(6.minutes.to_i))
    end

    it "sets no end for a share without a date" do
      share.update!(expires_at: nil)
      subscribe

      expect(sent_by("webrtc.offer").first[:permissions]).to include(see_screen: true, expires_in: nil)
    end

    it "does not outweigh another share that still counts" do
      other = create(:permissions_group, user: owner, see_screen: true)
      create(:device_share, user: guest, device:, permissions_group: other, expires_at: nil, updated_at: 1.day.ago)
      expire
      subscribe

      expect(sent_by("webrtc.offer").first[:permissions]).to include(see_screen: true, access_clipboard: false)
    end
  end

  describe ApplicationCable::Connection, type: :channel do
    def connect_guest
      session = double("session", user: guest, device: nil, client_type: "web")
      allow(Authentication).to receive(:authorize_request).and_return({ authorized: true, session: })
      connect "/cable", params: { device_id: device.id }
    end

    it "gives no connection" do
      connect_guest
      expect(connection.target_device).to eq(device)

      expire
      expect { connect_guest }.to have_rejected_connection
    end
  end

  describe ScenarioRunChannel, type: :channel do
    it "gives no subscription and no terminal access" do
      stub_connection current_user: guest, client_type: "web", target_device: device
      subscribe
      expect(subscription).to be_confirmed
      expect(subscription.send(:terminal_access?, device, guest)).to be(true)

      expire
      expect(subscription.send(:terminal_access?, device, guest)).to be(false)
      subscribe
      expect(subscription).to be_rejected
    end
  end

  it "ends a running scenario at the next step" do
    runner = ScenarioRunner.allocate
    runner.instance_variable_set(:@user, guest)
    runner.instance_variable_set(:@device, device)
    expect(runner.send(:terminal_access?)).to be(true)

    expire
    expect(runner.send(:terminal_access?)).to be(false)
  end

  it "shows no shared scenario" do
    scenario = Scenario.create!(user: owner, name: "shared", is_shared: true, pinned_device: device,
      command_steps: [ { binary: "ls", args: [], cwd: "/tmp" } ])
    expect(Scenario.visible_to(guest)).to eq([ scenario ])

    expire
    expect(Scenario.visible_to(guest)).to be_empty
  end

  describe PermissionsBroadcaster do
    def announced
      messages = []
      allow(ActionCable.server).to receive(:broadcast) { |_, message| messages << message[:payload] }
      described_class.broadcast_for_group(permissions)
      messages.first
    end

    it "is announced to the device with its remaining time, and without permissions once expired" do
      expect(announced).to include(recipient_user_id: guest.id,
        permissions: include(see_screen: true, expires_in: be_within(2).of(10.minutes.to_i)))

      expire
      expect(announced[:permissions]).to include(see_screen: false, access_clipboard: false)
    end
  end

  describe "every change of a share" do
    let(:sent) { [] }

    before { allow(ActionCable.server).to receive(:broadcast) { |_, message| sent << message[:payload] } }

    def announced = sent.map { |p| [ p[:recipient_user_id], p[:permissions][:see_screen] ] }

    it "is announced to the device" do
      other = create(:user)
      share.update!(user: other)
      expect(announced).to eq([ [ guest.id, false ], [ other.id, true ] ])

      sent.clear
      share.update!(expires_at: 1.minute.ago)
      expect(announced).to eq([ [ other.id, false ] ])
    end

    it "is announced when the guest's account is deleted" do
      guest.destroy!
      expect(announced).to include([ guest.id, false ])
    end

    it "leaves a guest what another share still allows" do
      second = create(:device_share, user: guest, device:, permissions_group: permissions)
      sent.clear

      second.destroy!
      expect(announced).to eq([ [ guest.id, true ] ])
    end
  end
end
