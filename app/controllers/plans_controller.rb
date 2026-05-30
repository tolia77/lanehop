# frozen_string_literal: true

# PlansController
# ---------------
# Returns the public plan catalog for the plan-picker UI (SUB-02).
# Requires authentication to prevent unauthenticated enumeration of plan UUIDs.
#
# GET /plans — returns the four plan tiers ordered by monthly_price ascending
#              so the frontend can render cards left-to-right without re-sorting.
class PlansController < ApplicationController
  before_action :authenticate_user!

  # GET /plans
  def index
    plans = Plan.order(:monthly_price)
    render json: {
      plans: ActiveModelSerializers::SerializableResource.new(
        plans,
        each_serializer: PlanSerializer
      ).as_json
    }, status: :ok
  end
end
