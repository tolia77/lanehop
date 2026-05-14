class CreateScenarioRuns < ActiveRecord::Migration[8.0]
  def change
    create_table :scenario_runs, id: :uuid, default: 'gen_random_uuid()' do |t|
      t.references :user, type: :uuid, null: false, foreign_key: true
      t.references :device, type: :uuid, foreign_key: { on_delete: :nullify }
      t.references :scenario, type: :uuid, foreign_key: { on_delete: :nullify }
      t.string :scenario_name_snapshot, null: false, limit: 80
      t.integer :step_count, null: false
      t.datetime :started_at
      t.datetime :ended_at
      t.string :status, null: false
      t.integer :failed_step_index
      t.integer :total_ai_gen_tokens
      t.timestamps
    end

    # RUN-04 / D-13 forward dep: single-in-flight enforcement at DB level.
    # Dormant in P21; first populated by Plan 22's ScenarioRunner.
    add_index :scenario_runs, :device_id, unique: true, where: "status = 'running'",
              name: "index_scenario_runs_unique_running_per_device"

    add_index :scenario_runs, %i[user_id started_at], name: "index_scenario_runs_on_user_and_started"
  end
end
