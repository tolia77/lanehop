# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

# Phase 23 / AI-08: per-user 10 req/min throttle on POST /scenarios/drafts.
#
# Asserts middleware-layer short-circuit behavior — the controller does NOT yet
# exist (Plan 23-06 ships it). Until the controller exists, the 1st-10th calls
# fall through Rack::Attack and hit Rails' routing layer, which returns 404 /
# 500 / 401 (depending on routing state). The contract for THIS spec is purely:
# requests 1..10 are NOT 429, request 11 IS 429 with Retry-After + JSON body.
RSpec.describe "Rack::Attack throttle on POST /scenarios/drafts", type: :request do
  include AuthHelpers
  include ActiveSupport::Testing::TimeHelpers

  around(:each) do |example|
    # Swap rack-attack's cache to a fresh in-memory store so request counters
    # do not leak between examples. The default cache is Rails.cache (Solid
    # Cache in this app), which would persist across examples within a run.
    prev_store          = Rack::Attack.cache.store
    prev_enabled        = Rack::Attack.enabled
    Rack::Attack.cache.store = ActiveSupport::Cache::MemoryStore.new
    Rack::Attack.enabled = true
    # Freeze time for the whole example so the 11-request burst always lands in a
    # single 60s throttle window. Rack::Attack buckets counters by
    # (Time.now.to_i / period); under full-suite load the burst could otherwise
    # straddle a window boundary, reset the counter, and the 11th never trips 429.
    # This makes the throttle assertions deterministic regardless of machine speed
    # or random spec ordering (config.order = :random).
    freeze_time { example.run }
  ensure
    Rack::Attack.cache.store = prev_store
    Rack::Attack.enabled     = prev_enabled
  end

  # This spec only exercises the throttle middleware, but the requests that fall
  # through (1..10) reach the real DraftsController, which calls OpenRouter. Stub
  # it so no spec hits the network: real calls made each request ~5s, which both
  # slowed the suite and pushed the 11-request burst past the 60s throttle window,
  # intermittently resetting the counter so the 429 never fired.
  before do
    allow_any_instance_of(OpenRouterClient).to receive(:complete_json).and_return(
      content: {
        "name"          => "Throttle probe",
        "description"   => "noop",
        "command_steps" => [
          { "binary" => "ls", "args" => ["-la"], "cwd" => "/tmp", "description" => "list" }
        ]
      },
      usage: { "prompt_tokens" => 1, "completion_tokens" => 1, "total_tokens" => 2 }
    )
  end

  let(:user_a) { create(:user) }
  let(:user_b) { create(:user) }

  def token_for(user)
    sign_in_user(user, client_type: "web")[:access_token]
  end

  def headers_for(token)
    { "Authorization" => "Bearer #{token}" }
  end

  def post_draft(headers)
    post "/scenarios/drafts", headers: headers, params: { prompt: "ping" }
  end

  it "allows the first 10 requests within 60s (any status except 429)" do
    token = token_for(user_a)
    h     = headers_for(token)

    10.times do |i|
      post_draft(h)
      expect(response.status).not_to eq(429), "request ##{i + 1} should not be throttled, was #{response.status}"
    end
  end

  it "returns 429 with Retry-After header on the 11th same-user request inside 60s" do
    token = token_for(user_a)
    h     = headers_for(token)

    10.times { post_draft(h) }

    post_draft(h)

    expect(response.status).to eq(429)
    expect(response.headers["Retry-After"]).to be_present
    expect(response.headers["Retry-After"].to_i).to be > 0
  end

  it "renders JSON {error: 'rate_limited'} on the 429 response" do
    token = token_for(user_a)
    h     = headers_for(token)

    10.times { post_draft(h) }
    post_draft(h)

    expect(response.status).to eq(429)
    body = JSON.parse(response.body)
    expect(body["error"]).to eq("rate_limited")
    expect(body["retry_after"]).to be_a(Integer)
    expect(body["retry_after"]).to be > 0
  end

  it "does NOT throttle a 12th request from a different user (per-user keying)" do
    token_a = token_for(user_a)
    token_b = token_for(user_b)

    10.times { post_draft(headers_for(token_a)) }

    # Burn user A's budget — proves user A is now throttled.
    post_draft(headers_for(token_a))
    expect(response.status).to eq(429)

    # User B has its own budget; the 12th call overall (1st for user B) is allowed.
    post_draft(headers_for(token_b))
    expect(response.status).not_to eq(429)
  end

  it "falls back to IP keying when the Authorization header is absent (T-23-03 / T-23-04)" do
    # 10 unauthenticated requests share an IP-keyed budget; the 11th is throttled.
    10.times { post "/scenarios/drafts", params: { prompt: "ping" } }
    post "/scenarios/drafts", params: { prompt: "ping" }

    expect(response.status).to eq(429)
    expect(response.headers["Retry-After"]).to be_present
    expect(response.headers["Retry-After"].to_i).to be > 0
    body = JSON.parse(response.body)
    expect(body["error"]).to eq("rate_limited")
    expect(body["retry_after"]).to be_a(Integer)
    expect(body["retry_after"]).to be > 0
  end
end
