# frozen_string_literal: true

require "rails_helper"

# ActionCable hands every message to a thread pool, so two messages sent close together can overtake
# each other. A mouse.up that arrives before its mouse.down leaves the button held on the device.
RSpec.describe "Cable message order" do
  let(:count) { 100 }
  let(:worker_pool) { ActionCable::Server::Worker.new(max_size: 4) }
  let(:handled) { Queue.new }

  after { worker_pool.halt }

  # Slow enough, and unevenly, for a later message to finish first when they run in parallel.
  def handle(message)
    sleep(rand / 500)
    handled << message
  end

  def handled_messages
    Timeout.timeout(5) { Array.new(count) { handled.pop } }
  end

  describe ApplicationCable::Connection do
    def open_connection
      described_class.new(instance_double(ActionCable::Server::Base, worker_pool:, event_loop: nil,
        logger: Rails.logger, config: ActionCable.server.config), {})
    end

    it "handles the messages of one connection in the order they arrived" do
      connection = open_connection
      allow(connection).to receive(:dispatch_websocket_message) { |message| handle(message) }

      count.times { |n| connection.receive(n) }

      expect(handled_messages).to eq((0...count).to_a)
    end

    it "does not hold up one connection while another is busy" do
      release = Queue.new
      busy = open_connection
      allow(busy).to receive(:dispatch_websocket_message) { release.pop(timeout: 5) }
      other = open_connection
      allow(other).to receive(:dispatch_websocket_message) { |message| handled << message }

      busy.receive("slow")
      other.receive("quick")

      expect(handled.pop(timeout: 2)).to eq("quick")
      release << true
    end

    it "goes on after a message that failed" do
      connection = open_connection
      allow(connection).to receive(:dispatch_websocket_message) do |message|
        raise "broken" if message == "bad"

        handled << message
      end

      connection.receive("bad")
      connection.receive("good")

      expect(handled.pop(timeout: 5)).to eq("good")
    end
  end

  describe ApplicationCable::Channel do
    it "sends the messages of one stream in the order they were broadcast" do
      logger = ActionCable::Connection::TaggedLoggerProxy.new(Rails.logger, tags: [])
      connection = double("connection", worker_pool:, identifiers: [], logger:)
      channel = described_class.new(connection, "{}")
      stream = channel.send(:worker_pool_stream_handler, "device_1", method(:handle))

      count.times { |n| stream.call(n) }

      expect(handled_messages).to eq((0...count).to_a)
    end
  end

  describe ActionCable::Connection::StreamEventLoop do
    let(:event_loop) { described_class.new }

    after { event_loop.stop }

    it "calls subscribers in the order of the broadcasts" do
      count.times { |n| event_loop.post { handle(n) } }

      expect(handled_messages).to eq((0...count).to_a)
    end

    it "goes on after a subscriber that failed" do
      event_loop.post { raise "broken" }
      event_loop.post { handled << "good" }

      expect(handled.pop(timeout: 5)).to eq("good")
    end
  end
end
