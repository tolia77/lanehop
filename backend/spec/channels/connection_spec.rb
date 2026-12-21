# frozen_string_literal: true

require "rails_helper"
require_relative "../support/auth_helpers"

# Connection test harness notes:
#
# ActionCable connection specs use `connect` (with optional params/headers) and
# `assert_reject_connection`. Identifiers set on the connection object are
# accessible after `connect` via the connection instance.
#
# The auth mechanism used here: `access_token` as a query-string param, because
# ActionCable connection specs give us access to request params directly via the
# `connect` helper and the connection's authorize_connection! calls
# Authentication.authorize_request(... params: request.params).
# extract_param_token does: params[:access_token]&.split(" ")&.last
#
# Factory approach mirrors auth_helpers.rb: create a real Session record so
# Authentication.find_active_session succeeds.

RSpec.describe ApplicationCable::Connection, type: :channel do
  include AuthHelpers
  include ActiveSupport::Testing::TimeHelpers

  # -----------------------------------------------------------------------
  # Helper: mint an access token for an existing session (same logic as
  # AuthHelpers#sign_in_user, pulled out so we can pass an existing session).
  # -----------------------------------------------------------------------
  def mint_access_token(user:, session:)
    payload = {
      sub:         user.id,
      jti:         session.jti,
      session_key: session.session_key,
      exp:         AuthController::ACCESS_EXP_MIN.minutes.from_now.to_i
    }
    JWTUtils.encode_access(payload)
  end

  # -----------------------------------------------------------------------
  # Desktop connections
  # -----------------------------------------------------------------------
  describe "desktop client" do
    let(:user)   { create(:user) }
    let(:device) { create(:device, user: user, status: "inactive") }
    let(:session) do
      create(:session, user: user, client_type: "desktop", device: device)
    end
    let(:token) { mint_access_token(user: user, session: session) }

    it "accepts an authorized desktop connection and sets identifiers" do
      connect "/cable", params: { access_token: token }

      expect(connection.current_user).to eq(user)
      expect(connection.client_type).to eq("desktop")
      expect(connection.current_device).to eq(device)
    end

    it "activates the device on connect (status active, last_active_at set)" do
      freeze_time do
        connect "/cable", params: { access_token: token }

        device.reload
        expect(device.status).to eq("active")
        expect(device.last_active_at).to be_within(1.second).of(Time.current)
      end
    end

    it "deactivates the device on disconnect" do
      connect "/cable", params: { access_token: token }

      disconnect

      device.reload
      expect(device.status).to eq("inactive")
      expect(device.last_active_at).not_to be_nil
    end
  end

  # -----------------------------------------------------------------------
  # Web connections — owner
  # -----------------------------------------------------------------------
  describe "web client — device owner" do
    let(:owner)  { create(:user) }
    let(:device) { create(:device, user: owner) }
    let(:session) do
      create(:session, user: owner, client_type: "web", device: nil)
    end
    let(:token) { mint_access_token(user: owner, session: session) }

    it "accepts the connection and sets target_device" do
      connect "/cable", params: { access_token: token, device_id: device.id }

      expect(connection.current_user).to eq(owner)
      expect(connection.client_type).to eq("web")
      expect(connection.target_device).to eq(device)
    end
  end

  # -----------------------------------------------------------------------
  # Web connections — shared device
  # -----------------------------------------------------------------------
  describe "web client — shared device" do
    let(:owner)       { create(:user) }
    let(:shared_user) { create(:user) }
    let(:device)      { create(:device, user: owner) }
    let(:session) do
      create(:session, user: shared_user, client_type: "web", device: nil)
    end
    let(:token) { mint_access_token(user: shared_user, session: session) }

    before do
      pg = create(:permissions_group, user: owner)
      create(:device_share, user: shared_user, device: device, permissions_group: pg)
    end

    it "accepts the connection for a user with a DeviceShare" do
      connect "/cable", params: { access_token: token, device_id: device.id }

      expect(connection.current_user).to eq(shared_user)
      expect(connection.target_device).to eq(device)
    end
  end

  # -----------------------------------------------------------------------
  # Unauthorized / rejected cases
  # -----------------------------------------------------------------------
  describe "rejected connections" do
    let(:user)   { create(:user) }
    let(:device) { create(:device, user: user) }
    let(:session) do
      create(:session, user: user, client_type: "web", device: nil)
    end
    let(:token) { mint_access_token(user: user, session: session) }

    it "rejects a connection with no token" do
      expect { connect "/cable", params: { device_id: device.id } }
        .to have_rejected_connection
    end

    it "rejects a connection with an invalid/garbage token" do
      expect { connect "/cable", params: { access_token: "invalid.token.here", device_id: device.id } }
        .to have_rejected_connection
    end

    it "rejects a web connection missing device_id" do
      expect { connect "/cable", params: { access_token: token } }
        .to have_rejected_connection
    end

    it "rejects a web connection with a non-existent device_id" do
      expect { connect "/cable", params: { access_token: token, device_id: SecureRandom.uuid } }
        .to have_rejected_connection
    end

    it "rejects a web connection to a device the user neither owns nor is shared" do
      other_device = create(:device, user: create(:user))
      expect { connect "/cable", params: { access_token: token, device_id: other_device.id } }
        .to have_rejected_connection
    end
  end

  # -----------------------------------------------------------------------
  # Web disconnect — clears web presence cache
  # -----------------------------------------------------------------------
  describe "web client disconnect — clears presence cache" do
    let(:memory_cache) { ActiveSupport::Cache::MemoryStore.new }
    let(:owner)  { create(:user) }
    let(:device) { create(:device, user: owner) }
    let(:session) do
      create(:session, user: owner, client_type: "web", device: nil)
    end
    let(:token) { mint_access_token(user: owner, session: session) }

    before do
      allow(Rails).to receive(:cache).and_return(memory_cache)
    end

    it "deletes the web presence cache key on disconnect" do
      connect "/cable", params: { access_token: token, device_id: device.id }

      # Simulate a prior heartbeat having set the key
      Device.mark_web_present(device.id)
      expect(Device.web_present?(device.id)).to be true

      disconnect

      expect(Device.web_present?(device.id)).to be false
    end
  end
end
