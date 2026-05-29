# frozen_string_literal: true

# D-05/D-06: Replace subscriptions.plan string column with a plan_id FK to plans.
# Three-step migration (Pitfall 4): add nullable FK → backfill via SQL → set NOT NULL.
class AddPlanFkToSubscriptions < ActiveRecord::Migration[8.0]
  def up
    # Step 1: add nullable FK.
    add_reference :subscriptions, :plan, type: :uuid, foreign_key: true, null: true

    # Step 2: backfill every subscription's plan_id from the existing plan string.
    execute <<~SQL
      UPDATE subscriptions s
      SET plan_id = p.id
      FROM plans p
      WHERE p.name = s.plan
    SQL

    # Step 3: make plan_id non-null. Subscriptions always set plan explicitly — no default needed.
    change_column_null :subscriptions, :plan_id, false

    remove_column :subscriptions, :plan
  end

  def down
    raise ActiveRecord::IrreversibleMigration
  end
end
