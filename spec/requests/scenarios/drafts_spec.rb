# frozen_string_literal: true

require_relative "../../support/auth_helpers"
require "rails_helper"

# Phase 23 / Plan 23-06 — POST /scenarios/drafts request spec.
# Phase 30 / Plan 30-05 — enforcement wiring: ai_access gate, draft pre-check,
#   migrated 402 plan_limit_reached envelope (D-01/D-09/D-11/ENF-04/ENF-05).
#
# Covers the full controller orchestration locked by AI-SPEC §4 "Core Pattern":
#   - 401 without JWT
#   - 400 prompt_required (empty + whitespace)
#   - 200 happy path including dry_intent_warning annotation + quota envelope
#   - 422 draft_unparseable (Layer 2 dry-schema re-validation)
#   - 422 draft_unsafe (per-step CommandPolicy deny)
#   - 402 ai_draft_limit (D-09 pre-LLM Free refusal — no OpenRouter call)
#   - 402 ai_token_limit (migrated from 429 tokens_exceeded, D-01)
#   - 402 ai_access (D-11 passive gate)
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

  # Free user (plan_name "free", ai_draft_daily_limit 0) — hits the draft gate.
  let!(:user)      { create(:user) }
  let(:headers)    { headers_for(user) }

  # Pro user — finite limits (30 drafts/day, 10_000 tokens/day) suitable for
  # saturation tests. Admin users have Float::INFINITY limits which can't be
  # inserted into an integer column for setup.
  let!(:pro_user)    { create(:user, plan: Plan.find_by(name: "pro") || create(:plan)) }
  let(:pro_headers)  { headers_for(pro_user) }

  # Admin user — unlimited; used only where no saturation is needed.
  let!(:admin_user)    { create(:user, :admin) }
  let(:admin_headers)  { headers_for(admin_user) }

  def headers_for(u, accept_language: nil)
    signed = sign_in_user(u, client_type: "web")
    h = auth_headers(signed[:access_token], signed[:refresh_token])
    h["Accept-Language"] = accept_language if accept_language
    h
  end

  # v2.0.0 intent-based policy: only IrreversibleScanner hard-denies. The second
  # step here trips a draft-time amber dry_intent_warning (redirect_to_system)
  # WITHOUT being irreversible, so the draft still saves (HTTP 200) — proving the
  # amber-warning path is exercised independently of the deny path.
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
          "binary" => ">",
          "args" => [ "/var/log/app.log" ],
          "cwd" => "/",
          "description" => "truncate the app log via redirect"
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

  # 1
  it "returns 401 without authentication" do
    post "/scenarios/drafts", params: { prompt: "show free disk space" }
    expect(response).to have_http_status(:unauthorized)
  end

  # 2
  it "returns 400 prompt_required on empty prompt" do
    # prompt_required guard fires before ai_access / draft pre-check — no plan needed.
    post "/scenarios/drafts", headers: headers, params: { prompt: "" }
    expect(response).to have_http_status(:bad_request)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("prompt_required")
  end

  # 3
  it "returns 400 prompt_required on whitespace-only prompt" do
    post "/scenarios/drafts", headers: headers, params: { prompt: "   \n\t  " }
    expect(response).to have_http_status(:bad_request)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("prompt_required")
  end

  # 4
  # Happy path uses a pro user (finite limits) to avoid the Free 0-draft cap
  # and to allow meaningful quota envelope assertions.
  it "returns 200 with draft + quota envelope + dry_intent_warning on a redirect step" do
    stub_complete_json
    expect { post "/scenarios/drafts", headers: pro_headers, params: { prompt: "free disk space" } }
      .to change { AiUsage.current_drafts_count(pro_user) }.by(1)

    expect(response).to have_http_status(:ok)
    body = JSON.parse(response.body)

    expect(body["data"]).to have_key("draft")
    expect(body["data"]).to have_key("quota")
    expect(body["data"]["draft"]["name"]).to eq("Disk diagnostics")
    expect(body["data"]["draft"]["command_steps"].length).to eq(2)

    # First step (df -h) — no warning.
    expect(body["data"]["draft"]["command_steps"][0]).not_to have_key("dry_intent_warning")
    # Second step (> /var/log/app.log) — amber warning, pattern == "redirect_to_system".
    # It is :needs_confirm (NOT denied), so the draft still saves at 200.
    expect(body["data"]["draft"]["command_steps"][1]).to have_key("dry_intent_warning")
    expect(body["data"]["draft"]["command_steps"][1]["dry_intent_warning"]["pattern"]).to eq("redirect_to_system")

    # Quota envelope shape.
    expect(body["data"]["quota"]["drafts_limit"]).to eq(PlanEntitlements.for(pro_user).ai_draft_daily_limit)
    expect(body["data"]["quota"]["tokens_limit"]).to eq(PlanEntitlements.for(pro_user).ai_daily_token_limit)
    expect(body["data"]["quota"]["drafts_used"]).to eq(1)
    expect(body["data"]["quota"]["tokens_used"]).to be >= 360
  end

  # 5
  it "returns 422 draft_unparseable and does NOT charge ledgers on schema mismatch" do
    malformed = { "name" => "x", "description" => "", "command_steps" => [] } # minItems: 1 violation
    stub_complete_json(content: malformed)

    expect { post "/scenarios/drafts", headers: pro_headers, params: { prompt: "anything" } }
      .not_to change { AiUsage.current_drafts_count(pro_user) }

    expect(response).to have_http_status(:unprocessable_entity)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("draft_unparseable")
    expect(body["error"]).to have_key("details")
    expect(AiUsage.current_total(pro_user)).to eq(0)
  end

  # 6
  it "returns 422 draft_unsafe and does NOT charge ledgers when CommandPolicy denies an irreversible step" do
    # v2.0.0 intent-based policy: the ONLY hard deny is IrreversibleScanner.
    # `rm -rf /` → decision: :deny, reason: :irreversible. (The removed
    # :metacharacter deny no longer exists — harmless pipes now route to
    # :needs_confirm and a draft containing one saves at 200, covered below.)
    unsafe = {
      "name" => "Bad scenario",
      "description" => "should not reach the operator",
      "command_steps" => [
        { "binary" => "ls", "args" => [ "-la" ],    "cwd" => "/tmp", "description" => "list" },
        { "binary" => "rm", "args" => [ "-rf", "/" ], "cwd" => "/",    "description" => "wipe" }
      ]
    }
    stub_complete_json(content: unsafe)

    expect { post "/scenarios/drafts", headers: pro_headers, params: { prompt: "anything" } }
      .not_to change { AiUsage.current_drafts_count(pro_user) }

    expect(response).to have_http_status(:unprocessable_entity)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("draft_unsafe")
    expect(body["error"]["details"]["step_index"]).to eq(1)
    expect(body["error"]["details"]["reason"]).to eq("irreversible")
    expect(AiUsage.current_total(pro_user)).to eq(0)
  end

  # v2.0.0 regression: a harmless pipe (e.g. tasklist | findstr Memory) is NO
  # LONGER denied — it is :needs_confirm, so a draft containing one saves at 200.
  it "accepts a draft containing a harmless Windows pipe (HTTP 200)" do
    piped = {
      "name" => "Memory by process",
      "description" => "list ram usage per process",
      "command_steps" => [
        { "binary" => "tasklist", "args" => [ "|", "findstr", "Memory" ], "cwd" => "C:\\", "description" => "ram by proc" }
      ]
    }
    stub_complete_json(content: piped)

    expect { post "/scenarios/drafts", headers: pro_headers, params: { prompt: "check ram" } }
      .to change { AiUsage.current_drafts_count(pro_user) }.by(1)

    expect(response).to have_http_status(:ok)
    body = JSON.parse(response.body)
    expect(body["data"]).to have_key("draft")
    expect(body["data"]["draft"]["command_steps"].length).to eq(1)
  end

  # v2.0.0 regression: an irreversible step in any position is the 422 trigger,
  # with details.reason == "irreversible" (the new model's only hard deny).
  it "still rejects a draft containing an irreversible step (rm -rf /) with reason irreversible" do
    wipe = {
      "name" => "Cleanup",
      "description" => "clean up",
      "command_steps" => [
        { "binary" => "rm", "args" => [ "-rf", "/" ], "cwd" => "/", "description" => "wipe" }
      ]
    }
    stub_complete_json(content: wipe)

    post "/scenarios/drafts", headers: pro_headers, params: { prompt: "clean up" }

    expect(response).to have_http_status(:unprocessable_content)
    expect(response.parsed_body.dig("error", "details", "reason")).to eq("irreversible")
  end

  # 7
  # D-01: legacy code "tokens_exceeded" is gone; the migrated branch renders
  # plan_limit_reached with limit_name "ai_token_limit" (D-03).
  it "returns 402 ai_token_limit (not 429 tokens_exceeded) WITHOUT calling OpenRouter when token cap already hit" do
    # Pre-populate AiUsage at the cap for pro_user so refuse_if_exceeded! fires.
    # Pro token limit is 10_000 — a finite integer, safe to pass to AiUsage.charge!.
    token_limit = PlanEntitlements.for(pro_user).ai_daily_token_limit
    AiUsage.charge!(pro_user, input_tokens: token_limit, output_tokens: 0)

    expect(OpenRouterClient).not_to receive(:new)
    expect { post "/scenarios/drafts", headers: pro_headers, params: { prompt: "anything" } }
      .not_to change { AiUsage.current_drafts_count(pro_user) }

    expect(response).to have_http_status(:payment_required)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("plan_limit_reached")
    expect(body["error"]["details"]["limit_name"]).to eq("ai_token_limit")
    expect(body["error"]["details"]).to have_key("reset_at")
    expect(body["data"]).to be_nil
    # D-01: legacy code must not appear on the wire.
    expect(response.body).not_to include("tokens_exceeded")
  end

  # 8
  # D-01: legacy code "draft_attempts_exceeded" is gone; the migrated branch
  # renders plan_limit_reached with limit_name "ai_draft_limit" (D-03).
  # Subclass rescue ordering is preserved (DraftAttemptsExceededError before QuotaExceededError).
  it "returns 402 ai_draft_limit (not 429 draft_attempts_exceeded) — proving DraftAttemptsExceededError rescue ordering" do
    # Saturate the pro_user draft cap directly.
    # Pro draft limit is 30 — a finite integer, safe to insert into the integer column.
    # Token-cap pre-check passes (token usage is zero). OpenRouter is called (gates pass for
    # pro_user), then the post-generation charge_draft! raises DraftAttemptsExceededError.
    # If the rescue chain checked the parent QuotaExceededError first it would be reported
    # as "ai_token_limit" instead of "ai_draft_limit" — proving the lock-in order.
    draft_limit = PlanEntitlements.for(pro_user).ai_draft_daily_limit
    AiUsage.connection.exec_query(
      "INSERT INTO ai_usages (user_id, usage_date, scenario_drafts_count, created_at, updated_at) " \
      "VALUES ($1, $2, $3, NOW(), NOW())",
      "Setup",
      [ pro_user.id, Date.current, draft_limit ]
    )
    stub_complete_json # OpenRouter still called — draft pre-check sees used==limit, raises

    post "/scenarios/drafts", headers: pro_headers, params: { prompt: "anything" }

    expect(response).to have_http_status(:payment_required)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("plan_limit_reached")
    expect(body["error"]["details"]["limit_name"]).to eq("ai_draft_limit")
    expect(body["error"]["details"]).to have_key("reset_at")
    expect(body["data"]).to be_nil
    # D-01: legacy code must not appear on the wire.
    expect(response.body).not_to include("draft_attempts_exceeded")
  end

  # 9
  it "returns 429 upstream_rate_limited when OpenRouter raises RateLimitError" do
    allow_any_instance_of(OpenRouterClient)
      .to receive(:complete_json).and_raise(OpenRouterClient::RateLimitError.new("rate_limited"))

    post "/scenarios/drafts", headers: pro_headers, params: { prompt: "anything" }

    expect(response).to have_http_status(:too_many_requests)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("upstream_rate_limited")
  end

  # 10
  it "returns 502 ai_service_unreachable when OpenRouter raises NetworkError" do
    allow_any_instance_of(OpenRouterClient)
      .to receive(:complete_json).and_raise(OpenRouterClient::NetworkError.new("openrouter unreachable"))

    post "/scenarios/drafts", headers: pro_headers, params: { prompt: "anything" }

    expect(response).to have_http_status(:bad_gateway)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("ai_service_unreachable")
  end

  # 11
  it "threads Accept-Language: uk-UA into the system prompt as Ukrainian (uk)" do
    captured_messages = nil
    stub_complete_json(captured: ->(kwargs) { captured_messages = kwargs[:messages] })

    post "/scenarios/drafts",
         headers: headers_for(create(:user, :admin), accept_language: "uk-UA,en;q=0.5"),
         params: { prompt: "покажи вільне місце" }

    expect(response).to have_http_status(:ok)
    expect(captured_messages).to be_an(Array)
    sys = captured_messages.find { |m| m[:role] == "system" } || captured_messages.first
    expect(sys[:content]).to include("Ukrainian (uk)")
    expect(sys[:content]).not_to include("English (en)")
  end

  # 12
  it "falls back to English (en) when Accept-Language is an unsupported locale" do
    captured_messages = nil
    stub_complete_json(captured: ->(kwargs) { captured_messages = kwargs[:messages] })

    post "/scenarios/drafts",
         headers: headers_for(create(:user, :admin), accept_language: "fr-FR,fr;q=0.9"),
         params: { prompt: "anything" }

    expect(response).to have_http_status(:ok)
    sys = captured_messages.find { |m| m[:role] == "system" } || captured_messages.first
    expect(sys[:content]).to include("English (en)")
    expect(sys[:content]).not_to include("Ukrainian (uk)")
  end

  # 13a (VERIFY-07 tokens-cap dependency)
  # D-01: response now uses plan_limit_reached envelope (not 429 tokens_exceeded).
  it "VERIFY-07 — exhausted tokens cap blocks drafts AND does NOT increment scenario_drafts_count" do
    token_limit = PlanEntitlements.for(pro_user).ai_daily_token_limit
    AiUsage.charge!(pro_user, input_tokens: token_limit, output_tokens: 0)

    expect { post "/scenarios/drafts", headers: pro_headers, params: { prompt: "anything" } }
      .not_to change { AiUsage.current_drafts_count(pro_user) }

    expect(response).to have_http_status(:payment_required)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("plan_limit_reached")
    expect(body["error"]["details"]["limit_name"]).to eq("ai_token_limit")
    expect(AiUsage.current_drafts_count(pro_user)).to eq(0)
    expect(response.body).not_to include("tokens_exceeded")
  end

  # 13b (VERIFY-07 drafts-cap independence)
  it "VERIFY-07 — exhausted drafts cap does NOT block AiUsage.charge! (token ledger still operable)" do
    # Saturate drafts cap directly (independent of the controller flow).
    draft_limit = PlanEntitlements.for(pro_user).ai_draft_daily_limit
    AiUsage.connection.exec_query(
      "INSERT INTO ai_usages (user_id, usage_date, scenario_drafts_count, created_at, updated_at) " \
      "VALUES ($1, $2, $3, NOW(), NOW())",
      "Setup",
      [ pro_user.id, Date.current, draft_limit ]
    )

    # v1.4 assistant token-charging path must remain operable.
    expect { AiUsage.charge!(pro_user, input_tokens: 50, output_tokens: 50) }
      .not_to raise_error
    expect(AiUsage.current_total(pro_user)).to eq(100)

    # Confirm drafts cap is in fact exhausted (proves independence in the
    # opposite direction — the token charge above did NOT reset the drafts
    # counter, and a new draft attempt is correctly refused).
    expect { AiUsage.charge_draft!(pro_user) }
      .to raise_error(AiUsage::DraftAttemptsExceededError)
  end

  # 14 (D-09 pre-LLM Free refusal — denial-of-cost)
  # ROADMAP success 4: Free users (ai_draft_daily_limit 0) are refused with
  # 402 plan_limit_reached / ai_draft_limit BEFORE any OpenRouter call.
  it "D-09 — Free user is refused with 402 ai_draft_limit and OpenRouter is never called" do
    # `user` is Free (plan_name "free", ai_draft_daily_limit 0).
    expect_any_instance_of(OpenRouterClient).not_to receive(:complete_json)

    expect { post "/scenarios/drafts", headers: headers, params: { prompt: "show free disk space" } }
      .not_to change { AiUsage.current_drafts_count(user) }

    expect(response).to have_http_status(:payment_required)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("plan_limit_reached")
    expect(body["error"]["details"]["limit_name"]).to eq("ai_draft_limit")
    expect(body["error"]["details"]["current"]).to eq(0)
    expect(body["error"]["details"]["plan_name"]).to eq("free")
    # reset_at is present for AI daily dimensions (D-03).
    expect(body["error"]["details"]).to have_key("reset_at")
    # D-01: legacy code must not appear on the wire.
    expect(response.body).not_to include("draft_attempts_exceeded")
  end

  # 15 (D-01 info-disclosure — envelope reflects only requesting user)
  it "D-01 — 402 envelope plan_name and current reflect only the requesting Free user" do
    post "/scenarios/drafts", headers: headers, params: { prompt: "anything" }

    expect(response).to have_http_status(:payment_required)
    body = JSON.parse(response.body)
    # plan_name is the requesting user's own tier.
    expect(body["error"]["details"]["plan_name"]).to eq("free")
    # current usage for a brand-new Free user with no prior drafts is 0.
    expect(body["error"]["details"]["current"]).to eq(0)
    # limit is the Free tier's daily cap (0 drafts).
    expect(body["error"]["details"]["limit"]).to eq(0)
  end

  # 16 (D-11 passive ai_access gate)
  it "D-11 — ai_access false returns 402 ai_access without calling OpenRouter" do
    # Stub PlanEntitlements to return ai_access false for the requesting user.
    fake_entitlements = instance_double(
      PlanEntitlements::Entitlements,
      ai_access:            false,
      ai_draft_daily_limit: 30,
      ai_daily_token_limit: 10_000,
      device_limit:         10,
      scenario_limit:       25,
      device_sharing:       true
    )
    allow(PlanEntitlements).to receive(:for).with(pro_user).and_return(fake_entitlements)

    expect_any_instance_of(OpenRouterClient).not_to receive(:complete_json)

    post "/scenarios/drafts", headers: pro_headers, params: { prompt: "anything" }

    expect(response).to have_http_status(:payment_required)
    body = JSON.parse(response.body)
    expect(body["error"]["code"]).to eq("plan_limit_reached")
    expect(body["error"]["details"]["limit_name"]).to eq("ai_access")
    # D-01: no OpenRouter call was made — no AI code on the wire.
    expect(response.body).not_to include("draft_attempts_exceeded")
    expect(response.body).not_to include("tokens_exceeded")
  end
end
