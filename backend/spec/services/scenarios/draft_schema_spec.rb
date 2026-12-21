# frozen_string_literal: true

require "rails_helper"

RSpec.describe Scenarios::DraftSchema do
  let(:valid_step) do
    {
      "binary" => "df",
      "args" => [ "-h" ],
      "cwd" => "/",
      "description" => "show free disk space"
    }
  end

  let(:valid_draft) do
    {
      "name" => "disk usage",
      "description" => "report free space on root",
      "command_steps" => [ valid_step ]
    }
  end

  describe ".call (Layer 2 — Dry::Schema.JSON re-validator)" do
    it "accepts a well-formed draft" do
      result = described_class.call(valid_draft)

      expect(result.success?).to be true
      expect(result.errors.to_h).to be_empty
    end

    it "rejects when root name is missing" do
      draft = valid_draft.except("name")

      result = described_class.call(draft)

      expect(result.success?).to be false
      expect(result.errors.to_h).to have_key(:name)
    end

    it "rejects when command_steps is empty (size == 0)" do
      draft = valid_draft.merge("command_steps" => [])

      result = described_class.call(draft)

      expect(result.success?).to be false
      expect(result.errors.to_h[:command_steps].to_s).to match(/less than 1|size/i)
    end

    it "rejects when command_steps has 21 entries" do
      draft = valid_draft.merge("command_steps" => Array.new(21) { valid_step })

      result = described_class.call(draft)

      expect(result.success?).to be false
      expect(result.errors.to_h[:command_steps].to_s).to match(/greater than 20|size/i)
    end

    it "rejects a step missing binary" do
      bad_step = valid_step.except("binary")
      draft = valid_draft.merge("command_steps" => [ bad_step ])

      result = described_class.call(draft)

      expect(result.success?).to be false
      errors = result.errors.to_h
      expect(errors[:command_steps]).to be_present
    end

    it "rejects a per-arg string exceeding 1024 chars with per-arg-indexed error path" do
      too_long = "x" * 1025
      bad_step = valid_step.merge("args" => [ "-h", too_long, "--all" ])
      draft = valid_draft.merge("command_steps" => [ bad_step ])

      result = described_class.call(draft)

      expect(result.success?).to be false
      # Nested path: command_steps.0.args.1 — dry-schema each(:string) annotates per-index.
      errors = result.errors.to_h
      step_errors = errors.dig(:command_steps, 0, :args)
      expect(step_errors).to be_a(Hash)
      expect(step_errors[1].to_s).to match(/greater than 1024|size/i)
    end

    it "rejects a step with 33 args" do
      bad_step = valid_step.merge("args" => Array.new(33) { "x" })
      draft = valid_draft.merge("command_steps" => [ bad_step ])

      result = described_class.call(draft)

      expect(result.success?).to be false
      expect(result.errors.to_h.to_s).to match(/greater than 32|size/i)
    end

    it "accepts a step with description: null (nullable + required path)" do
      step = valid_step.merge("description" => nil)
      draft = valid_draft.merge("command_steps" => [ step ])

      result = described_class.call(draft)

      expect(result.success?).to be true
    end

    it "rejects name with 81 characters (max_size violation)" do
      draft = valid_draft.merge("name" => "x" * 81)

      result = described_class.call(draft)

      expect(result.success?).to be false
      expect(result.errors.to_h[:name].to_s).to match(/80|length|size/i)
    end

    it "rejects extra top-level fields (defense-in-depth for additionalProperties: false)" do
      # Dry::Schema by default ignores unknown keys, but VALIDATOR.call still
      # succeeds because none of the declared rules fail. This sanity check
      # documents the boundary: Layer 1 (OpenRouter strict mode) refuses
      # extras structurally; Layer 2 enforces field bounds. Both layers run.
      result = described_class.call(valid_draft.merge("rogue" => "x"))

      # Layer 2 does not reject extras — Layer 1 is responsible for additionalProperties.
      # This example documents the contract.
      expect(result.success?).to be true
    end
  end

  describe "OPENROUTER_SCHEMA (Layer 1 — strict-mode JSON Schema literal)" do
    let(:schema) { described_class::OPENROUTER_SCHEMA }

    it "is frozen at runtime" do
      expect(schema.frozen?).to be true
    end

    it "sets additionalProperties: false at the root object" do
      expect(schema[:additionalProperties]).to be false
    end

    it "lists every root property in required (strict-mode contract)" do
      root_props = schema[:properties].keys.map(&:to_s)
      required = schema[:required].map(&:to_s)

      expect(required.sort).to eq(root_props.sort)
    end

    it "sets additionalProperties: false at the per-step object" do
      step_schema = schema[:properties][:command_steps][:items]

      expect(step_schema[:additionalProperties]).to be false
    end

    it "lists every per-step property in per-step required (strict-mode contract)" do
      step_schema = schema[:properties][:command_steps][:items]
      step_props = step_schema[:properties].keys.map(&:to_s)
      step_required = step_schema[:required].map(&:to_s)

      expect(step_required.sort).to eq(step_props.sort)
    end

    it "expresses optional per-step description as nullable + required" do
      desc_type = schema[:properties][:command_steps][:items][:properties][:description][:type]

      expect(desc_type).to include("string")
      expect(desc_type).to include("null")
      step_required = schema[:properties][:command_steps][:items][:required].map(&:to_s)
      expect(step_required).to include("description")
    end

    # Bounds (minItems/maxItems/minLength/maxLength) are deliberately absent
    # from the OpenRouter schema: Amazon Bedrock (which OpenRouter routes
    # Anthropic models to) rejects them with HTTP 400. All bounds are enforced
    # server-side by the Dry::Schema VALIDATOR (Layer 2) instead.
    it "omits array/string length keywords for Bedrock compatibility" do
      cs   = schema[:properties][:command_steps]
      args = schema[:properties][:command_steps][:items][:properties][:args]
      desc = schema[:properties][:command_steps][:items][:properties][:description]

      expect(cs).not_to include(:minItems, :maxItems)
      expect(args).not_to include(:maxItems)
      expect(args[:items]).not_to include(:maxLength, :minLength)
      expect(desc).not_to include(:maxLength)
    end
  end
end
