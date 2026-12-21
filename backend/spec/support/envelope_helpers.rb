# frozen_string_literal: true

# Helpers for asserting the standard API response envelope in request specs.
module EnvelopeHelpers
  # Parsed JSON body of the last response.
  def json_body
    JSON.parse(response.body)
  end

  # Asserts a success envelope and returns the unwrapped `data`.
  def expect_success_envelope(meta: :any)
    body = json_body
    expect(body).to include("data", "meta", "error")
    expect(body["error"]).to be_nil
    expect(body["meta"]).to be_nil if meta == :none
    expect(body["meta"]).to eq(meta) unless meta == :any || meta == :none
    body["data"]
  end

  # Asserts an error envelope and returns the unwrapped `error`.
  def expect_error_envelope(code: nil)
    body = json_body
    expect(body["data"]).to be_nil
    expect(body["meta"]).to be_nil
    expect(body["error"]).to include("code", "message", "details")
    expect(body["error"]["code"]).to eq(code) if code
    body["error"]
  end
end
