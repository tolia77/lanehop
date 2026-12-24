# frozen_string_literal: true

require "rails_helper"

# The owner and the guests of a device share one stream. What each of them receives from it depends
# on their own permissions: terminal output can hold files and passwords.
RSpec.describe "Delivery to the viewers of a device" do
  let(:owner) { create(:user) }
  let(:guest) { create(:user) }
  let(:device) { create(:device, user: owner) }
  let(:permissions) { create(:permissions_group, user: owner, see_screen: true) }
  let!(:share) { create(:device_share, user: guest, device:, permissions_group: permissions) }
  let(:worker_pool) { ActionCable::Server::Worker.new(max_size: 4) }

  after { worker_pool.halt }

  # A channel on the real stream, whose messages to the client go into a queue.
  client = Struct.new(:channel, :messages) do
    def send_command(command, id)
      channel.perform_action("action" => "receive", "command" => command, "id" => id, "payload" => {})
    end

    def next_message
      messages.pop(timeout: 5) || raise("no message arrived")
    end
  end

  define_method(:new_client) { |channel, messages| client.new(channel, messages) }

  def connect(user, client_type)
    messages = Queue.new
    confirmed = Queue.new
    logger = ActionCable::Connection::TaggedLoggerProxy.new(Rails.logger, tags: [])
    connection = double("connection",
      server: ActionCable.server, pubsub: ActionCable.server.pubsub, config: ActionCable.server.config,
      worker_pool:, identifiers: [], logger:,
      current_user: user, client_type:, current_device: (device if client_type == "desktop"), target_device: device)
    allow(connection).to receive(:transmit) do |data|
      data.key?(:message) ? messages << data[:message].deep_stringify_keys : confirmed << data
    end
    channel = CommandChannel.new(connection, "{}")
    channel.subscribe_to_channel
    confirmed.pop(timeout: 5) || raise("not subscribed")
    new_client(channel, messages)
  end

  let(:desktop) { connect(owner, "desktop") }
  let(:owner_browser) { connect(owner, "web") }
  let(:guest_browser) { connect(guest, "web") }

  before { [ desktop, owner_browser, guest_browser ] }

  def device_sends(data)
    desktop.channel.perform_action({ "action" => "receive" }.merge(data))
  end

  # Answers the next command the device received, with the id it came with.
  def device_answers(result)
    device_sends("id" => desktop.next_message["id"], "status" => "success", "result" => result)
  end

  def print_in_terminal(text)
    device_sends("command" => "terminal.output", "payload" => { "data" => text })
  end

  # Everything a viewer received up to now. The marker comes last, because a stream keeps its order.
  def received_by(viewer)
    device_sends("command" => "webrtc.marker")
    received = []
    loop do
      message = viewer.next_message
      return received if message["command"] == "webrtc.marker"

      received << (message["command"] ? message.dig("payload", "data") : message["result"])
    end
  end

  it "shows terminal output to the owner and not to a guest without terminal access" do
    print_in_terminal("secret")

    expect(received_by(guest_browser)).to eq([])
    expect(received_by(owner_browser)).to eq([ "secret" ])
  end

  it "follows a permission that changes while the guest is connected" do
    permissions.update!(access_terminal: true)
    print_in_terminal("while permitted")
    expect(received_by(guest_browser)).to eq([ "while permitted" ])

    permissions.update!(access_terminal: false)
    print_in_terminal("after withdrawal")
    expect(received_by(guest_browser)).to eq([])
  end

  it "gives the answer to a command only to the guest who sent it, and to the owner" do
    permissions.update!(manage_power: true, access_terminal: true)
    owner_browser.send_command("terminal.runCommand", "from-owner")
    device_answers("secret")
    guest_browser.send_command("power.lock", "from-guest")
    device_answers("locked")
    # Such as a late answer to the assistant.
    device_sends("id" => "from-nobody", "status" => "success", "result" => "secret")

    expect(received_by(guest_browser)).to eq([ "locked" ])
    expect(received_by(owner_browser)).to eq([ "secret", "locked", "secret" ])
  end

  it "returns an answer under the id the guest gave the command" do
    guest_browser.send_command("webrtc.set_fps", 7)
    device_answers("ok")

    expect(guest_browser.next_message).to include("id" => 7, "result" => "ok")
  end

  it "withholds an answer once the permission for its command is withdrawn, also when the id is used again" do
    permissions.update!(access_terminal: true)
    guest_browser.send_command("terminal.runCommand", "slow")
    permissions.update!(access_terminal: false)
    guest_browser.send_command("webrtc.set_fps", "slow")

    device_answers("secret")

    expect(received_by(guest_browser)).to eq([])
  end

  it "does not let a guest claim the answer to a command of somebody else by its id" do
    guest_browser.send_command("webrtc.set_fps", "known-step-id")

    device_sends("id" => "known-step-id", "status" => "success", "result" => "secret")

    expect(received_by(guest_browser)).to eq([])
  end

  it "does not let a guest answer a waiting assistant or scenario call by its id" do
    AgentToolCallRegistry.register("known-step-id")
    guest_browser.send_command("webrtc.set_fps", "known-step-id")

    expect(desktop.next_message["id"]).not_to eq("known-step-id")
  ensure
    AgentToolCallRegistry.delete("known-step-id")
  end

  it "does not count a command that was blocked as sent" do
    guest_browser.send_command("terminal.runCommand", "guessed")

    expect(desktop.messages.pop(timeout: 0.3)).to be_nil
  end

  it "sends nothing more to a guest whose share was removed" do
    share.destroy!
    print_in_terminal("secret")
    device_sends("command" => "webrtc.answer", "payload" => { "data" => "sdp" })

    expect(received_by(owner_browser)).to eq([ "secret", "sdp" ])
    expect(guest_browser.messages.pop(timeout: 0.3)).to be_nil
  end
end
