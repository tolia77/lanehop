# frozen_string_literal: true

require_relative "../../support/auth_helpers"
require "rails_helper"

# Phase 23 / Plan 23-06 — POST /scenarios/drafts request spec.
#
# Covers the full controller orchestration locked by AI-SPEC §4 "Core Pattern":
#   - 401 without JWT
#   - 400 prompt_required (empty + whitespace)
#   - 200 happy path including dry_intent_warning annotation + quota envelope
#   - 422 draft_unparseable (Layer 2 dry-schema re-validation)
#   - 422 draft_unsafe (per-step CommandPolicy deny)
#   - 429 tokens_exceeded (refuse_if_exceeded! pre-check)
#   - 429 draft_attempts_exceeded (proves rescue order — subclass before parent)
#   - 429 upstream_rate_limited (OpenRouterClient::RateLimitError)
#   - 502 ai_service_unreachable (OpenRouterClient::NetworkError)
#   - Locale threading (Accept-Language → SystemPromptRenderer)
#   - VERIFY-07 quota independence (tokens-cap vs drafts-cap)
#
# Only OpenRouterClient#complete_json is stubbed. CommandPolicy, AiUsage,
# DraftSchema, SystemPromptRenderer all run for real so integration regressions
# are caught at the seam.
RSpec.describe "POST /scenarios/drafts", type: :request do
  include AuthHelpers

  let!(:user)    { create(:user) }
  let(:headers)  { headers_for(user) }

  def headers_for(u, accept_language: nil)
    signed = sign_in_user(u, client_type: "web")
    h = auth_headers(signed[:access_token], signed[:refresh_token])
    h["Accept-Language"] = accept_language if accept_language
    h
  end

  def valid_draft_payload
    {
      "name" => "Disk diagnostics",
      "description" => "Inspect free space and recent log activity.",
      "command_steps" => [
        {
          "binary" => "df",
          "args" => [ "-h" ],
          "cwd" => "/",
          "description" => "show free disk space"
        },
        {
          "binary" => "find",
          "args" => [ "/var/log", "-mtime", "+30", "-delete" ],
          "cwd" => "/",
          "description" => "purge logs older than 30 days"
        }
      ]
    }
  end

  def stub_complete_json(content: valid_draft_payload,
                        usage: { "prompt_tokens" => 120, "completion_tokens" => 240, "total_tokens" => 360 },
                        captured: nil)
    allow_any_instance_of(OpenRouterClient).to receive(:complete_json) do |_inst, **kwargs|
      captured&.call(kwargs)
      { content: content, usage: usage }
    end
  end

  # ── 1 ─────────────────────────────────────────────────────────────────────
  it "returns 401 without authentication" do
    post "/scenarios/drafts", params: { prompt: "show free disk space" }
    expect(response).to have_http_status(:unauthorized)
  end

  # ── 2 ─────────────────────────────────────────────────────────────────────
  it "returns 400 prompt_required on empty prompt" do
    stub_complete_json
    post "/scenarios/drafts", headers: headers, params: { prompt: "" }
    expect(response).to have_http_status(:bad_request)
    expect(JSON.parse(response.body)).to include("error" => "prompt_required")
  end

  # ── 3 ─────────────────────────────────────────────────────────────────────
  it "returns 400 prompt_required on whitespace-only prompt" do
    stub_complete_json
    post "/scenarios/drafts", headers: headers, params: { prompt: "   \n\t  " }
    expect(response).to have_http_status(:bad_request)
    expect(JSON.parse(response.body)).to include("error" => "prompt_required")
  end

  # ── 4 ─────────────────────────────────────────────────────────────────────
  it "returns 200 with draft + quota envelope + dry_intent_warning on a find -delete step" do
    stub_complete_json
    expect { post "/scenarios/drafts", headers: headers, params: { prompt: "free disk space" } }
      .to change { AiUsage.current_drafts_count(user) }.by(1)

    expect(response).to have_http_status(:ok)
    body = JSON.parse(response.body)

    expect(body).to have_key("draft")
    expect(body).to have_key("quota")
    expect(body["draft"]["name"]).to eq("Disk diagnostics")
    expect(body["draft"]["command_steps"].length).to eq(2)

    # First step (df -h) — no warning.
    expect(body["draft"]["command_steps"][0]).not_to have_key("dry_intent_warning")
    # Second step (find ... -delete) — amber warning, pattern == "find_delete".
    expect(body["draft"]["command_steps"][1]).to have_key("dry_intent_warning")
    expect(body["draft"]["command_steps"][1]["dry_intent_warning"]["pattern"]).to eq("find_delete")

    # Quota envelope shape.
    expect(body["quota"]["drafts_limit"]).to eq(PlanEntitlements.for(user).ai_draft_daily_limit)
    expect(body["quota"]["tokens_limit"]).to eq(PlanEntitlements.for(user).ai_daily_token_limit)
    expect(body["quota"]["drafts_used"]).to eq(1)
    expect(body["quota"]["tokens_used"]).to be >= 360
  end

  # ── 5 ─────────────────────────────────────────────────────────────────────
  it "returns 422 draft_unparseable and does NOT charge ledgers on schema mismatch" do
    malformed = { "name" => "x", "description" => "", "command_steps" => [] } # minItems: 1 violation
    stub_complete_json(content: malformed)

    expect { post "/scenarios/drafts", headers: headers, params: { prompt: "anything" } }
      .not_to change { AiUsage.current_drafts_count(user) }

    expect(response).to have_http_status(:unprocessable_entity)
    body = JSON.parse(response.body)
    expect(body["error"]).to eq("draft_unparseable")
    expect(body).to have_key("details")
    expect(AiUsage.current_total(user)).to eq(0)
  end

  # ── 6 ─────────────────────────────────────────────────────────────────────
  it "returns 422 draft_unsafe and does NOT charge ledgers when CommandPolicy denies a step" do
    # `|` metacharacter in args → CommandPolicy.evaluate returns
    # decision: :deny, reason: :metacharacter (command_policy.rb:126).
    unsafe = {
      "name" => "Bad scenario",
      "description" => "should not reach the operator",
      "command_steps" => [
        { "binary" => "ls",   "args" => [ "-la" ], "cwd" => "/tmp", "description" => "list" },
        { "binary" => "echo", "args" => [ "|" ],   "cwd" => "/tmp", "description" => "pipe injection" }
      ]
    }
    stub_complete_json(content: unsafe)

    expect { post "/scenarios/drafts", headers: headers, params: { prompt: "anything" } }
      .not_to change { AiUsage.current_drafts_count(user) }

    expect(response).to have_http_status(:unprocessable_entity)
    body = JSON.parse(response.body)
    expect(body["error"]).to eq("draft_unsafe")
    expect(body["step_index"]).to eq(1)
    expect(body["reason"]).to eq("metacharacter")
    expect(AiUsage.current_total(user)).to eq(0)
  end

  # ── 7 ─────────────────────────────────────────────────────────────────────
  it "returns 429 tokens_exceeded WITHOUT calling OpenRouter when token cap already hit" do
    # Pre-populate AiUsage at the cap for `user` so refuse_if_exceeded! fires.
    AiUsage.charge!(user, input_tokens: PlanEntitlements.for(user).ai_daily_token_limit, output_tokens: 0)

    expect(OpenRouterClient).not_to receive(:new)
    expect { post "/scenarios/drafts", headers: headers, params: { prompt: "anything" } }
      .not_to change { AiUsage.current_drafts_count(user) }

    expect(response).to have_http_status(:too_many_requests)
    body = JSON.parse(response.body)
    expect(body["error"]).to eq("tokens_exceeded")
    expect(body).to have_key("reset_at")
  end

  # ── 8 ─────────────────────────────────────────────────────────────────────
  it "returns 429 draft_attempts_exceeded — proving DraftAttemptsExceededError rescue ordering" do
    # Pre-populate scenario_drafts_count at the cap. The token-cap pre-check
    # passes (token usage is zero) but charge_draft! raises the SUBCLASS
    # AiUsage::DraftAttemptsExceededError. If the rescue chain checked the
    # parent QuotaExceededError first this would be reported as
    # "tokens_exceeded" — proving the lock-in order.
    AiUsage.connection.exec_query(
      "INSERT INTO ai_usages (user_id, usage_date, scenario_drafts_count, created_at, updated_at) " \
      "VALUES ($1, $2, $3, NOW(), NOW())",
      "Setup",
      [ user.id, Date.current, AiUsage::DRAFTS_DAILY_LIMIT ]
    )
    stub_complete_json # OpenRouter still called — controller proceeds past gates.

    post "/scenarios/drafts", headers: headers, params: { prompt: "anything" }

    expect(response).to have_http_status(:too_many_requests)
    body = JSON.parse(response.body)
    expect(body["error"]).to eq("draft_attempts_exceeded")
    expect(body).to have_key("reset_at")
  end

  # ── 9 ─────────────────────────────────────────────────────────────────────
  it "returns 429 upstream_rate_limited when OpenRouter raises RateLimitError" do
    allow_any_instance_of(OpenRouterClient)
      .to receive(:complete_json).and_raise(OpenRouterClient::RateLimitError.new("rate_limited"))

    post "/scenarios/drafts", headers: headers, params: { prompt: "anything" }

    expect(response).to have_http_status(:too_many_requests)
    expect(JSON.parse(response.body)).to include("error" => "upstream_rate_limited")
  end

  # ── 10 ────────────────────────────────────────────────────────────────────
  it "returns 502 ai_service_unreachable when OpenRouter raises NetworkError" do
    allow_any_instance_of(OpenRouterClient)
      .to receive(:complete_json).and_raise(OpenRouterClient::NetworkError.new("openrouter unreachable"))

    post "/scenarios/drafts", headers: headers, params: { prompt: "anything" }

    expect(response).to have_http_status(:bad_gateway)
    expect(JSON.parse(response.body)).to include("error" => "ai_service_unreachable")
  end

  # ── 11 ────────────────────────────────────────────────────────────────────
  it "threads Accept-Language: uk-UA into the system prompt as Ukrainian (uk)" do
    captured_messages = nil
    stub_complete_json(captured: ->(kwargs) { captured_messages = kwargs[:messages] })

    post "/scenarios/drafts",
         headers: headers_for(create(:user), accept_language: "uk-UA,en;q=0.5"),
         params: { prompt: "покажи вільне місце" }

    expect(response).to have_http_status(:ok)
    expect(captured_messages).to be_an(Array)
    sys = captured_messages.find { |m| m[:role] == "system" } || captured_messages.first
    expect(sys[:content]).to include("Ukrainian (uk)")
    expect(sys[:content]).not_to include("English (en)")
  end

  # ── 12 ────────────────────────────────────────────────────────────────────
  it "falls back to English (en) when Accept-Language is an unsupported locale" do
    captured_messages = nil
    stub_complete_json(captured: ->(kwargs) { captured_messages = kwargs[:messages] })

    post "/scenarios/drafts",
         headers: headers_for(create(:user), accept_language: "fr-FR,fr;q=0.9"),
         params: { prompt: "anything" }

    expect(response).to have_http_status(:ok)
    sys = captured_messages.find { |m| m[:role] == "system" } || captured_messages.first
    expect(sys[:content]).to include("English (en)")
    expect(sys[:content]).not_to include("Ukrainian (uk)")
  end

  # ── 13a (VERIFY-07 tokens-cap dependency) ─────────────────────────────────
  it "VERIFY-07 — exhausted tokens cap blocks drafts AND does NOT increment scenario_drafts_count" do
    AiUsage.charge!(user, input_tokens: PlanEntitlements.for(user).ai_daily_token_limit, output_tokens: 0)

    expect { post "/scenarios/drafts", headers: headers, params: { prompt: "anything" } }
      .not_to change { AiUsage.current_drafts_count(user) }

    expect(response).to have_http_status(:too_many_requests)
    expect(JSON.parse(response.body)["error"]).to eq("tokens_exceeded")
    expect(AiUsage.current_drafts_count(user)).to eq(0)
  end

  # ── 13b (VERIFY-07 drafts-cap independence) ───────────────────────────────
  it "VERIFY-07 — exhausted drafts cap does NOT block AiUsage.charge! (token ledger still operable)" do
    # Saturate drafts cap directly (independent of the controller flow).
    AiUsage.connection.exec_query(
      "INSERT INTO ai_usages (user_id, usage_date, scenario_drafts_count, created_at, updated_at) " \
      "VALUES ($1, $2, $3, NOW(), NOW())",
      "Setup",
      [ user.id, Date.current, AiUsage::DRAFTS_DAILY_LIMIT ]
    )

    # v1.4 assistant token-charging path must remain operable.
    expect { AiUsage.charge!(user, input_tokens: 50, output_tokens: 50) }
      .not_to raise_error
    expect(AiUsage.current_total(user)).to eq(100)

    # Confirm drafts cap is in fact exhausted (proves independence in the
    # opposite direction — the token charge above did NOT reset the drafts
    # counter, and a new draft attempt is correctly refused).
    expect { AiUsage.charge_draft!(user) }
      .to raise_error(AiUsage::DraftAttemptsExceededError)
  end
end
