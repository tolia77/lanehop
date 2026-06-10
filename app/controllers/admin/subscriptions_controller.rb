# frozen_string_literal: true

module Admin
  class SubscriptionsController < Admin::ApplicationController
    include Paginatable
    include Sortable

    SORTABLE_COLUMNS = %w[created_at period_end state].freeze

    # GET /admin/subscriptions
    #
    # Returns a paginated, filterable list of all subscriptions (ADMIN-01).
    # Optional params: state (exact match), plan_id (UUID), sort, direction, page, per_page.
    def index
      scope = Subscription.includes(:user, :plan)
      scope = scope.where(state: params[:state])     if params[:state].present?
      scope = scope.where(plan_id: params[:plan_id]) if params[:plan_id].present?
      result = paginate(apply_sort(scope, allowed_columns: SORTABLE_COLUMNS))
      render_success(
        ActiveModelSerializers::SerializableResource.new(
          result[:records], each_serializer: SubscriptionSerializer
        ).as_json,
        meta: result[:meta]
      )
    end

    # GET /admin/subscriptions/:id/billing-history
    #
    # Returns an ordered (newest-first) list of SubscriptionEvent records for
    # the given subscription (ADMIN-04). Each entry has event_type, from_state,
    # to_state, and created_at.
    def billing_history
      subscription = Subscription.find(params[:id])
      events = subscription.subscription_events.order(created_at: :desc)
      render_success(events.map { |e|
        { event_type: e.event_type, from_state: e.from_state, to_state: e.to_state,
          created_at: e.created_at }
      })
    rescue ActiveRecord::RecordNotFound
      render_error("not_found", "Resource not found", status: :not_found)
    end

    # Override and cancel actions defined in Task 3.
  end
end
