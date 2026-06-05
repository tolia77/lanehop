# frozen_string_literal: true

require "rails_helper"

RSpec.describe ConversationHistory do
  describe ".sanitize" do
    it "appends a synthetic tool reply for each orphaned tool_call (string-keyed assistant msg)" do
      messages = [
        { role: "user", content: "list /tmp" },
        { "role" => "assistant", "content" => "",
          "tool_calls" => [ { "id" => "tc-1", "type" => "function",
                              "function" => { "name" => "run_command", "arguments" => "{}" } } ] }
      ]

      out = described_class.sanitize(messages)

      expect(out.length).to eq(3)
      synthetic = out.last
      expect(synthetic[:role]).to eq("tool")
      expect(synthetic[:tool_call_id]).to eq("tc-1")
      expect(JSON.parse(synthetic[:content])).to eq({ "error" => "interrupted" })
    end

    it "does NOT append synthetic replies for tool_calls that already have a tool message" do
      messages = [
        { role: "user", content: "list /tmp" },
        { "role" => "assistant", "content" => "",
          "tool_calls" => [ { "id" => "tc-1", "type" => "function",
                              "function" => { "name" => "run_command", "arguments" => "{}" } } ] },
        { role: "tool", tool_call_id: "tc-1", content: "{\"stdout\":\"ok\"}" }
      ]

      out = described_class.sanitize(messages)

      expect(out).to eq(messages)
    end

    it "is a no-op for a plain text-only conversation" do
      messages = [
        { role: "user", content: "hi" },
        { "role" => "assistant", "content" => "hello" }
      ]
      expect(described_class.sanitize(messages)).to eq(messages)
    end
  end

  describe ".trim" do
    def exchange(n, pad: 0)
      [
        { role: "user", content: "question #{n}" },
        { "role" => "assistant", "content" => "answer #{n}#{'x' * pad}" }
      ]
    end

    it "returns messages unchanged when under the cap" do
      msgs = exchange(1)
      expect(described_class.trim(msgs, cap: 10_000)).to eq(msgs)
    end

    it "drops the oldest whole exchange when over the cap" do
      msgs = exchange(1, pad: 600) + exchange(2, pad: 600) + exchange(3)
      out = described_class.trim(msgs, cap: 800)

      # Exchange 1 dropped entirely; output starts at exchange 2's user message
      # (or later, if exchange 2 also had to go).
      expect(out.first[:role] || out.first["role"]).to eq("user")
      expect(out.map { |m| m[:content] || m["content"] }.join).not_to include("question 1")
      expect(out.to_json.bytesize).to be <= 800
    end

    it "never splits a tool_call/tool pair (drops whole exchanges only)" do
      msgs = [
        { role: "user", content: "q1" },
        { "role" => "assistant", "content" => "",
          "tool_calls" => [ { "id" => "tc-1", "type" => "function",
                              "function" => { "name" => "run_command", "arguments" => "{}" } } ] },
        { role: "tool", tool_call_id: "tc-1", content: "x" * 600 },
        { role: "user", content: "q2" },
        { "role" => "assistant", "content" => "a2" }
      ]
      out = described_class.trim(msgs, cap: 200)

      # The whole tc-1 exchange went together; no dangling assistant tool_calls
      # and no orphan tool reply survive.
      roles = out.map { |m| m[:role] || m["role"] }
      expect(roles).not_to include("tool")
      expect(out.none? { |m| m["tool_calls"] || m[:tool_calls] }).to be(true)
    end

    it "returns [] when even a single exchange exceeds the cap" do
      msgs = exchange(1, pad: 5_000)
      expect(described_class.trim(msgs, cap: 800)).to eq([])
    end
  end
end
