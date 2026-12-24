# Ensure support helpers are loaded when running this spec directly
require_relative "../support/auth_helpers"

require 'rails_helper'

RSpec.describe "/devices", type: :request do
  include AuthHelpers

  let(:password) { "Password123" }
  let!(:user) { create(:user, password: password) }
  let!(:other_user) { create(:user, password: password) }
  let!(:admin) { create(:user, :admin, password: password) }

  describe "GET /devices (index)" do
    before do
      create_list(:device, 3, user: user, name: "UserDevice", status: "active", last_active_at: 2.hours.ago)
      create_list(:device, 2, user: user, name: "OldDevice", status: "inactive", last_active_at: 3.days.ago)
      create_list(:device, 4, user: other_user, name: "OtherDevice", status: "active", last_active_at: 30.minutes.ago)
    end

    it "forbids regular user (admin only)" do
      signed = sign_in_user(user, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])
      get "/devices", headers: headers
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end

    it "returns all filtered devices for admin with user_id and last_active range + sorting" do
      signed = sign_in_user(admin, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      from = 1.hour.ago.iso8601
      to   = Time.current.iso8601
      get devices_url, headers: headers, params: {
        user_id: other_user.id,
        status: "active",
        last_active_from: from,
        last_active_to: to,
        sort_by: "last_active_at",
        sort_dir: "asc"
      }
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      expect(data.all? { |d| d["user_id"] == other_user.id }).to be true
      times = data.map { |d| Time.parse(d["last_active_at"]) }
      expect(times).to eq(times.sort) # asc order
    end

    it "falls back to created_at sorting when invalid sort_by provided" do
      signed = sign_in_user(admin, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])
      get devices_url, headers: headers, params: { sort_by: "___bad___", sort_dir: "asc", per_page: 5 }
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      created = data.map { |d| Time.parse(d["created_at"]) }
      expect(created).to eq(created.sort) # asc fallback
    end

    it "returns unauthorized for unauthenticated requests" do
      get devices_url, as: :json
      expect(response).to have_http_status(:unauthorized)
      expect_error_envelope(code: "unauthorized")
    end
  end

  describe "GET /devices/me" do
    before do
      create_list(:device, 2, user: user, name: "Mine", status: "active", last_active_at: 10.minutes.ago)
      shared_device = create(:device, user: other_user, name: "SharedX", status: "active", last_active_at: 5.minutes.ago)
      create(:device_share, device: shared_device, user: user) # shared to current user
    end

    it "lists a shared device until the share expires" do
      signed = sign_in_user(user)
      names = lambda do
        get "/devices/me", headers: auth_headers(signed[:access_token], signed[:refresh_token])
        expect_success_envelope.map { |d| d["name"] }
      end
      expect(names.call).to include("SharedX")

      DeviceShare.update_all(expires_at: 1.minute.ago)
      expect(names.call).to eq([ "Mine", "Mine" ])
    end

    it "filters by owner=me" do
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])
      get devices_me_url, headers: headers, params: { owner: "me" }
      data = expect_success_envelope
      expect(data.length).to eq(2)
      expect(data.all? { |d| d["user_id"] == user.id }).to be true
    end

    it "filters by owner=shared" do
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])
      get devices_me_url, headers: headers, params: { owner: "shared" }
      data = expect_success_envelope
      expect(data.length).to eq(1)
      expect(data.all? { |d| d["user_id"] == other_user.id }).to be true
    end

    it "returns both when owner omitted and supports name + last_active range + sorting" do
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])
      from = 15.minutes.ago.iso8601
      to   = Time.current.iso8601
      get devices_me_url, headers: headers, params: {
        name: "x", # matches SharedX
        last_active_from: from,
        last_active_to: to,
        sort_by: "name",
        sort_dir: "asc"
      }
      data = expect_success_envelope
      names = data.map { |d| d["name"] }
      expect(names).to eq(names.sort) # asc by name
      expect(names).to include("SharedX")
    end

    it "requires authentication" do
      get devices_me_url, as: :json
      expect(response).to have_http_status(:unauthorized)
      expect_error_envelope(code: "unauthorized")
    end
  end

  describe "GET /devices/:id (show)" do
    let!(:device) { create(:device, user: user, name: "Visible") }
    let!(:other_device) { create(:device, user: other_user) }

    it "allows owner to view device" do
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      get device_url(device), headers: headers, as: :json
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      expect(data["id"]).to eq(device.id)
      expect(data["user"]).to include("id" => user.id, "username" => user.username, "email" => user.email, "role" => user.role)
    end

    it "allows admin to view any device" do
      signed = sign_in_user(admin)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      get device_url(other_device), headers: headers, as: :json
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      expect(data["id"]).to eq(other_device.id)
      expect(data["user"]).to include("id" => other_user.id, "username" => other_user.username, "email" => other_user.email, "role" => other_user.role)
    end

    it "returns forbidden for non-owner non-admin" do
      signed = sign_in_user(other_user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      get device_url(device), headers: headers, as: :json
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end

    it "returns not_found for missing device" do
      signed = sign_in_user(admin)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      get device_url(id: 0), headers: headers, as: :json
      expect(response).to have_http_status(:not_found)
      expect_error_envelope(code: "not_found")
    end
  end

  describe "POST /devices (create)" do
    it "allows signed-in user to create device for themselves" do
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      expect {
        post devices_url, headers: headers, params: { device: { name: "New Device", status: "active" } }, as: :json
      }.to change(Device, :count).by(1)

      expect(response).to have_http_status(:created)
      data = expect_success_envelope
      expect(data["user"]["id"]).to eq(user.id)
      expect(data["name"]).to eq("New Device")
    end

    it "allows admin to create device for another user using user_id" do
      signed = sign_in_user(admin)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      expect {
        post devices_url, headers: headers, params: { device: { name: "Admin Created", user_id: other_user.id } }, as: :json
      }.to change(Device, :count).by(1)

      expect(response).to have_http_status(:created)
      data = expect_success_envelope
      expect(data["user"]["id"]).to eq(other_user.id)
    end

    it "returns 422 for invalid params" do
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      post devices_url, headers: headers, params: { device: { name: "" } }, as: :json
      expect(response).to have_http_status(:unprocessable_entity)
      error = expect_error_envelope(code: "validation_failed")
      expect(error["details"]).to have_key("name")
    end

    it "requires authentication" do
      post devices_url, params: { device: { name: "NoAuth" } }, as: :json
      expect(response).to have_http_status(:unauthorized)
      expect_error_envelope(code: "unauthorized")
    end
  end

  describe "PATCH /devices/:id (update)" do
    let!(:device) { create(:device, user: user, name: "Updatable", status: "active") }

    it "allows owner to update device" do
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      patch device_url(device), headers: headers, params: { device: { name: "Updated", status: "inactive" } }, as: :json
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      device.reload
      expect(device.name).to eq("Updated")
      expect(device.status).to eq("inactive")
      expect(data["user"]).to include("id" => user.id)
    end

    it "allows admin to update any device" do
      signed = sign_in_user(admin)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      patch device_url(device), headers: headers, params: { device: { name: "AdminUpdated" } }, as: :json
      expect(response).to have_http_status(:ok)
      device.reload
      expect(device.name).to eq("AdminUpdated")
    end

    it "forbids non-owner non-admin from updating" do
      signed = sign_in_user(other_user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      patch device_url(device), headers: headers, params: { device: { name: "X" } }, as: :json
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end

    it "returns 422 for invalid update params" do
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      patch device_url(device), headers: headers, params: { device: { name: "" } }, as: :json
      expect(response).to have_http_status(:unprocessable_entity)
      error = expect_error_envelope(code: "validation_failed")
      expect(error["details"]).to have_key("name")
    end
  end

  describe "DELETE /devices/:id (destroy)" do
    let!(:device) { create(:device, user: user) }

    it "allows owner to delete device" do
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      expect {
        delete device_url(device), headers: headers, as: :json
      }.to change(Device, :count).by(-1)
      expect(response).to have_http_status(:no_content)
    end

    it "allows admin to delete any device" do
      device2 = create(:device, user: other_user)
      signed = sign_in_user(admin)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      expect {
        delete device_url(device2), headers: headers, as: :json
      }.to change(Device, :count).by(-1)
      expect(response).to have_http_status(:no_content)
    end

    it "forbids non-owner non-admin from deleting" do
      device3 = create(:device, user: other_user)
      signed = sign_in_user(user)
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      expect {
        delete device_url(device3), headers: headers, as: :json
      }.to_not change(Device, :count)
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end

    it "requires authentication" do
      delete device_url(device), as: :json
      expect(response).to have_http_status(:unauthorized)
      expect_error_envelope(code: "unauthorized")
    end
  end

  # Plan limit enforcement

  describe "POST /devices — device cap enforcement" do
    let!(:free_user) { create(:user, password: password) }

    before do
      # Pre-populate 2 devices so the user is at the Free limit (device_limit = 2)
      create_list(:device, 2, user: free_user)
    end

    context "Free user at device limit" do
      before do
        signed = sign_in_user(free_user, client_type: "web")
        headers = auth_headers(signed[:access_token], signed[:refresh_token])
        post devices_url, params: { device: { name: "ExtraDevice" } }, headers: headers, as: :json
      end

      it "returns 402 Payment Required" do
        expect(response).to have_http_status(:payment_required)
      end

      it "sets error code to plan_limit_reached" do
        error = expect_error_envelope(code: "plan_limit_reached")
        expect(error["code"]).to eq("plan_limit_reached")
      end

      it "sets limit_name to device_limit" do
        error = expect_error_envelope
        expect(error["details"]["limit_name"]).to eq("device_limit")
      end

      it "sets limit to 2 (Free tier cap)" do
        error = expect_error_envelope
        expect(error["details"]["limit"]).to eq(2)
      end

      it "sets current to 2" do
        error = expect_error_envelope
        expect(error["details"]["current"]).to eq(2)
      end

      it "includes plan_name" do
        error = expect_error_envelope
        expect(error["details"]["plan_name"]).to eq("free")
      end

      it "omits reset_at (count limit, not AI daily)" do
        error = expect_error_envelope
        expect(error["details"]).not_to have_key("reset_at")
      end

      it "does not create an extra device" do
        expect(free_user.devices.count).to eq(2)
      end
    end
  end

  describe "POST /devices — admin-owner semantics" do
    let!(:free_client) { create(:user, password: password) }

    before do
      # Pre-populate 2 devices for the free_client so they are at their limit
      create_list(:device, 2, user: free_client)
    end

    it "admin creating a 3rd device for a Free client at limit returns 402" do
      signed = sign_in_user(admin, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      post devices_url,
           params: { device: { name: "AdminForClient", user_id: free_client.id } },
           headers: headers, as: :json

      expect(response).to have_http_status(:payment_required)
      error = expect_error_envelope(code: "plan_limit_reached")
      expect(error["details"]["limit_name"]).to eq("device_limit")
      # The limit is the client's, not the admin's
      expect(error["details"]["limit"]).to eq(2)
    end

    it "admin creating their OWN additional device succeeds (unlimited)" do
      # Admin already has 0 devices; admins have unlimited entitlements
      signed = sign_in_user(admin, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      post devices_url,
           params: { device: { name: "AdminOwnDevice" } },
           headers: headers, as: :json

      expect(response).to have_http_status(:created)
    end

    it "admin can keep creating their own devices beyond Free cap" do
      # Create 3 devices for the admin (beyond Free limit of 2)
      create_list(:device, 2, user: admin)
      signed = sign_in_user(admin, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      post devices_url,
           params: { device: { name: "Admin3rdDevice" } },
           headers: headers, as: :json

      expect(response).to have_http_status(:created)
    end
  end

  describe "POST /devices — grandfathering" do
    # A user who had 5 devices before a downgrade to Free still has them (grandfathered).
    # Only registering NEW devices is blocked; existing ones remain fully controllable.
    let!(:free_user_over_limit) { create(:user, password: password) }

    before do
      # Simulate post-downgrade: 5 devices inserted bypassing the gate
      create_list(:device, 5, user: free_user_over_limit)
    end

    it "GET /devices/:id still works for an existing device (grandfathering)" do
      existing = free_user_over_limit.devices.first
      signed = sign_in_user(free_user_over_limit, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      get device_url(existing), headers: headers, as: :json
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      expect(data["id"]).to eq(existing.id)
    end

    it "PATCH /devices/:id still works for an existing device (grandfathering)" do
      existing = free_user_over_limit.devices.first
      signed = sign_in_user(free_user_over_limit, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      patch device_url(existing), headers: headers, params: { device: { name: "Renamed" } }, as: :json
      expect(response).to have_http_status(:ok)
    end

    it "POST /devices returns 402 when already over limit (no new registration)" do
      signed = sign_in_user(free_user_over_limit, client_type: "web")
      headers = auth_headers(signed[:access_token], signed[:refresh_token])

      post devices_url, params: { device: { name: "NewDevice" } }, headers: headers, as: :json
      expect(response).to have_http_status(:payment_required)
      error = expect_error_envelope(code: "plan_limit_reached")
      expect(error["details"]["limit_name"]).to eq("device_limit")
      # current reflects actual count (5), limit reflects the cap (2)
      expect(error["details"]["current"]).to eq(5)
      expect(error["details"]["limit"]).to eq(2)
    end
  end

  describe "POST /devices — race-safety via advisory lock" do
    # Lightweight concurrency test: N threads each POST /devices for a Free user
    # with 1 existing device (limit = 2). Only one extra device should succeed;
    # the rest should get 402.
    #
    # If the advisory lock is working, the final count must equal exactly 2.
    let!(:free_user) { create(:user, password: password) }

    before { create(:device, user: free_user) }

    it "concurrent creates never exceed device_limit (final count == 2)" do
      n = 5
      tokens = Array.new(n) do
        signed = sign_in_user(free_user, client_type: "web")
        auth_headers(signed[:access_token], signed[:refresh_token])
      end

      results = []
      mutex = Mutex.new

      threads = tokens.map do |headers|
        Thread.new do
          # Each thread uses its own Rails integration session
          response_status = nil
          app = Rails.application
          session = ActionDispatch::Integration::Session.new(app)
          session.post(
            devices_url,
            params: { device: { name: "RaceDevice #{SecureRandom.hex(4)}" } }.to_json,
            headers: headers.merge("Content-Type" => "application/json", "Accept" => "application/json")
          )
          response_status = session.response.status
          mutex.synchronize { results << response_status }
        end
      end
      threads.each(&:join)

      free_user.reload
      expect(free_user.devices.count).to eq(2)
      successes = results.count { |s| s == 201 }
      conflicts = results.count { |s| s == 402 }
      expect(successes).to eq(1)
      expect(conflicts).to eq(4)
    end
  end
end
