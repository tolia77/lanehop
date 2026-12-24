# frozen_string_literal: true

# Tells a device on `device_<id>` what a guest may do now, whenever that changes:
# DeviceShare does it for each of its own changes, permissions_groups#update for
# every share the group covers. The desktop applies it to the running session if
# that guest is connected, and ends the session without `see_screen`.
#
# The snapshot has the same form as the one CommandChannel sends with an offer.
class PermissionsBroadcaster
  KEYS = %i[see_screen access_mouse access_keyboard access_terminal manage_power access_clipboard files_read files_write].freeze

  class << self
    def broadcast_for_group(permissions_group)
      DeviceShare.where(permissions_group_id: permissions_group.id).includes(:device).each do |share|
        broadcast_to(user_id: share.user_id, device_id: share.device_id)
      end
    end

    # Tells the device what a guest may do now, whichever share decides that.
    def broadcast_to(user_id:, device_id:)
      ActionCable.server.broadcast(
        "device_#{device_id}",
        {
          command: "permissions.update",
          payload: {
            recipient_user_id: user_id,
            permissions: snapshot(DeviceShare.granting(user_id:, device_id:))
          }
        }
      )
    end

    # What a share allows, and for how many more seconds. Without a share: nothing.
    def snapshot(share)
      group = share&.permissions_group
      KEYS.index_with { |k| group ? group.public_send(k) : false }.merge(expires_in: share&.expires_in)
    end
  end
end
