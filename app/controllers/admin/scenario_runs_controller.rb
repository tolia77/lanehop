# frozen_string_literal: true

module Admin
  class ScenarioRunsController < Admin::ApplicationController
    # AUDIT-07 / SAFETY-06: aggregates only. Group by (user_id, device_id, status, started_at::date).
    # NEVER return per-step rows or the human-readable name snapshot.
    def index
      rows = ScenarioRun
               .joins(:user, :device)
               .select(
                 "scenario_runs.user_id AS user_id",
                 "users.username AS username",
                 "scenario_runs.device_id AS device_id",
                 "devices.name AS device_name",
                 "scenario_runs.status AS status",
                 "DATE(scenario_runs.started_at) AS day",
                 "COUNT(*) AS count"
               )
               .group(
                 "scenario_runs.user_id",
                 "users.username",
                 "scenario_runs.device_id",
                 "devices.name",
                 "scenario_runs.status",
                 "DATE(scenario_runs.started_at)"
               )
               .order(Arel.sql("DATE(scenario_runs.started_at) DESC"))
      render_success(rows.map { |r|
        {
          user_id: r.user_id,
          username: r.username,
          device_id: r.device_id,
          device_name: r.device_name,
          status: r.status,
          day: r.day,
          count: r.count.to_i
        }
      })
    end
  end
end
