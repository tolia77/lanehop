class RedesignPermissionsGroups < ActiveRecord::Migration[8.0]
  def up
    add_column :permissions_groups, :access_clipboard, :boolean, default: false, null: false
    add_column :permissions_groups, :files_read,       :boolean, default: false, null: false
    add_column :permissions_groups, :files_write,      :boolean, default: false, null: false

    # Backfill: anyone who had see_screen pre-migration was de facto
    # authorized for clipboard and file ops (no permission gate existed).
    # Preserve effective access rather than silently revoking.
    PermissionsGroup.reset_column_information
    PermissionsGroup.where(see_screen: true).update_all(
      access_clipboard: true, files_read: true, files_write: true
    )

    remove_column :permissions_groups, :see_system_info
  end

  def down
    add_column :permissions_groups, :see_system_info, :boolean, default: false
    remove_column :permissions_groups, :access_clipboard
    remove_column :permissions_groups, :files_read
    remove_column :permissions_groups, :files_write
  end
end
