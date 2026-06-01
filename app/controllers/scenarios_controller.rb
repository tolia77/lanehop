# frozen_string_literal: true

class ScenariosController < ApplicationController
  include Paginatable
  include Sortable

  before_action :authenticate_user!
  before_action :load_scenario, only: %i[show update destroy duplicate policy_preview]
  before_action :authorize_write!, only: %i[update destroy]

  # LIB-02: ordered by last_run_at DESC NULLS LAST, name ASC.
  # `last_run_at` is computed via correlated subquery against scenario_runs.
  # LIB-03: optional `q` query param does case-insensitive substring match;
  # optional `pinned_device_id` filter.
  def index
    base = Scenario.visible_to(current_user)
    base = base.where("LOWER(name) LIKE ?", "%#{params[:q].to_s.downcase}%") if params[:q].present?
    base = base.where(pinned_device_id: params[:pinned_device_id]) if params[:pinned_device_id].present?

    # Use a correlated subquery for last_run_at so the outer scope remains
    # ungrouped (keeps paginate.count happy: returns an integer, not a hash).
    last_run_sql = "(SELECT MAX(scenario_runs.started_at) FROM scenario_runs " \
                   "WHERE scenario_runs.scenario_id = scenarios.id)"
    scope = base.select("scenarios.*, #{last_run_sql} AS last_run_at")
                .order(Arel.sql("#{last_run_sql} DESC NULLS LAST, scenarios.name ASC"))

    page = [ params.fetch(:page, 1).to_i, 1 ].max
    per_page = [ [ params.fetch(:per_page, 25).to_i, 1 ].max, 100 ].min
    total = base.count
    records = scope.offset((page - 1) * per_page).limit(per_page)

    render_success(
      ActiveModelSerializers::SerializableResource.new(records, each_serializer: ScenarioSerializer).as_json,
      meta: { page: page, per_page: per_page, total: total }
    )
  end

  def show
    render_success(ActiveModelSerializers::SerializableResource.new(@scenario, serializer: ScenarioSerializer).as_json)
  end

  # EDIT-07 / POLICY-04 / D-09 / D-10:
  # Evaluate-before-persist (recommended atomicity per CONTEXT "Claude's Discretion").
  # If any verdict is :deny, respond 422 and do NOT persist.
  def create
    scenario = Scenario.new(scenario_params.merge(user_id: current_user.id))
    if (share_error = share_pinned_error(scenario))
      return render_error("validation_failed", "requires pinned_device_id to be set", details: { is_shared: [ share_error ] }, status: :unprocessable_entity)
    end
    verdicts = evaluate_verdicts(scenario.command_steps)
    if verdicts.any? { |v| v[:decision] == "deny" }
      return render_policy_deny_422(verdicts)
    end

    with_count_limit_lock(user_id: current_user.id, resource_type: "scenario") do
      entitlements = PlanEntitlements.for(current_user)
      current      = Scenario.where(user_id: current_user.id).count

      if current >= entitlements.scenario_limit
        render_plan_limit_reached(limit_name: "scenario_limit", entitlements: entitlements, current: current)
        next
      end

      if scenario.save
        render_success(scenario_payload(scenario, verdicts), status: :created)
      else
        render_error("validation_failed", "Validation failed", details: scenario.errors, status: :unprocessable_entity)
      end
    end
  end

  def update
    scenario = @scenario
    scenario.assign_attributes(scenario_params)
    if (share_error = share_pinned_error(scenario))
      return render_error("validation_failed", "requires pinned_device_id to be set", details: { is_shared: [ share_error ] }, status: :unprocessable_entity)
    end
    verdicts = evaluate_verdicts(scenario.command_steps)
    if verdicts.any? { |v| v[:decision] == "deny" }
      return render_policy_deny_422(verdicts)
    end
    if scenario.save
      render_success(scenario_payload(scenario, verdicts))
    else
      render_error("validation_failed", "Validation failed", details: scenario.errors, status: :unprocessable_entity)
    end
  end

  # LIB-06: hard-delete. scenario_runs.scenario_id nullified via FK; scenario_name_snapshot preserved.
  def destroy
    @scenario.destroy!
    head :no_content
  end

  # LIB-05: duplicate with `(copy)` / `(copy 2)` / `(copy 3)` bumping.
  def duplicate
    base_name = @scenario.name
    candidate = "#{base_name} (copy)"
    n = 2
    while Scenario.where(user_id: current_user.id, name: candidate).exists?
      candidate = "#{base_name} (copy #{n})"
      n += 1
    end
    attrs = @scenario.attributes.slice("description", "command_steps", "pinned_device_id", "is_shared", "created_via_ai")
    attrs["name"] = candidate
    attrs["user_id"] = current_user.id
    # New scenario gets fresh step UUIDs via before_validation; clear ids so they regen.
    attrs["command_steps"] = (attrs["command_steps"] || []).map { |s| s.is_a?(Hash) ? s.merge("id" => nil) : s }
    copy = Scenario.new(attrs)
    verdicts = evaluate_verdicts(copy.command_steps)

    with_count_limit_lock(user_id: current_user.id, resource_type: "scenario") do
      entitlements = PlanEntitlements.for(current_user)
      current      = Scenario.where(user_id: current_user.id).count

      if current >= entitlements.scenario_limit
        render_plan_limit_reached(limit_name: "scenario_limit", entitlements: entitlements, current: current)
        next
      end

      copy.save!
      render_success(scenario_payload(copy, verdicts), status: :created)
    end
  end

  # POLICY-01: per-step verdicts under the device's platform_name.
  def policy_preview
    device = Device.find_by(id: params[:device_id])
    if device.nil?
      render_error("not_found", "Device not found", status: :not_found)
      return
    end
    steps = (@scenario.command_steps || []).each_with_index.map do |step, idx|
      s = step.is_a?(Hash) ? step.deep_symbolize_keys : {}
      verdict = CommandPolicy.evaluate(binary: s[:binary].to_s, args: Array(s[:args]), cwd: s[:cwd].to_s, device: device)
      {
        step_index: idx,
        id: s[:id],
        decision: verdict.decision.to_s,
        reason: verdict.reason.to_s,
        classified_intent: s[:classified_intent_at_save],
        resolved_binary: verdict.resolved_binary
      }
    end
    # POLICY-06: surface whether snapshot version differs from current.
    drift = (@scenario.command_steps || []).any? do |s|
      next false unless s.is_a?(Hash)
      snap = s["classified_intent_at_save"] || s[:classified_intent_at_save]
      snap.is_a?(Hash) && (snap["policy_version"] || snap[:policy_version]) != CommandPolicy::VERSION
    end
    render_success({ steps: steps, current_policy_version: CommandPolicy::VERSION, policy_drift: drift })
  end

  private

  def load_scenario
    @scenario = Scenario.visible_to(current_user).find_by(id: params[:id])
    (render_error("not_found", "Scenario not found", status: :not_found) and return) unless @scenario
  end

  # SHARE-06: recipients (non-owner, non-admin) cannot update/destroy.
  def authorize_write!
    return if current_user.admin? || @scenario.user_id == current_user.id
    render_error("forbidden", "You are not authorized to modify this scenario", status: :forbidden)
  end

  def scenario_params
    params.require(:scenario).permit(:name, :description, :pinned_device_id, :is_shared, :created_via_ai,
                                     :created_via_ai_token_count,
                                     command_steps: [ :id, :binary, :cwd, :description, { args: [] } ])
  end

  # SHARE-03 chained: setting is_shared=true requires pinned_device_id set.
  # Returns an error string if validation fails, otherwise nil.
  def share_pinned_error(scenario)
    return nil unless scenario.is_shared
    return nil if scenario.pinned_device_id.present?
    "requires pinned_device_id to be set"
  end

  # D-09 / D-11: platform-agnostic evaluate per step at save time.
  def evaluate_verdicts(steps)
    Array(steps).map do |raw|
      s = raw.is_a?(Hash) ? raw.deep_symbolize_keys : {}
      v = CommandPolicy.evaluate(binary: s[:binary].to_s, args: Array(s[:args]), cwd: s[:cwd].to_s)
      { decision: v.decision.to_s, reason: v.reason.to_s }
    end
  end

  # D-10: 422 envelope with per-step errors.
  def render_policy_deny_422(verdicts)
    deny_errors = verdicts.each_with_index.filter_map do |v, idx|
      next unless v[:decision] == "deny"
      { step_index: idx, decision: v[:decision], reason: v[:reason] }
    end
    render_error("validation_failed", "Command steps not permitted", details: { command_steps: deny_errors }, status: :unprocessable_entity)
  end

  # D-10: response shape embeds verdict_at_save in each step.
  def scenario_payload(scenario, verdicts)
    payload = ActiveModelSerializers::SerializableResource.new(scenario, serializer: ScenarioSerializer).as_json
    steps_key = payload.key?(:command_steps) ? :command_steps : "command_steps"
    steps = Array(payload[steps_key]).each_with_index.map do |step, idx|
      s = step.is_a?(Hash) ? step.dup : {}
      s["verdict_at_save"] = verdicts[idx] || { decision: "allow", reason: "allowlisted" }
      s
    end
    payload[steps_key] = steps
    { scenario: payload }
  end
end
