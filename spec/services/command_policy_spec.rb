# frozen_string_literal: true

require "rails_helper"

RSpec.describe CommandPolicy do
  def evaluate(binary, args = [], cwd = "/", device: nil)
    described_class.evaluate(binary: binary, args: args, cwd: cwd, device: device)
  end

  it "allows a simple read-only command without confirmation" do
    v = evaluate("ls", %w[-la])
    expect(v.decision).to eq(:allow)
    expect(v.reason).to eq(:read_only)
  end

  it "no longer denies a harmless pipe — it routes to operator confirmation" do
    v = evaluate("tasklist", %w[| findstr Memory])
    expect(v.decision).to eq(:needs_confirm)
    expect(v.reason).to eq(:operator_review)
  end

  it "requires confirmation for a non-read-only single command" do
    expect(evaluate("npm", %w[install]).decision).to eq(:needs_confirm)
  end

  it "denies an irreversible command" do
    v = evaluate("rm", %w[-rf /])
    expect(v.decision).to eq(:deny)
    expect(v.reason).to eq(:irreversible)
  end

  it "denies an irreversible command hidden after a pipe" do
    expect(evaluate("ls", %w[| rm -rf /]).decision).to eq(:deny)
  end

  it "never auto-allows a compound command even if the head is read-only" do
    # a pipe means the operator must see the whole thing
    expect(evaluate("ls", %w[| something]).decision).to eq(:needs_confirm)
  end

  it "denies empty binary" do
    v = evaluate("")
    expect(v.decision).to eq(:deny)
    expect(v.reason).to eq(:empty_binary)
  end

  describe ".warn_missing_paths!" do
    it "does not raise even when paths are missing" do
      expect { described_class.warn_missing_paths! }.not_to raise_error
    end
  end

  describe ".dry_intent_check" do
    it "annotates a string-keyed step that matches a pattern" do
      step = { "binary" => "find", "args" => [ "/", "-delete" ] }
      annotation = described_class.dry_intent_check(step)
      expect(annotation).to eq(pattern: "find_delete", message_key: "scenarios.ai.dry_intent.find_delete")
    end

    it "annotates a symbol-keyed step identically (deep_symbolize_keys path)" do
      step = { binary: "find", args: [ "/", "-delete" ] }
      annotation = described_class.dry_intent_check(step)
      expect(annotation).to eq(pattern: "find_delete", message_key: "scenarios.ai.dry_intent.find_delete")
    end

    it "returns nil for a benign step" do
      step = { "binary" => "ls", "args" => [ "-la", "/tmp" ] }
      expect(described_class.dry_intent_check(step)).to be_nil
    end

    it "returns nil when step is not a Hash (defensive)" do
      expect(described_class.dry_intent_check(nil)).to be_nil
      expect(described_class.dry_intent_check("not a hash")).to be_nil
    end
  end
end
