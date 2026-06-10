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

    # PATCH /admin/subscriptions/:id
    #
    # Admin plan override (comp subscription grant). D-04/D-05/D-06.
    #
    # Resolves the target user via params[:user_id]. Runs atomically inside a single
    # Subscription.transaction:
    #   1. Finds the user's existing active/past_due subscription (if any).
    #   2. If the existing row has a liqpay_token (real paid sub), calls
    #      CancelSubscriptionService.call(existing, immediate: true) to unsubscribe
    #      from LiqPay and cancel the old row immediately (no grace window, D-06).
    #   3. Creates a comp row: state active, liqpay_token nil, period 30 days (D-04).
    #   4. Appends an admin_override SubscriptionEvent for audit trail (T-40-10).
    #   5. Updates user.plan_id to the comp plan so reconciliation does not revert it.
    #
    # Mass-assignment guard: only plan_id (and user_id) are permitted — never
    # liqpay_token, state, period_end, or other arbitrary columns (T-40-08).
    #
    # A Faraday::Error during the LiqPay unsubscribe rolls the entire transaction back —
    # no double-active-row and no orphaned LiqPay subscription (T-40-09).
    def override
      permitted = params.permit(:user_id, :plan_id)
      user = User.find(permitted.require(:user_id))
      # Resolve the plan up front, OUTSIDE the transaction and before any LiqPay
      # side effect. A bad/missing plan_id raises RecordNotFound here (→ 404 via
      # the rescue below) instead of an unrescued create! failure that would roll
      # the DB back AFTER a live LiqPay unsubscribe already ran (CR-02).
      plan = Plan.find(permitted.require(:plan_id))

      Subscription.transaction do
        existing = user.subscriptions.find_by(state: %i[active past_due])
        if existing&.liqpay_token.present?
          CancelSubscriptionService.call(existing, immediate: true)
        end

        comp = user.subscriptions.create!(
          state:        :active,
          plan:         plan,
          liqpay_token: nil,
          period_start: Time.current,
          period_end:   30.days.from_now
        )

        comp.subscription_events.create!(
          user_id:    user.id,
          event_type: "admin_override",
          from_state: nil,
          to_state:   "active",
          metadata:   { performed_by: "admin" }
        )

        user.update!(plan_id: comp.plan_id)
      end

      render_success({ status: "overridden" })
    rescue ActiveRecord::RecordNotFound
      render_error("not_found", "Resource not found", status: :not_found)
    rescue Faraday::Error => e
      Rails.logger.error "[Admin] LiqPay unsubscribe failed during override: #{e.class}: #{e.message}"
      render_error("upstream_unavailable", "LiqPay unreachable", status: :bad_gateway)
    end

    # DELETE /admin/subscriptions/:id
    #
    # Graceful admin cancel. D-07/D-08.
    #
    # Targets any subscription by id (admin scope, gated by inherited authorize_admin!).
    # Delegates to CancelSubscriptionService.call(subscription, immediate: false):
    #   - Calls LiqPay unsubscribe only when liqpay_token present (comp rows skip it, D-07).
    #   - Transitions to cancelled via cancel!.
    #   - User retains access until period_end; reconciliation job expires the row later.
    def cancel
      subscription = Subscription.find(params[:id])
      # Only act on rows in a cancellable state. Without this guard a terminal row
      # (cancelled/expired) or an in-flight pending checkout could be "cancelled"
      # again, and a dead paid row still carrying a liqpay_token would re-fire a
      # live, non-idempotent LiqPay unsubscribe (CR-01).
      unless subscription.active? || subscription.past_due? || subscription.upgrading?
        render_error("conflict", "Subscription is not in a cancellable state", status: :conflict)
        return
      end
      CancelSubscriptionService.call(subscription, immediate: false)
      render_success({ status: "cancellation_requested" })
    rescue ActiveRecord::RecordNotFound
      render_error("not_found", "Resource not found", status: :not_found)
    rescue Faraday::Error => e
      Rails.logger.error "[Admin] LiqPay unsubscribe failed during cancel: #{e.class}: #{e.message}"
      render_error("upstream_unavailable", "LiqPay unreachable", status: :bad_gateway)
    end
  end
end
