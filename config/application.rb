require_relative "boot"
require "action_cable/engine"
require "rails/all"

# Require the gems listed in Gemfile, including any gems
# you've limited to :test, :development, or :production.
Bundler.require(*Rails.groups)

module RecontrolBackend
  class Application < Rails::Application
    # Initialize configuration defaults for originally generated Rails version.
    config.load_defaults 8.0

    # Per-user rate limit on POST /scenarios/drafts.
    # Inserted early so the throttle fires before controller authentication.
    config.middleware.use Rack::Attack

    # Please, add to the `ignore` list any other `lib` subdirectories that do
    # not contain `.rb` files, or that should not be reloaded or eager loaded.
    # Common ones are `templates`, `generators`, or `middleware`, for example.
    config.autoload_lib(ignore: %w[assets tasks])

    config.after_initialize do
      # Warn (do not fail) if any allow-listed binary is missing on
      # the host running the Rails server. This is a forensics aid; the policy
      # itself fails closed at request time regardless.
      ::CommandPolicy.warn_missing_paths! if defined?(::CommandPolicy)
    end

    # Configuration for the application, engines, and railties goes here.
    #
    # These settings can be overridden in specific environments using the files
    # in config/environments, which are processed later.
    #
    # config.time_zone = "Central Time (US & Canada)"
    # config.eager_load_paths << Rails.root.join("extras")

    # Only loads a smaller set of middleware suitable for API only apps.
    # Middleware like session, flash, cookies can be added back manually.
    # Skip views, helpers and assets when generating a new resource.
    config.api_only = true
    config.middleware.use ActionDispatch::Cookies
    config.generators do |g|
      g.orm :active_record, primary_key_type: :uuid
    end

    config.hosts << "dev3000.kokhan.me"
    config.hosts << "port3003.kokhan.me"
  end
end
