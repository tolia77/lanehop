# frozen_string_literal: true

require "rails_helper"

RSpec.describe "Rails.application.config.filter_parameters" do
  # Snapshot the raw config array at describe-block evaluation time (file
  # load), before any request spec or ActionCable harness triggers
  # Rails.application.env_config, which calls
  # config.filter_parameters.replace(...) to compile the symbols into a
  # single Regexp in-place. Using a load-time dup keeps this spec isolated
  # from that shared-state mutation (mirrors filter_parameter_logging_spec.rb).
  snapshot = Rails.application.config.filter_parameters.dup
  let(:filters) { snapshot }

  it "includes the existing auth-related filters" do
    expect(filters).to include(:passw, :email, :secret, :token, :_key)
  end

  it "includes the four Phase 19 SAFETY-13 additions" do
    expect(filters).to include(:messages, :content, :tool_results, :openrouter_response)
  end

  it "filters a hash with a key containing 'content' to [FILTERED]" do
    pf = ActiveSupport::ParameterFilter.new(filters)
    out = pf.filter("content" => "secret prompt", "user_id" => 1)
    expect(out["content"]).to eq("[FILTERED]")
    expect(out["user_id"]).to eq(1)
  end

  it "filters nested hashes (e.g. payload: {messages: [{content: ...}]})" do
    pf = ActiveSupport::ParameterFilter.new(filters)
    out = pf.filter("payload" => { "messages" => [{ "content" => "leak", "role" => "user" }] })
    expect(out.dig("payload", "messages")).to eq("[FILTERED]")
  end

  it "filters the Phase 31 LiqPay callback fields (:data, :signature) wholesale" do
    pf = ActiveSupport::ParameterFilter.new(filters)
    out = pf.filter("data" => "base64blob", "signature" => "sig", "order_id" => "ok")
    expect(out["data"]).to eq("[FILTERED]")
    expect(out["signature"]).to eq("[FILTERED]")
    expect(out["order_id"]).to eq("ok")
  end

  it "still passes through non-sensitive params" do
    pf = ActiveSupport::ParameterFilter.new(filters)
    out = pf.filter("device_id" => "uuid-123", "model" => "claude-sonnet-4.6")
    expect(out).to eq("device_id" => "uuid-123", "model" => "claude-sonnet-4.6")
  end
end
