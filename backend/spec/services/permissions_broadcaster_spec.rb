require "rails_helper"

RSpec.describe PermissionsBroadcaster do
  let(:owner) { create(:user) }
  let(:recipient) { create(:user) }
  let(:device) { create(:device, user: owner) }
  let(:pg) { create(:permissions_group, user: owner, access_clipboard: true) }
  let!(:share) { create(:device_share, user: recipient, device: device, permissions_group: pg) }

  describe ".broadcast_for_group" do
    it "broadcasts a permissions.update envelope to each device the group covers" do
      expect(ActionCable.server).to receive(:broadcast).with(
        "device_#{device.id}",
        hash_including(
          command: "permissions.update",
          payload: hash_including(
            recipient_user_id: recipient.id,
            permissions: hash_including(access_clipboard: true)
          )
        )
      )
      described_class.broadcast_for_group(pg)
    end

    it "is a no-op when the group has no shares (e.g. unused template)" do
      pg2 = create(:permissions_group, user: owner)
      expect(ActionCable.server).not_to receive(:broadcast)
      described_class.broadcast_for_group(pg2)
    end
  end

  describe ".broadcast_revoke_for_share" do
    let(:pg2) { create(:permissions_group, user: owner, see_screen: true, access_clipboard: true) }
    let!(:share2) { create(:device_share, user: recipient, device: device, permissions_group: pg2) }

    it "broadcasts an all-false snapshot tagged with the share's recipient" do
      expect(ActionCable.server).to receive(:broadcast).with(
        "device_#{device.id}",
        hash_including(
          command: "permissions.update",
          payload: hash_including(
            recipient_user_id: recipient.id,
            permissions: hash_including(see_screen: false, access_clipboard: false, files_read: false, files_write: false)
          )
        )
      )
      described_class.broadcast_revoke_for_share(share2)
    end
  end
end
