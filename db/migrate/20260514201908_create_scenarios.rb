class CreateScenarios < ActiveRecord::Migration[8.0]
  def change
    create_table :scenarios, id: :uuid, default: 'gen_random_uuid()' do |t|
      t.references :user, type: :uuid, null: false, foreign_key: true
      t.string :name, null: false, limit: 80
      t.text :description, limit: 500
      t.jsonb :command_steps, null: false, default: []
      t.references :pinned_device, type: :uuid, foreign_key: { to_table: :devices, on_delete: :nullify }
      t.boolean :is_shared, null: false, default: false
      t.boolean :created_via_ai, null: false, default: false
      t.timestamps
    end

    add_index :scenarios, %i[user_id name], unique: true, name: "index_scenarios_on_user_and_name"

    # EDIT-05 / SAFETY-06: jsonb must be an array of <=20 entries.
    execute <<~SQL
      ALTER TABLE scenarios
      ADD CONSTRAINT scenarios_command_steps_shape
      CHECK (jsonb_typeof(command_steps) = 'array' AND jsonb_array_length(command_steps) <= 20)
    SQL
  end
end
