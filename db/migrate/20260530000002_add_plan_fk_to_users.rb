# frozen_string_literal: true

# D-05/D-06: Replace users.plan_name string column with a plan_id FK to plans.
# Three-step migration (Pitfall 4): add nullable FK → backfill via SQL → set NOT NULL + default.
class AddPlanFkToUsers < ActiveRecord::Migration[8.0]
  def up
    # Step 1: add nullable FK (constraint-safe while plan_name still exists).
    add_reference :users, :plan, type: :uuid, foreign_key: true, null: true

    # Step 2: backfill every user's plan_id from their existing plan_name string.
    execute <<~SQL
      UPDATE users u
      SET plan_id = p.id
      FROM plans p
      WHERE p.name = u.plan_name
    SQL

    # Step 3: make plan_id non-null; default new users to the free plan row.
    free_id = select_value("SELECT id FROM plans WHERE name = 'free' LIMIT 1")
    change_column_default :users, :plan_id, free_id
    change_column_null    :users, :plan_id, false

    remove_column :users, :plan_name
  end

  def down
    raise ActiveRecord::IrreversibleMigration
  end
end
