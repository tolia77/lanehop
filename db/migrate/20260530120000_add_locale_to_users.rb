# frozen_string_literal: true

# D-09: Add locale column to users for per-user localized dunning emails.
# Default 'en' means all existing users receive English emails with no backfill needed.
# Check constraint enforces only 'en' or 'uk' values at the database layer.
class AddLocaleToUsers < ActiveRecord::Migration[8.0]
  def change
    add_column :users, :locale, :string, default: "en", null: false
    add_check_constraint :users, "locale IN ('en', 'uk')", name: "users_locale_check"
  end
end
