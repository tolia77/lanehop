# frozen_string_literal: true

# Pushes a `permissions.update` envelope on `device_<id>` for every share a
# permissions group covers. Owners call this on permissions_group#update and
# device_share#update; the desktop receives the envelope on its existing
# device stream and applies the snapshot to the active peer connection.
#
# Shape mirrors CommandChannel#permission_snapshot_for (Task 4): the 8-key
# snapshot is what the desktop expects. Future desktop versions can rely on
# this envelope to refresh permissions during an active session without
# reconnecting (no `webrtc.offer` re-issue required).
class PermissionsBroadcaster
  KEYS = %i[see_screen access_mouse access_keyboard access_terminal manage_power access_clipboard files_read files_write].freeze

  class << self
    def broadcast_for_group(permissions_group)
      DeviceShare.where(permissions_group_id: permissions_group.id).includes(:device).each do |share|
        broadcast_for_share(share, permissions_group)
      end
    end

    def broadcast_for_share(share, permissions_group = share.permissions_group)
      ActionCable.server.broadcast(
        "device_#{share.device_id}",
        {
          command: "permissions.update",
          payload: {
            recipient_user_id: share.user_id,
            permissions: snapshot(permissions_group)
          }
        }
      )
    end

    def broadcast_revoke_for_share(share)
      ActionCable.server.broadcast(
        "device_#{share.device_id}",
        {
          command: "permissions.update",
          payload: {
            recipient_user_id: share.user_id,
            permissions: KEYS.index_with { false }
          }
        }
      )
    end

    private

    def snapshot(group)
      KEYS.index_with { |k| group ? group.public_send(k) : false }
    end
  end
end
