class PermissionsGroup < ApplicationRecord
  belongs_to :user

  # All permission booleans default to false. New shares are deny-by-default;
  # owners opt recipients in explicitly. The DB-level default + NOT NULL on
  # the new columns is the source of truth; these `attribute` lines keep the
  # in-memory `.new` instance consistent with persisted defaults.
  attribute :see_screen,       :boolean, default: false
  attribute :access_mouse,     :boolean, default: false
  attribute :access_keyboard,  :boolean, default: false
  attribute :access_terminal,  :boolean, default: false
  attribute :manage_power,     :boolean, default: false
  attribute :access_clipboard, :boolean, default: false
  attribute :files_read,       :boolean, default: false
  attribute :files_write,      :boolean, default: false
end
