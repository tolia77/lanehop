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

  describe "unhandled StandardError in production mode" do
    it "returns an enveloped 500 with a generic message and does not leak exception details" do
      admin = create(:user, role: "admin")
      signed = sign_in_user(admin, client_type: "web")

      secret_message = "sensitive internal detail: DB password is hunter2"

      # Simulate production: the rescue_from StandardError branch only renders
      # the generic error (instead of re-raising) when Rails.env.production? is true.
      allow(Rails.env).to receive(:production?).and_return(true)

      # Cause an unhandled StandardError inside a real authenticated controller action.
      allow_any_instance_of(UsersController).to receive(:index).and_raise(
        StandardError, secret_message
      )

      get "/users",
          headers: auth_headers(signed[:access_token], signed[:refresh_token]), as: :json

      expect(response).to have_http_status(:internal_server_error)
      err = expect_error_envelope(code: "internal_error")
      expect(err["message"]).to be_present
      # The response must NOT leak the original exception message or any backtrace
      expect(response.body).not_to include(secret_message)
      expect(err["message"]).not_to include(secret_message)
    end
  end
end
