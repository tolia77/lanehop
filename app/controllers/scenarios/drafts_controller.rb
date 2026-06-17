# frozen_string_literal: true

# Scenarios::DraftsController
# Phase 23 / Plan 23-06 — central orchestration seam for AI-generated scenario
# drafts (AI-01 + AI-04 + AI-06 + AI-12). Composes the primitives shipped by
# Plans 23-01..23-05 in the exact order locked by AI-SPEC §4 "Core Pattern":
#
#   1. Empty-prompt guard (400 prompt_required)
#   2. ai_access gate (D-11) — passive; always passes today, gate exists for future
#   3. Locale resolution from Accept-Language (whitelist en|uk, default :en)
#   4. Draft cap pre-check (AiUsage.refuse_if_drafts_exceeded! → 402 ai_draft_limit, D-09)
#   5. Token-cap pre-check (AiUsage.refuse_if_exceeded! → 402 ai_token_limit)
#   6. OpenRouter strict-mode JSON-schema completion
#   7. dry-schema re-validation (defense-in-depth — 422 draft_unparseable)
#   8. Per-step CommandPolicy.evaluate gate (422 draft_unsafe on :deny)
#   9. Per-step dry-intent annotation (amber-warning metadata)
#  10. AiUsage.charge! tokens (shared ledger with v1.4 assistant)
#  11. AiUsage.charge_draft! daily counter (AI-07 independent cap)
#  12. Render 200 {draft:, quota:}
#
# Rescue order matters — AiUsage::DraftAttemptsExceededError MUST come before
# its parent QuotaExceededError so the draft-cap 402 disambiguates from the
# token-cap 402 (per Plan 23-02 design).
#
# Locale plumbing (D-09 / VERIFY-09): no `set_locale` chain exists in the
# backend (RESEARCH Pitfall #4). This controller parses Accept-Language inline:
# whitelist `%w[en uk]`, default `:en`, threaded into the system prompt via
# Scenarios::SystemPromptRenderer.
class Scenarios::DraftsController < ApplicationController
  before_action :authenticate_user!

  def create
    # `params.require(:prompt)` raises ParameterMissing on blank/empty values
    # (Rails treats "" as missing). The contract here is that an empty or
    # whitespace-only prompt is a normal 400 `prompt_required` payload, so we
    # read with `params[:prompt]` and validate locally.
    prompt = params[:prompt].to_s
    return render_error("prompt_required", "Prompt is required", status: :bad_request) if prompt.strip.empty?

    # ai_access gate (D-11) — passive; all tiers have ai_access true today,
    # but the gate must exist so a future AI-less tier works without re-touching
    # this controller. Returns 402 plan_limit_reached / ai_access if false.
    entitlements = PlanEntitlements.for(current_user)
    unless entitlements.ai_access
      return render_plan_limit_reached(limit_name: "ai_access", entitlements: entitlements, current: 0)
    end

    locale = resolve_locale_from_request
    # Target OS for the generated commands. The device-control panel sends the
    # connected device's platform; the device-less /scenarios page omits it and
    # the renderer falls back to portable guidance. Free-form client string —
    # the renderer validates (matches only known platforms, else fallback).
    platform = params[:platform].to_s.strip.presence

    # Draft cap pre-check (D-09) — refuse before paying OpenRouter.
    # Free users (ai_draft_daily_limit 0) are refused here with 402
    # plan_limit_reached / ai_draft_limit before any OpenRouter call,
    # so no API cost is burned. Raises DraftAttemptsExceededError (subclass
    # of QuotaExceededError) — caught by the migrated rescue below.
    AiUsage.refuse_if_drafts_exceeded!(current_user)

    # Token-cap pre-check — refuse before paying OpenRouter (AI-06).
    AiUsage.refuse_if_exceeded!(current_user)

    messages = [
      { role: "system", content: Scenarios::SystemPromptRenderer.call(locale: locale, platform: platform) },
      { role: "user",   content: prompt }
    ]
    response_format = {
      type:        "json_schema",
      strict:      true,
      json_schema: { name: "scenario_draft", schema: Scenarios::DraftSchema::OPENROUTER_SCHEMA, strict: true }
    }

    result = OpenRouterClient.new.complete_json(messages: messages, response_format: response_format)
    draft  = result[:content]
    usage  = result[:usage] || {}

    # Layer 2 — Dry::Schema.JSON defense-in-depth re-validation (AI-03).
    validation = Scenarios::DraftSchema.call(draft)
    unless validation.success?
      return render_error("draft_unparseable", "Draft failed schema validation",
                          details: validation.errors.to_h, status: :unprocessable_entity)
    end

    # Per-step CommandPolicy gate (AI-04) — save-time / draft-time mode (device: nil).
    Array(draft["command_steps"]).each_with_index do |step, idx|
      verdict = CommandPolicy.evaluate(
        binary: step["binary"].to_s,
        args:   Array(step["args"]),
        cwd:    step["cwd"].to_s,
        device: nil
      )
      if verdict.decision == :deny
        return render_error("draft_unsafe", "Draft contains a denied command step",
                            details: { step_index: idx, reason: verdict.reason.to_s },
                            status: :unprocessable_entity)
      end
    end

    # Per-step dry-intent annotation (AI-05) — amber, non-blocking. Symbol keys
    # become string keys at JSON serialization; do the transform here so the
    # frontend contract is stable regardless of serializer behavior.
    annotated_steps = Array(draft["command_steps"]).map do |step|
      warning = CommandPolicy.dry_intent_check(step)
      warning ? step.merge("dry_intent_warning" => warning.transform_keys(&:to_s)) : step
    end

    # Ledger charges — token cap first (variable cost), then daily attempt cap.
    # Both happen AFTER validation so denied/unparseable drafts do NOT consume
    # quota. Per Plan 23-02, charge_draft! raises DraftAttemptsExceededError
    # (a subclass of QuotaExceededError) so the rescue chain below can
    # disambiguate via `is_a?`.
    AiUsage.charge!(current_user,
                    input_tokens:  usage["prompt_tokens"].to_i,
                    output_tokens: usage["completion_tokens"].to_i)
    AiUsage.charge_draft!(current_user)

    render_success({
      draft: draft.merge("command_steps" => annotated_steps),
      quota: {
        tokens_used:  AiUsage.current_total(current_user),
        tokens_limit: PlanEntitlements.for(current_user).ai_daily_token_limit,
        drafts_used:  AiUsage.current_drafts_count(current_user),
        drafts_limit: PlanEntitlements.for(current_user).ai_draft_daily_limit
      },
      # Phase 23 / Plan 23-11 (AI-10): surface the OpenRouter per-call token
      # total so the frontend can forward it on [Accept and save] for
      # persistence on `scenarios.created_via_ai_token_count`.
      usage: {
        total_tokens: usage["total_tokens"].to_i
      }
    })
  rescue AiUsage::DraftAttemptsExceededError
    # MUST come before QuotaExceededError — it's a subclass (Plan 23-02, D-01).
    render_plan_limit_reached(
      limit_name:   "ai_draft_limit",
      entitlements: PlanEntitlements.for(current_user),
      current:      AiUsage.current_drafts_count(current_user)
    )
  rescue AiUsage::QuotaExceededError
    render_plan_limit_reached(
      limit_name:   "ai_token_limit",
      entitlements: PlanEntitlements.for(current_user),
      current:      AiUsage.current_total(current_user)
    )
  rescue OpenRouterClient::RateLimitError
    render_error("upstream_rate_limited", "Upstream rate limited", status: :too_many_requests)
  rescue OpenRouterClient::NetworkError
    render_error("ai_service_unreachable", "AI service unreachable", status: :bad_gateway)
  end

  private

  # RESEARCH Pitfall #4 — no `set_locale` chain exists. Parse Accept-Language
  # inline: take the first comma-segment, strip the region (`-XX`) and any
  # quality (`;q=…`), downcase, whitelist `%w[en uk]`, default `:en`.
  def resolve_locale_from_request
    header  = request.headers["Accept-Language"].to_s
    primary = header.split(",").first.to_s.split(/[-;]/).first.to_s.downcase
    %w[en uk].include?(primary) ? primary.to_sym : :en
  end
end
