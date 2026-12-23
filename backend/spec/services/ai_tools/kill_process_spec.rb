# frozen_string_literal: true

require "rails_helper"

RSpec.describe AiTools::KillProcess do
  let(:user)   { create(:user) }
  let(:device) { create(:device, user: user) }
  let(:tool)   { described_class.new(device: device) }

  describe "constants" do
    it "uses kill_process as NAME and 'Kill process' as HUMAN_LABEL" do
      expect(described_class::NAME).to eq("kill_process")
      expect(described_class::HUMAN_LABEL).to eq("Kill process")
      expect(described_class::DESCRIPTION).to match(/destructive/i)
    end
  end

  describe "registration" do
    it "auto-registers under kill_process" do
      expect(AiTools.fetch("kill_process")).to eq(described_class)
    end
  end

  describe ".to_openrouter_definition" do
    it "exposes pid as required integer" do
      params = described_class.to_openrouter_definition[:function][:parameters]
      expect(params["required"]).to include("pid")
      expect(params["properties"]["pid"]["type"]).to eq("integer")
    end
  end

  describe "#call" do
    before do
      allow(tool).to receive(:await_confirmation).and_return(:proceed)
    end

    it "dispatches terminal.killProcess with integer pid" do
      expect(CommandBridge).to receive(:dispatch).with(
        device: device,
        payload: { command: "terminal.killProcess", payload: { pid: 1234 } },
        tool_call_id: anything
      ).and_return({ id: "x", status: "success", result: { success: true } })

      expect(tool.call(pid: 1234)).to eq({ killed: true })
    end

    it "rejects string pid (no shell substitution / no string coercion)" do
      expect(CommandBridge).not_to receive(:dispatch)
      out = tool.call(pid: "1234")
      expect(out[:error]).to eq("invalid_arguments")
      expect(out[:details]).to have_key(:pid)
    end

    it "rejects negative pid" do
      expect(CommandBridge).not_to receive(:dispatch)
      out = tool.call(pid: -1)
      expect(out[:error]).to eq("invalid_arguments")
      expect(out[:details]).to have_key(:pid)
    end

    it "rejects zero pid" do
      expect(CommandBridge).not_to receive(:dispatch)
      out = tool.call(pid: 0)
      expect(out[:error]).to eq("invalid_arguments")
    end

    it "rejects float pid" do
      expect(CommandBridge).not_to receive(:dispatch)
      out = tool.call(pid: 3.14)
      expect(out[:error]).to eq("invalid_arguments")
    end

    it "returns killed: false plus desktop error when the kill fails" do
      allow(CommandBridge).to receive(:dispatch).and_return(
        { id: "x", status: "error", error: "Could not kill process 1234: Access is denied." }
      )
      expect(tool.call(pid: 1234)).to eq(
        { killed: false, error: "Could not kill process 1234: Access is denied." }
      )
    end

    it "passes a tool timeout through" do
      allow(CommandBridge).to receive(:dispatch).and_return({ error: "tool_timeout" })
      expect(tool.call(pid: 1234)).to eq({ error: "tool_timeout" })
    end
  end

  describe "#confirmation_display (card preview)" do
    it "renders as `kill <pid>` instead of the empty run_command shape" do
      display = tool.send(:confirmation_display, { pid: 19648 })
      expect(display).to eq({ command: "kill", args: [ 19648 ] })
    end

    it "feeds a non-empty command into the requires_confirmation envelope" do
      verdict = CommandPolicy::Verdict.new(
        decision: :needs_confirm, reason: :destructive_tool, resolved_binary: nil
      )
      envelope = tool.send(
        :build_requires_confirmation_envelope, { pid: 19648 }, verdict, "conf-1", "tc-1"
      )
      expect(envelope[:command]).to eq("kill")
      expect(envelope[:args]).to eq([ 19648 ])
    end
  end

  describe "#policy_verdict" do
    let(:device) { instance_double("Device", platform_name: "linux") }
    let(:tool)   { described_class.new(device: device) }

    it "always returns :needs_confirm/:destructive_tool" do
      verdict = tool.send(:policy_verdict, { pid: 1234 })
      expect(verdict.decision).to eq(:needs_confirm)
      expect(verdict.reason).to eq(:destructive_tool)
      expect(verdict.resolved_binary).to be_nil
    end
  end
end
