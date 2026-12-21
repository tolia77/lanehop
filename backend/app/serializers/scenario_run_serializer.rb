# frozen_string_literal: true

class ScenarioRunSerializer < ActiveModel::Serializer
  attributes :id, :user_id, :device_id, :scenario_id,
             :scenario_name_snapshot, :step_count,
             :started_at, :ended_at, :status,
             :failed_step_index, :total_ai_gen_tokens,
             :created_at, :updated_at
end
