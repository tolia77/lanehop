# frozen_string_literal: true

require "rails_helper"

RSpec.describe AiTools::RunCommand do
  let(:user)   { create(:user) }
  let(:device) { create(:device, user: user) }
  let(:tool)   { described_class.new(device: device) }

  describe "constants" do
    it "uses run_command as NAME and 'Run command' as HUMAN_LABEL" do
      expect(described_class::NAME).to eq("run_command")
      expect(described_class::HUMAN_LABEL).to eq("Run command")
      expect(described_class::DESCRIPTION).to match(/stdout/i).and match(/exit/i)
    end
  end

  describe ".to_openrouter_definition" do
    it "exposes binary/args/cwd as required JSON Schema fields (TOOL-01)" do
      params = described_class.to_openrouter_definition[:function][:parameters]
      expect(params["required"]).to include("binary", "args", "cwd")
      expect(params["properties"]["binary"]["type"]).to eq("string")
      expect(params["properties"]["cwd"]["type"]).to eq("string")
      expect(params["properties"]["args"]["type"]).to eq("array")
    end
  end

  describe "registration" do
    it "auto-registers under run_command (D-10)" do
      expect(AiTools.fetch("run_command")).to eq(described_class)
    end
  end

  describe "#call" do
    before do
      allow(tool).to receive(:policy_verdict).and_return(
        CommandPolicy::Verdict.new(decision: :allow, reason: :read_only, resolved_binary: "ls")
      )
    end

    let(:dispatch_response) do
      {
        id: "x", status: "ok",
        result: { stdout: "foo\n", stderr: "", exit_code: 0, elapsed_seconds: 0.012 }
      }
    end

    it "dispatches a terminal.runCommand payload with binary/args/cwd (TOOL-08)" do
      expect(CommandBridge).to receive(:dispatch).with(
        device: device,
        payload: {
          command: "terminal.runCommand",
          payload: { binary: "ls", args: ["-la", "/tmp"], cwd: "/home/user" }
        },
        tool_call_id: anything
      ).and_return(dispatch_response)

      result = tool.call(binary: "ls", args: ["-la", "/tmp"], cwd: "/home/user")
      expect(result).to eq({ stdout: "foo\n", stderr: "", exit: 0, elapsed: 0.012 })
    end

    it "rejects missing cwd with invalid_arguments envelope (D-12, TOOL-06)" do
      expect(CommandBridge).not_to receive(:dispatch)
      out = tool.call(binary: "ls", args: [])
      expect(out[:error]).to eq("invalid_arguments")
      expect(out[:details]).to have_key(:cwd)
    end

    it "rejects non-string entries in args" do
      expect(CommandBridge).not_to receive(:dispatch)
      out = tool.call(binary: "ls", args: ["-la", 5], cwd: "/tmp")
      expect(out[:error]).to eq("invalid_arguments")
      expect(out[:details]).to have_key(:args)
    end

    it "rejects empty binary string" do
      expect(CommandBridge).not_to receive(:dispatch)
      out = tool.call(binary: "", args: [], cwd: "/tmp")
      expect(out[:error]).to eq("invalid_arguments")
      expect(out[:details]).to have_key(:binary)
    end
  end

  describe "#policy_verdict (Phase 19 / D-03 default delegation)" do
    it "RunCommand inherits the default policy_verdict from Base (no override)" do
      expect(described_class.instance_method(:policy_verdict).owner).to eq(AiTools::Base)
    end
  end

  # v2.0.0 intent-based policy regression — drive the REAL CommandPolicy.evaluate
  # (no policy_verdict stub) through RunCommand so the live-agent path is proven.
  describe "live policy routing (no verdict stub)" do
    let(:dispatch_response) do
      { id: "x", status: "ok", result: { stdout: "out\n", stderr: "", exit_code: 0, elapsed_seconds: 0.01 } }
    end

    it "allows a read-only single command and dispatches without a confirmation envelope" do
      # `ls` is in READ_ONLY and not compound → :allow / :read_only. No agent_runner
      # is supplied; if the policy wrongly routed to :needs_confirm the tool would
      # log 'no agent_runner' and time out instead of dispatching.
      expect(CommandBridge).to receive(:dispatch).and_return(dispatch_response)
      result = tool.call(binary: "ls", args: ["-la"], cwd: "/tmp")
      expect(result).to eq({ stdout: "out\n", stderr: "", exit: 0, elapsed: 0.01 })
    end

    it "requires confirmation for a non-read-only command (mv) instead of dispatching" do
      # `mv` is neither read-only nor irreversible → :needs_confirm. With no
      # agent_runner the confirmation queue times out; the tool must surface the
      # confirmation_timeout sentinel and NEVER dispatch.
      expect(CommandBridge).not_to receive(:dispatch)
      allow_any_instance_of(Queue).to receive(:pop).and_return(nil) # immediate timeout
      result = tool.call(binary: "mv", args: ["/tmp/a", "/tmp/b"], cwd: "/tmp")
      expect(result).to eq({ error: "confirmation_timeout" })
    end

    it "requires confirmation for a compound (piped) read-only command" do
      # `tasklist | findstr Memory` — bare binary is read-only but the command is
      # compound, so the READ_ONLY auto-approve does NOT apply → :needs_confirm.
      expect(CommandBridge).not_to receive(:dispatch)
      allow_any_instance_of(Queue).to receive(:pop).and_return(nil)
      result = tool.call(binary: "tasklist", args: ["|", "findstr", "Memory"], cwd: "C:\\")
      expect(result).to eq({ error: "confirmation_timeout" })
    end

    it "denies an irreversible command with { error: 'policy_denied', reason: :irreversible }" do
      expect(CommandBridge).not_to receive(:dispatch)
      result = tool.call(binary: "rm", args: ["-rf", "/"], cwd: "/")
      expect(result).to eq({ error: "policy_denied", reason: :irreversible })
    end
  end
end
