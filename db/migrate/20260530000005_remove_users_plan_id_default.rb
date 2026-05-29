# frozen_string_literal: true

# CR-01: Drop the literal free-plan UUID default on users.plan_id.
#
# Migration 20260530000002 baked the dev free-plan UUID into the column default.
# Plan ids are gen_random_uuid(), so that literal does not exist after db:schema:load
# in a fresh/test environment, producing FK violations on user insert. New users get
# their plan from User#assign_default_plan (resolved by name), so no DB default is needed.
class RemoveUsersPlanIdDefault < ActiveRecord::Migration[8.0]
  def up
    change_column_default :users, :plan_id, from: "8749705f-417b-4c58-b3e4-5e4caac9fc7a", to: nil
  end

  def down
    free_id = select_value("SELECT id FROM plans WHERE name = 'free' LIMIT 1")
    change_column_default :users, :plan_id, free_id
  end
end
