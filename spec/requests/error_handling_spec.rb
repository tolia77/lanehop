# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "Centralized error handling", type: :request do
  include AuthHelpers

  describe "unrescued RecordNotFound" do
    it "returns an enveloped 404" do
      admin = create(:user, role: "admin")
      signed = sign_in_user(admin, client_type: "web")
      get "/users/#{SecureRandom.uuid}",
          headers: auth_headers(signed[:access_token], signed[:refresh_token]), as: :json

      expect(response).to have_http_status(:not_found)
      err = expect_error_envelope(code: "not_found")
      expect(err["message"]).to be_present
    end
  end

  describe "missing required parameter" do
    it "returns an enveloped 400 naming the param" do
      admin = create(:user, role: "admin")
      signed = sign_in_user(admin, client_type: "web")
      post "/users", params: {},
           headers: auth_headers(signed[:access_token], signed[:refresh_token]), as: :json

      expect(response).to have_http_status(:bad_request)
      err = expect_error_envelope(code: "parameter_missing")
      expect(err["details"]).to include("param" => "user")
    end
  end
end
