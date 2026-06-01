# frozen_string_literal: true

module Admin
  class ScenarioRunsController < ApplicationController
    before_action :authenticate_user!
    before_action :require_admin!

    # AUDIT-07 / SAFETY-06: aggregates only. Group by (user_id, device_id, status, started_at::date).
    # NEVER return per-step rows or the human-readable name snapshot.
    def index
      rows = ScenarioRun
               .select("user_id, device_id, status, DATE(started_at) AS day, COUNT(*) AS count")
               .group("user_id, device_id, status, DATE(started_at)")
               .order(Arel.sql("DATE(started_at) DESC"))
      render_success(rows.map { |r|
        {
          user_id: r.user_id,
          device_id: r.device_id,
          status: r.status,
          day: r.day,
          count: r.count.to_i
        }
      })
    end

    private

    def require_admin!
      return if current_user&.admin?
      render_error("forbidden", "Forbidden", status: :forbidden)
    end
  end
end
