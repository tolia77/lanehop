# frozen_string_literal: true

require "dry/schema"

# Scenarios::DraftSchema
# ----------------------
# AI-03 (Phase 23): two-layer JSON-schema enforcement for AI-generated scenario
# drafts.
#
# Layer 1 — OPENROUTER_SCHEMA: strict-mode JSON Schema literal handed verbatim
# to OpenRouter as the inner `json_schema.schema` of
# `response_format: { type: "json_schema", strict: true, json_schema:
# { name: "scenario_draft", schema: OPENROUTER_SCHEMA, strict: true } }`.
#
# STRUCTURAL ONLY. Amazon Bedrock (which OpenRouter routes Anthropic models to)
# rejects non-structural JSON Schema constraints — `maxItems`, `minItems`,
# `maxLength`, `minLength`, `pattern` — with HTTP 400
# `"For 'array' type, property 'maxItems' is not supported"`. Keeping the
# schema purely structural (type / properties / required / additionalProperties
# / items) is the lowest-common-denominator across OpenAI, Anthropic-direct,
# Bedrock, and Gemini.
#
# Constraints still required for strict mode:
#   - `additionalProperties: false` on every object level (root + per-step)
#   - every property listed in `properties` MUST also appear in `required`
#     (no optional fields under strict mode — model an optional field as
#     `type: ["string", "null"]` and keep it in `required`)
#
# All BOUNDS (1..20 steps, args ≤32, per-arg ≤1024 chars, name ≤80, etc.) are
# enforced server-side by Layer 2 (`VALIDATOR` below). The schema's job is to
# shape the JSON; the validator's job is to gate it.
#
# Layer 2 — VALIDATOR: Dry::Schema.JSON re-validator. Runs AFTER
# `JSON.parse(content)` in `Scenarios::DraftsController#create`. Defense-in-
# depth against strict-mode "lying" (AI-SPEC §1 Critical Failure #2 / RESEARCH
# Pitfall #3) — models occasionally emit extra fields, off-by-one item counts
# (>20 / <1 steps), wrong types, over-long per-arg strings. On failure the
# controller renders HTTP 422 `draft_unparseable` with `result.errors.to_h`.
#
# Entry point: `Scenarios::DraftSchema.call(hash) → Dry::Schema::Result`.
# Caller deep_symbolize_keys NOT required — `.call` does it internally so
# string-keyed JSON parses route through unchanged.
module Scenarios
  module DraftSchema
    module_function

    OPENROUTER_SCHEMA = {
      type: "object",
      additionalProperties: false,
      required: %w[name description command_steps],
      properties: {
        name: { type: "string" },
        description: { type: "string" },
        command_steps: {
          type: "array",
          items: {
            type: "object",
            additionalProperties: false,
            required: %w[binary args cwd description],
            properties: {
              binary: { type: "string" },
              args: {
                type: "array",
                items: { type: "string" }
              },
              cwd: { type: "string" },
              # Strict mode forbids optional. Express optional description
              # as nullable + required (model emits "" or null).
              description: { type: %w[string null] }
            }
          }
        }
      }
    }.freeze

    # Dry::Schema.JSON re-validator. `.JSON` (not `.Params`) because the
    # payload arrives as parsed JSON, not as Rails params strings.
    #
    # All bounds (1..20 steps, ≤32 args, per-arg ≤1024 chars) are expressed
    # via built-in predicates so dry-schema produces nested-path error keys
    # the controller surfaces in the 422 `draft_unparseable` body:
    #   { command_steps: { 0 => { args: { 1 => ["..."] } } } }
    VALIDATOR = Dry::Schema.JSON do
      required(:name).filled(:string, min_size?: 1, max_size?: 80)
      required(:description).value(:string, max_size?: 500)
      required(:command_steps).value(:array, min_size?: 1, max_size?: 20).each(:hash) do
        required(:binary).filled(:string, min_size?: 1, max_size?: 128)
        required(:args).value(:array, max_size?: 32).each(:string, max_size?: 1024)
        required(:cwd).filled(:string, min_size?: 1, max_size?: 512)
        required(:description).maybe(:string, max_size?: 200)
      end
    end

    # Entry point — accepts either string- or symbol-keyed hash; returns the
    # Dry::Schema::Result so the controller can branch on `.success?` and
    # surface `.errors.to_h` in the 422 body.
    def call(hash)
      VALIDATOR.call(hash.deep_symbolize_keys)
    end
  end
end
