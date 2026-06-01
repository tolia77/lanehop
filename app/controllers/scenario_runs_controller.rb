# frozen_string_literal: true

class ScenarioRunsController < ApplicationController
  include Paginatable

  before_action :authenticate_user!
  before_action :load_run, only: %i[show destroy]

  def index
    scope = ScenarioRun.where(user_id: current_user.id).order(started_at: :desc)
    result = paginate(scope)
    render_success(
      ActiveModelSerializers::SerializableResource.new(result[:records], each_serializer: ScenarioRunSerializer).as_json,
      meta: result[:meta]
    )
  end

  def show
    render_success(ActiveModelSerializers::SerializableResource.new(@run, serializer: ScenarioRunSerializer).as_json)
  end

  # AUDIT-05 / D-14: hard-delete one run; cascades scenario_run_steps via FK on_delete: :cascade.
  def destroy
    @run.destroy!
    head :no_content
  end

  # AUDIT-05 / D-14: mass-purge for current_user. Admin CANNOT block self-purge.
  def destroy_all
    ScenarioRun.where(user_id: current_user.id).destroy_all
    head :no_content
  end

  private

  def load_run
    @run = ScenarioRun.where(user_id: current_user.id).find_by(id: params[:id])
    (render_error("not_found", "Scenario run not found", status: :not_found) and return) unless @run
  end
end
