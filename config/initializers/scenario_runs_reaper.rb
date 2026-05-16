# frozen_string_literal: true

# RUN-11: enqueue one ScenarioRunsReaperJob on boot so abandoned rows from
# the previous process incarnation (crash, deploy, host kill) are cleaned
# without waiting for the first cron tick. Solid Queue does not auto-invoke
# recurring jobs on boot — this initializer covers that gap.
Rails.application.config.after_initialize do
  next if Rails.env.test?
  next unless defined?(SolidQueue)

  begin
    ScenarioRunsReaperJob.perform_later
  rescue StandardError => e
    Rails.logger.warn "[Boot] ScenarioRunsReaperJob boot enqueue failed: #{e.class}: #{e.message}"
  end
end
