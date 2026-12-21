class CreateScenarioRunSteps < ActiveRecord::Migration[8.0]
  def change
    create_table :scenario_run_steps, id: :uuid, default: 'gen_random_uuid()' do |t|
      t.references :scenario_run, type: :uuid, null: false, foreign_key: { on_delete: :cascade }
      t.integer :step_index, null: false
      t.string :binary_snapshot, null: false, limit: 128
      t.datetime :started_at
      t.datetime :ended_at
      t.string :status, null: false
      t.integer :exit_code
      t.integer :elapsed_ms
      t.string :stderr_first_line, limit: 120
      t.timestamps
    end

    add_index :scenario_run_steps, %i[scenario_run_id step_index],
              unique: true, name: "index_scenario_run_steps_on_run_and_index"
  end
end
