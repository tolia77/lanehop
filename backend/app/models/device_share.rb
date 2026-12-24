class DeviceShare < ApplicationRecord
  belongs_to :device
  belongs_to :user
  belongs_to :permissions_group

  accepts_nested_attributes_for :permissions_group

  # An expired share gives nothing. Every check of a guest's access has to start here.
  scope :current, -> { where("device_shares.expires_at IS NULL OR device_shares.expires_at > ?", Time.current) }

  # The device ends or limits a running session itself, so it has to hear of every
  # change, also when a share goes away together with its guest's account.
  after_commit :announce

  # The share that decides what a guest may do, or nil. With several for the same
  # device, it is the one that was saved last. `status` has no meaning for access:
  # nothing sets it, and only `expires_at` and removing a share end it.
  def self.granting(user_id:, device_id:)
    current.includes(:permissions_group).order(updated_at: :desc).find_by(user_id:, device_id:)
  end

  # Whole seconds until the share expires, nil without a date.
  def expires_in
    [ (expires_at - Time.current).floor, 0 ].max if expires_at
  end

  private

  def announce
    [ user_id_previously_was, user_id ].compact.uniq.each do |id|
      PermissionsBroadcaster.broadcast_to(user_id: id, device_id:)
    end
  end
end
