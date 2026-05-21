# frozen_string_literal: true

require "dry/schema"

# Scenarios::DraftSchema
# ----------------------
# AI-03 (Phase 23): two-layer JSON-schema enforcement for AI-generated scenario
# drafts.
#
# Layer 1 — OPENROUTER_SCHEMA: OpenAI-compatible strict-mode JSON Schema
# literal handed verbatim to OpenRouter as the inner `json_schema.schema` of
# `response_format: { type: "json_schema", strict: true, json_schema:
# { name: "scenario_draft", schema: OPENROUTER_SCHEMA, strict: true } }`.
# Constraints required by strict mode (per AI-SPEC §4b + OpenRouter docs):
#   - `additionalProperties: false` on every object level (root + per-step)
#   - every property listed in `properties` MUST also appear in `required`
#     (no optional fields under strict mode — model an optional field as
#     `type: ["string", "null"]` and keep it in `required`)
#   - `pattern` keyword is NOT used on safety-critical fields (silently
#     dropped on some providers; safety is server-side via Layer 2 +
#     CommandPolicy::FORBIDDEN_META_PATTERN at evaluate-time)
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
        name: { type: "string", minLength: 1, maxLength: 80 },
        description: { type: "string", maxLength: 500 },
        command_steps: {
          type: "array",
          minItems: 1,
          maxItems: 20,
          items: {
            type: "object",
            additionalProperties: false,
            required: %w[binary args cwd description],
            properties: {
              binary: { type: "string", minLength: 1, maxLength: 128 },
              args: {
                type: "array",
                maxItems: 32,
                items: { type: "string", maxLength: 1024 }
              },
              cwd: { type: "string", minLength: 1, maxLength: 512 },
              # Strict mode forbids optional. Express optional description
              # as nullable + required (model emits "" or null).
              description: { type: %w[string null], maxLength: 200 }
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
