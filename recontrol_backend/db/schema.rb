# This file is auto-generated from the current state of the database. Instead
# of editing this file, please use the migrations feature of Active Record to
# incrementally modify your database, and then regenerate this schema definition.
#
# This file is the source Rails uses to define your schema when running `bin/rails
# db:schema:load`. When creating a new database, `bin/rails db:schema:load` tends to
# be faster and is potentially less error prone than running all of your
# migrations from scratch. Old migrations may fail to apply correctly if those
# migrations use external dependencies or application code.
#
# It's strongly recommended that you check this file into your version control system.

ActiveRecord::Schema[8.1].define(version: 2026_06_01_000001) do
  # These are extensions that must be enabled in order to support this database
  enable_extension "pg_catalog.plpgsql"
  enable_extension "pgcrypto"

  create_table "ai_sessions", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.datetime "created_at", null: false
    t.uuid "device_id"
    t.datetime "ended_at"
    t.bigint "input_tokens"
    t.string "model", null: false
    t.bigint "output_tokens"
    t.datetime "started_at", null: false
    t.string "stop_reason"
    t.integer "turn_count", default: 0, null: false
    t.datetime "updated_at", null: false
    t.uuid "user_id", null: false
    t.index ["device_id"], name: "index_ai_sessions_on_device_id"
    t.index ["user_id", "started_at"], name: "index_ai_sessions_on_user_id_and_started_at"
    t.index ["user_id"], name: "index_ai_sessions_on_user_id"
  end

  create_table "ai_usages", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.datetime "created_at", null: false
    t.integer "scenario_drafts_count", default: 0, null: false
    t.bigint "tokens_used", default: 0, null: false
    t.datetime "updated_at", null: false
    t.date "usage_date", null: false
    t.uuid "user_id", null: false
    t.index ["user_id", "usage_date"], name: "index_ai_usages_on_user_and_date", unique: true
    t.index ["user_id"], name: "index_ai_usages_on_user_id"
  end

  create_table "device_shares", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.datetime "created_at", null: false
    t.uuid "device_id", null: false
    t.datetime "expires_at"
    t.uuid "permissions_group_id", null: false
    t.string "status"
    t.datetime "updated_at", null: false
    t.uuid "user_id", null: false
    t.index ["device_id"], name: "index_device_shares_on_device_id"
    t.index ["permissions_group_id"], name: "index_device_shares_on_permissions_group_id"
    t.index ["user_id"], name: "index_device_shares_on_user_id"
  end

  create_table "devices", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.datetime "created_at", null: false
    t.datetime "last_active_at"
    t.string "name"
    t.string "platform_name"
    t.string "platform_version"
    t.string "status"
    t.datetime "updated_at", null: false
    t.uuid "user_id", null: false
    t.index ["user_id"], name: "index_devices_on_user_id"
  end

  create_table "permissions_groups", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.boolean "access_clipboard", default: false, null: false
    t.boolean "access_keyboard"
    t.boolean "access_mouse"
    t.boolean "access_terminal"
    t.datetime "created_at", null: false
    t.boolean "files_read", default: false, null: false
    t.boolean "files_write", default: false, null: false
    t.boolean "manage_power"
    t.string "name"
    t.boolean "see_screen"
    t.datetime "updated_at", null: false
    t.uuid "user_id", null: false
    t.index ["user_id"], name: "index_permissions_groups_on_user_id"
  end

  create_table "plans", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.datetime "created_at", null: false
    t.string "currency", default: "UAH", null: false
    t.integer "monthly_price", null: false
    t.string "name", null: false
    t.datetime "updated_at", null: false
    t.index ["name"], name: "index_plans_on_name", unique: true
  end

  create_table "scenario_run_steps", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.string "binary_snapshot", limit: 128, null: false
    t.datetime "created_at", null: false
    t.integer "elapsed_ms"
    t.datetime "ended_at"
    t.integer "exit_code"
    t.uuid "scenario_run_id", null: false
    t.datetime "started_at"
    t.string "status", null: false
    t.string "stderr_first_line", limit: 120
    t.integer "step_index", null: false
    t.datetime "updated_at", null: false
    t.index ["scenario_run_id", "step_index"], name: "index_scenario_run_steps_on_run_and_index", unique: true
    t.index ["scenario_run_id"], name: "index_scenario_run_steps_on_scenario_run_id"
  end

  create_table "scenario_runs", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.datetime "created_at", null: false
    t.uuid "device_id"
    t.datetime "ended_at"
    t.integer "failed_step_index"
    t.uuid "scenario_id"
    t.string "scenario_name_snapshot", limit: 80, null: false
    t.datetime "started_at"
    t.string "status", null: false
    t.integer "step_count", null: false
    t.integer "total_ai_gen_tokens"
    t.datetime "updated_at", null: false
    t.uuid "user_id", null: false
    t.index ["device_id"], name: "index_scenario_runs_on_device_id"
    t.index ["device_id"], name: "index_scenario_runs_unique_running_per_device", unique: true, where: "((status)::text = 'running'::text)"
    t.index ["scenario_id"], name: "index_scenario_runs_on_scenario_id"
    t.index ["user_id", "started_at"], name: "index_scenario_runs_on_user_and_started"
    t.index ["user_id"], name: "index_scenario_runs_on_user_id"
  end

  create_table "scenarios", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.jsonb "command_steps", default: [], null: false
    t.datetime "created_at", null: false
    t.boolean "created_via_ai", default: false, null: false
    t.integer "created_via_ai_token_count"
    t.text "description"
    t.boolean "is_shared", default: false, null: false
    t.string "name", limit: 80, null: false
    t.uuid "pinned_device_id"
    t.datetime "updated_at", null: false
    t.uuid "user_id", null: false
    t.index ["pinned_device_id"], name: "index_scenarios_on_pinned_device_id"
    t.index ["user_id", "name"], name: "index_scenarios_on_user_and_name", unique: true
    t.index ["user_id"], name: "index_scenarios_on_user_id"
    t.check_constraint "jsonb_typeof(command_steps) = 'array'::text AND jsonb_array_length(command_steps) <= 20", name: "scenarios_command_steps_shape"
  end

  create_table "sessions", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.string "client_type"
    t.datetime "created_at", null: false
    t.uuid "device_id"
    t.datetime "expires_at"
    t.string "jti"
    t.string "session_key"
    t.string "status"
    t.datetime "updated_at", null: false
    t.uuid "user_id", null: false
    t.index ["device_id"], name: "index_sessions_on_device_id"
    t.index ["user_id"], name: "index_sessions_on_user_id"
  end

  create_table "subscription_events", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.datetime "created_at", null: false
    t.string "event_type", null: false
    t.string "from_state"
    t.jsonb "metadata", default: {}, null: false
    t.uuid "subscription_id", null: false
    t.string "to_state"
    t.uuid "user_id", null: false
    t.index ["subscription_id"], name: "index_subscription_events_on_subscription_id"
    t.index ["user_id"], name: "index_subscription_events_on_user_id"
  end

  create_table "subscriptions", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.datetime "created_at", null: false
    t.string "liqpay_order_id"
    t.string "liqpay_token"
    t.datetime "period_end"
    t.datetime "period_start"
    t.uuid "plan_id", null: false
    t.uuid "scheduled_plan_id"
    t.integer "state", null: false
    t.datetime "updated_at", null: false
    t.uuid "user_id", null: false
    t.index ["liqpay_order_id"], name: "index_subscriptions_on_liqpay_order_id", unique: true, where: "(liqpay_order_id IS NOT NULL)"
    t.index ["plan_id"], name: "index_subscriptions_on_plan_id"
    t.index ["scheduled_plan_id"], name: "index_subscriptions_on_scheduled_plan_id"
    t.index ["user_id"], name: "index_subscriptions_on_user_id"
  end

  create_table "users", id: :uuid, default: -> { "gen_random_uuid()" }, force: :cascade do |t|
    t.datetime "created_at", null: false
    t.string "email"
    t.string "locale", default: "en", null: false
    t.string "password_digest"
    t.uuid "plan_id", null: false
    t.integer "role"
    t.datetime "updated_at", null: false
    t.string "username"
    t.index ["plan_id"], name: "index_users_on_plan_id"
    t.check_constraint "locale::text = ANY (ARRAY['en'::character varying::text, 'uk'::character varying::text])", name: "users_locale_check"
  end

  add_foreign_key "ai_sessions", "devices", on_delete: :nullify
  add_foreign_key "ai_sessions", "users"
  add_foreign_key "ai_usages", "users"
  add_foreign_key "device_shares", "devices"
  add_foreign_key "device_shares", "permissions_groups"
  add_foreign_key "device_shares", "users"
  add_foreign_key "devices", "users"
  add_foreign_key "permissions_groups", "users"
  add_foreign_key "scenario_run_steps", "scenario_runs", on_delete: :cascade
  add_foreign_key "scenario_runs", "devices", on_delete: :nullify
  add_foreign_key "scenario_runs", "scenarios", on_delete: :nullify
  add_foreign_key "scenario_runs", "users"
  add_foreign_key "scenarios", "devices", column: "pinned_device_id", on_delete: :nullify
  add_foreign_key "scenarios", "users"
  add_foreign_key "sessions", "devices"
  add_foreign_key "sessions", "users"
  add_foreign_key "subscription_events", "subscriptions"
  add_foreign_key "subscription_events", "users"
  add_foreign_key "subscriptions", "plans"
  add_foreign_key "subscriptions", "plans", column: "scheduled_plan_id"
  add_foreign_key "subscriptions", "users"
  add_foreign_key "users", "plans"
end
