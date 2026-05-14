# frozen_string_literal: true

require "dry/schema"
require "securerandom"

class Scenario < ApplicationRecord
  # EDIT-06: dry-schema validation for each entry in command_steps[].
  # `id` is a UUID assigned in before_validation if missing (LIB-07).
  STEP_SCHEMA = Dry::Schema.Params do
    required(:id).filled(:string, format?: /\A[0-9a-f-]{36}\z/i)
    required(:binary).filled(:string, min_size?: 1, max_size?: 128)
    required(:args).array(:string)
    required(:cwd).filled(:string, max_size?: 512)
    optional(:description).maybe(:string, max_size?: 200)
    optional(:classified_intent_at_save).hash
    # Verdict-at-save is set by controller from the in-memory evaluate result
    # and is NOT persisted; allow but ignore on input.
    optional(:verdict_at_save).hash
  end

  belongs_to :user
  belongs_to :pinned_device, class_name: "Device", optional: true
  has_many :scenario_runs, dependent: :nullify

  validates :name, presence: true, length: { in: 1..80 },
            uniqueness: { scope: :user_id, case_sensitive: false }
  validates :description, length: { maximum: 500 }, allow_nil: true
  validate  :command_steps_present_and_bounded
  validate  :command_steps_each_match_schema

  before_validation :assign_step_ids
  before_save       :write_classified_intent_at_save

  private

  def command_steps_present_and_bounded
    arr = command_steps.is_a?(Array) ? command_steps : []
    errors.add(:command_steps, :too_short) if arr.empty?
    errors.add(:command_steps, :too_long)  if arr.length > 20
  end

  def command_steps_each_match_schema
    return unless command_steps.is_a?(Array)
    command_steps.each_with_index do |step, idx|
      result = STEP_SCHEMA.call(step.is_a?(Hash) ? step.deep_symbolize_keys : {})
      next if result.success?
      errors.add(:command_steps, "step[#{idx}] invalid: #{result.errors.to_h.inspect}")
    end
  end

  # LIB-07: every step gets a server-generated UUID. Preserves any existing
  # `id` so history references stay stable.
  def assign_step_ids
    return unless command_steps.is_a?(Array)
    self.command_steps = command_steps.map do |step|
      step = step.deep_symbolize_keys if step.is_a?(Hash)
      next step unless step.is_a?(Hash)
      step[:id] = SecureRandom.uuid if step[:id].to_s.empty?
      step
    end
  end

  # D-09 / D-11 / D-12: snapshot save-time policy verdict per step in
  # platform-agnostic mode. `classified_intent_at_save = {decision, reason, policy_version}`.
  def write_classified_intent_at_save
    return unless command_steps.is_a?(Array)
    self.command_steps = command_steps.map do |step|
      step = step.deep_symbolize_keys if step.is_a?(Hash)
      next step unless step.is_a?(Hash)
      verdict = CommandPolicy.evaluate(
        binary: step[:binary].to_s,
        args:   Array(step[:args]),
        cwd:    step[:cwd].to_s
        # device: intentionally nil — D-11 platform-agnostic save-time mode
      )
      step[:classified_intent_at_save] = {
        decision:       verdict.decision.to_s,
        reason:         verdict.reason.to_s,
        policy_version: CommandPolicy::VERSION
      }
      step
    end
  end
end
