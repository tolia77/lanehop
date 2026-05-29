# frozen_string_literal: true

# D-14: Deferred downgrade column — scheduled_plan_id references plans.
# Column name does not follow the default Rails convention (plan_id), so explicit to_table is required.
class AddScheduledPlanToSubscriptions < ActiveRecord::Migration[8.0]
  def change
    add_reference :subscriptions, :scheduled_plan, type: :uuid,
                  foreign_key: { to_table: :plans }, null: true
  end
end
