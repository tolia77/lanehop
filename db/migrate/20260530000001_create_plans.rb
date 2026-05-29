# frozen_string_literal: true

class CreatePlans < ActiveRecord::Migration[8.0]
  def change
    create_table :plans, id: :uuid, default: "gen_random_uuid()" do |t|
      t.string  :name,          null: false
      t.integer :monthly_price, null: false   # kopiyky (integer minor-units); free = 0
      t.string  :currency,      null: false, default: "UAH"
      t.timestamps
    end

    add_index :plans, :name, unique: true

    # Seed the four tiers inline so FK-backfill migrations in the same wave can depend
    # on these rows existing (D-03, D-04 — prices as DB-backed plan facts).
    reversible do |dir|
      dir.up do
        execute <<~SQL
          INSERT INTO plans (id, name, monthly_price, currency, created_at, updated_at)
          VALUES
            (gen_random_uuid(), 'free',     0,      'UAH', NOW(), NOW()),
            (gen_random_uuid(), 'pro',      19900,  'UAH', NOW(), NOW()),
            (gen_random_uuid(), 'advanced', 49900,  'UAH', NOW(), NOW()),
            (gen_random_uuid(), 'business', 149900, 'UAH', NOW(), NOW())
        SQL
      end
    end
  end
end
