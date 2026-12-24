# frozen_string_literal: true

require "rails_helper"

# A device that was cut off asks what its guest may do now.
RSpec.describe CommandChannel, type: :channel do
  let(:owner) { create(:user) }
  let(:guest) { create(:user) }
  let(:device) { create(:device, user: owner) }
  let(:permissions) { create(:permissions_group, user: owner, see_screen: true, access_mouse: true, access_keyboard: true) }
  let!(:share) { create(:device_share, user: guest, device:, permissions_group: permissions) }
  let(:sent) { [] }

  before do
    stub_connection current_user: owner, client_type: "desktop", current_device: device
    subscribe
    allow(ActionCable.server).to receive(:broadcast) { |stream, message| sent << [ stream, message ] }
  end

  def ask(payload = { "viewer_id" => guest.id })
    sent.clear
    perform :receive, { "command" => "permissions.request", "payload" => payload }
  end

  def keyboard_answers = sent.map { |_, message| message[:payload][:permissions][:access_keyboard] }

  it "answers on the device's stream only, with the usual update" do
    ask

    expect(sent).to match([ [ "device_#{device.id}", {
      command: "permissions.update",
      payload: { recipient_user_id: guest.id, permissions: include(see_screen: true, access_keyboard: true) }
    } ] ])
  end

  it "answers what counts now, also when nothing is left" do
    permissions.update!(access_keyboard: false)
    ask
    expect(sent.last.last[:payload][:permissions]).to include(see_screen: true, access_mouse: true, access_keyboard: false)

    share.destroy!
    ask
    expect(sent.last.last[:payload]).to include(recipient_user_id: guest.id,
      permissions: include(see_screen: false, access_mouse: false))
  end

  it "answers nothing for the owner or without a viewer" do
    [ { "viewer_id" => owner.id }, { "viewer_id" => nil }, { "viewer_id" => "" }, { "viewer_id" => 5 }, {}, nil, "x" ]
      .each do |payload|
        ask(payload)
        expect(sent).to be_empty, payload.inspect
      end
  end

  it "ends with the newer permissions when they change while it answers" do
    allow(ActionCable.server).to receive(:broadcast) do |stream, message|
      # Not through the model, which would announce it: only the second reading can notice.
      PermissionsGroup.where(id: permissions.id).update_all(access_keyboard: false) if sent.empty?
      sent << [ stream, message ]
    end
    ask

    expect(keyboard_answers).to eq([ true, false ])
  end

  it "notices a change by another process, which leaves the query cache as it is" do
    allow(ActionCable.server).to receive(:broadcast) do |stream, message|
      if sent.empty?
        # Straight to the database, so that Rails does not clear its cache.
        ActiveRecord::Base.connection.raw_connection
          .exec("UPDATE permissions_groups SET access_keyboard = false WHERE id = '#{permissions.id}'")
      end
      sent << [ stream, message ]
    end
    ActiveRecord::Base.cache { ask }

    expect(keyboard_answers).to eq([ true, false ])
  end

  it "answers once when only the remaining time went on" do
    share.update!(expires_at: 10.minutes.from_now)
    seconds = 600
    allow_any_instance_of(DeviceShare).to receive(:expires_in) { seconds -= 1 }
    ask

    expect(sent.size).to eq(1)
  end
end
