# frozen_string_literal: true

require "rails_helper"

RSpec.describe Scenario, type: :model do
  let(:user) { create(:user) }

  def step_attrs(overrides = {})
    {
      binary: "ls",
      args:   [ "-la" ],
      cwd:    "/tmp"
    }.merge(overrides)
  end

  describe "validations and callbacks" do
    it "is valid with one well-formed step and auto-assigns id + classified_intent_at_save" do
      scenario = described_class.new(
        user: user,
        name: "diagnostics",
        command_steps: [ step_attrs ]
      )
      expect(scenario.save).to be(true), -> { scenario.errors.full_messages.to_s }
      step = scenario.reload.command_steps.first
      expect(step["id"]).to match(/\A[0-9a-f-]{36}\z/i)
      expect(step["classified_intent_at_save"]).to include(
        "decision"       => "allow",
        "reason"         => "read_only",
        "policy_version" => CommandPolicy::VERSION
      )
    end

    it "rejects an empty command_steps array with :too_short" do
      scenario = described_class.new(user: user, name: "empty", command_steps: [])
      expect(scenario).not_to be_valid
      expect(scenario.errors.details[:command_steps]).to include(a_hash_including(error: :too_short))
    end

    it "rejects a 21-step array with :too_long (model validation)" do
      steps = Array.new(21) { step_attrs }
      scenario = described_class.new(user: user, name: "big", command_steps: steps)
      expect(scenario).not_to be_valid
      expect(scenario.errors.details[:command_steps]).to include(a_hash_including(error: :too_long))
    end

    it "DB CHECK rejects a bypassed 21-step insert (validation skipped)" do
      steps = Array.new(21) do
        { id: SecureRandom.uuid, binary: "ls", args: [ "-la" ], cwd: "/tmp" }
      end
      scenario = described_class.new(user: user, name: "huge", command_steps: steps)
      expect do
        scenario.save(validate: false)
      end.to raise_error(ActiveRecord::StatementInvalid, /scenarios_command_steps_shape/)
    end

    it "rejects a step missing :binary via STEP_SCHEMA" do
      bad = { args: [ "-la" ], cwd: "/tmp" }
      scenario = described_class.new(user: user, name: "no-binary", command_steps: [ bad ])
      expect(scenario).not_to be_valid
      msg = scenario.errors[:command_steps].join(" ")
      expect(msg).to match(/binary/i)
    end

    it "rejects duplicate name within the same user (case-insensitive)" do
      described_class.create!(user: user, name: "diag", command_steps: [ step_attrs ])
      dup = described_class.new(user: user, name: "DIAG", command_steps: [ step_attrs ])
      expect(dup).not_to be_valid
      expect(dup.errors[:name]).to be_present
    end

    it "allows the same name across different users" do
      other = create(:user)
      described_class.create!(user: user, name: "diag", command_steps: [ step_attrs ])
      twin = described_class.new(user: other, name: "diag", command_steps: [ step_attrs ])
      expect(twin).to be_valid
    end
  end

  describe "#assign_step_ids" do
    it "preserves an existing valid UUID and fills only missing ones" do
      existing = SecureRandom.uuid
      scenario = described_class.new(
        user: user,
        name: "mixed",
        command_steps: [
          step_attrs(id: existing),
          step_attrs
        ]
      )
      expect(scenario.save).to be(true), -> { scenario.errors.full_messages.to_s }
      ids = scenario.command_steps.map { |s| s[:id] || s["id"] }
      expect(ids.first).to eq(existing)
      expect(ids.last).to match(/\A[0-9a-f-]{36}\z/i)
      expect(ids.last).not_to eq(existing)
    end
  end

  describe "#write_classified_intent_at_save" do
    it "writes {decision, reason, policy_version} for a read-only binary" do
      scenario = described_class.create!(
        user: user,
        name: "allow-step",
        command_steps: [ step_attrs(binary: "ls") ]
      )
      intent = scenario.reload.command_steps.first["classified_intent_at_save"]
      expect(intent.keys).to contain_exactly("decision", "reason", "policy_version")
      expect(intent["decision"]).to eq("allow")
      expect(intent["reason"]).to eq("read_only")
      expect(intent["policy_version"]).to eq(CommandPolicy::VERSION)
    end

    it "writes :needs_confirm/:operator_review for a non-read-only, non-irreversible binary" do
      # v2.0.0: `mv` is neither read-only nor irreversible → operator confirmation.
      scenario = described_class.create!(
        user: user,
        name: "mv-step",
        command_steps: [ step_attrs(binary: "mv", args: [ "/tmp/a", "/tmp/b" ]) ]
      )
      intent = scenario.reload.command_steps.first["classified_intent_at_save"]
      expect(intent["decision"]).to eq("needs_confirm")
      expect(intent["reason"]).to eq("operator_review")
      expect(intent["policy_version"]).to eq(CommandPolicy::VERSION)
    end

    it "writes :deny/:irreversible for an irreversible binary (rm -rf /)" do
      scenario = described_class.create!(
        user: user,
        name: "rm-rf-step",
        command_steps: [ step_attrs(binary: "rm", args: [ "-rf", "/" ], cwd: "/") ]
      )
      intent = scenario.reload.command_steps.first["classified_intent_at_save"]
      expect(intent["decision"]).to eq("deny")
      expect(intent["reason"]).to eq("irreversible")
      expect(intent["policy_version"]).to eq(CommandPolicy::VERSION)
    end

    it "matches verdict from CommandPolicy.evaluate(..., device: nil)" do
      verdict = CommandPolicy.evaluate(binary: "ls", args: [ "-la" ], cwd: "/tmp", device: nil)
      scenario = described_class.create!(
        user: user,
        name: "verdict-match",
        command_steps: [ step_attrs(binary: "ls") ]
      )
      intent = scenario.reload.command_steps.first["classified_intent_at_save"]
      expect(intent["decision"]).to eq(verdict.decision.to_s)
      expect(intent["reason"]).to eq(verdict.reason.to_s)
    end
  end

  describe "#nullify_ai_token_count_unless_ai (before_save)" do
    it "nullifies created_via_ai_token_count when created_via_ai is false" do
      scenario = described_class.create!(
        user:                        user,
        name:                        "manual-scenario",
        command_steps:               [ step_attrs ],
        created_via_ai:              false,
        created_via_ai_token_count:  42
      )
      expect(scenario.reload.created_via_ai_token_count).to be_nil
    end

    it "preserves created_via_ai_token_count when created_via_ai is true" do
      scenario = described_class.create!(
        user:                        user,
        name:                        "ai-scenario",
        command_steps:               [ step_attrs ],
        created_via_ai:              true,
        created_via_ai_token_count:  150
      )
      expect(scenario.reload.created_via_ai_token_count).to eq(150)
    end

    it "also nullifies on update when created_via_ai is changed to false" do
      scenario = described_class.create!(
        user:                        user,
        name:                        "ai-then-manual",
        command_steps:               [ step_attrs ],
        created_via_ai:              true,
        created_via_ai_token_count:  200
      )
      scenario.update!(created_via_ai: false)
      expect(scenario.reload.created_via_ai_token_count).to be_nil
    end
  end
end
