# frozen_string_literal: true

require "rails_helper"

RSpec.describe Scenario, ".visible_to" do
  # Fixture topology:
  #   owner      — owns `owner_device`, owns scenarios below
  #   recipient  — has a DeviceShare to `owner_device`
  #   stranger   — no shares, no ownership; non-admin
  #   admin_user — admin role; should see everything
  #
  # Scenarios:
  #   private_unshared        — owner-only, is_shared=false, no pin
  #   private_shared_unpinned — is_shared=true, pinned_device_id=nil (SHARE-02 — unpinned never visible to non-owners)
  #   shared_pinned_to_owner  — is_shared=true, pinned to owner_device (recipient SHOULD see)
  #   private_pinned_not_shared — is_shared=false, pinned to owner_device (recipient should NOT see)
  #
  # Recipient also has their own scenario `recipient_private` to confirm
  # scope returns the union, not just the shared bucket.

  def step_attrs(overrides = {})
    { binary: "ls", args: [ "-la" ], cwd: "/tmp" }.merge(overrides)
  end

  let!(:owner)        { create(:user) }
  let!(:recipient)    { create(:user) }
  let!(:stranger)     { create(:user) }
  let!(:admin_user)   { create(:user, :admin) }

  let!(:owner_device) { create(:device, user: owner) }
  let!(:other_device) { create(:device, user: owner) }

  let!(:_share) { create(:device_share, device: owner_device, user: recipient) }

  let!(:private_unshared) do
    Scenario.create!(
      user: owner, name: "private-unshared",
      is_shared: false, pinned_device_id: nil,
      command_steps: [ step_attrs ]
    )
  end

  let!(:private_shared_unpinned) do
    # SHARE-02: an unpinned scenario is never visible to a non-owner regardless of is_shared.
    Scenario.create!(
      user: owner, name: "shared-unpinned",
      is_shared: true, pinned_device_id: nil,
      command_steps: [ step_attrs ]
    )
  end

  let!(:shared_pinned_to_owner_device) do
    Scenario.create!(
      user: owner, name: "shared-pinned",
      is_shared: true, pinned_device_id: owner_device.id,
      command_steps: [ step_attrs ]
    )
  end

  let!(:private_pinned_not_shared) do
    Scenario.create!(
      user: owner, name: "pinned-not-shared",
      is_shared: false, pinned_device_id: owner_device.id,
      command_steps: [ step_attrs ]
    )
  end

  let!(:shared_pinned_to_other_device) do
    # is_shared=true but pinned to a device the recipient has NO share for.
    Scenario.create!(
      user: owner, name: "shared-other-device",
      is_shared: true, pinned_device_id: other_device.id,
      command_steps: [ step_attrs ]
    )
  end

  let!(:recipient_private) do
    Scenario.create!(
      user: recipient, name: "recipient-private",
      is_shared: false, pinned_device_id: nil,
      command_steps: [ step_attrs ]
    )
  end

  def visible_ids(user)
    Scenario.visible_to(user).pluck(:id)
  end

  describe "owner perspective" do
    it "owner sees their own unshared scenarios" do
      expect(visible_ids(owner)).to include(private_unshared.id)
    end

    it "owner sees their own shared+pinned scenarios" do
      expect(visible_ids(owner)).to include(shared_pinned_to_owner_device.id)
    end

    it "owner does NOT see other users' unshared scenarios" do
      expect(visible_ids(owner)).not_to include(recipient_private.id)
    end

    it "owner does NOT see other users' shared scenarios when they have no DeviceShare to the pinned_device" do
      # recipient has a private scenario; let's also stage one owned by recipient,
      # shared and pinned to a device the owner does not share into.
      recipient_device = create(:device, user: recipient)
      foreign_shared = Scenario.create!(
        user: recipient, name: "foreign-shared",
        is_shared: true, pinned_device_id: recipient_device.id,
        command_steps: [ step_attrs ]
      )
      expect(visible_ids(owner)).not_to include(foreign_shared.id)
    end
  end

  describe "recipient perspective (DeviceShare to owner_device)" do
    it "recipient sees is_shared=true AND pinned_device_id scenarios pinned to that device" do
      expect(visible_ids(recipient)).to include(shared_pinned_to_owner_device.id)
    end

    it "recipient does NOT see is_shared=false scenarios pinned to that device" do
      expect(visible_ids(recipient)).not_to include(private_pinned_not_shared.id)
    end

    it "recipient does NOT see is_shared=true AND pinned_device_id IS NULL (SHARE-02 — unpinned never visible to non-owners)" do
      expect(visible_ids(recipient)).not_to include(private_shared_unpinned.id)
    end

    it "recipient does NOT see scenarios pinned to a device they have no share for" do
      expect(visible_ids(recipient)).not_to include(shared_pinned_to_other_device.id)
    end

    it "recipient still sees their own private scenarios (union of owner + share buckets)" do
      expect(visible_ids(recipient)).to include(recipient_private.id)
    end
  end

  describe "stranger perspective (no shares, no ownership)" do
    it "stranger sees no scenarios from owner regardless of share/pin combinations" do
      strangers_view = visible_ids(stranger)
      expect(strangers_view).not_to include(
        private_unshared.id,
        private_shared_unpinned.id,
        shared_pinned_to_owner_device.id,
        private_pinned_not_shared.id,
        shared_pinned_to_other_device.id,
        recipient_private.id
      )
    end
  end

  describe "admin perspective" do
    it "admin sees all scenarios regardless of is_shared / pinned_device_id" do
      admin_view = visible_ids(admin_user)
      expect(admin_view).to include(
        private_unshared.id,
        private_shared_unpinned.id,
        shared_pinned_to_owner_device.id,
        private_pinned_not_shared.id,
        shared_pinned_to_other_device.id,
        recipient_private.id
      )
    end
  end

  describe "nil user" do
    it "nil user returns empty Scenario.none" do
      expect(Scenario.visible_to(nil)).to eq(Scenario.none)
      expect(Scenario.visible_to(nil).to_a).to be_empty
    end
  end

  describe "composability" do
    it "composes with other AR query methods (e.g. find_by name)" do
      hit = Scenario.visible_to(recipient).find_by(name: "shared-pinned")
      expect(hit).to eq(shared_pinned_to_owner_device)

      miss = Scenario.visible_to(recipient).find_by(name: "private-unshared")
      expect(miss).to be_nil
    end
  end
end
