require_dependency Rails.root.join("app", "utils", "jwt_utils.rb").to_s

class ApplicationController < ActionController::API
  include JWTUtils
  include ActionController::Cookies
  include ApiResponders
  include Authentication
  include PlanLimitRenderable
  include CountLimitGuardable

  rescue_from StandardError do |e|
    raise e unless Rails.env.production?
    Rails.logger.error(e.full_message(highlight: false))
    render_error("internal_error", "Something went wrong", status: :internal_server_error)
  end

  rescue_from ActionController::ParameterMissing do |e|
    render_error("parameter_missing", "Required parameter missing: #{e.param}",
                 details: { param: e.param.to_s }, status: :bad_request)
  end

  rescue_from ActiveRecord::RecordNotFound do
    render_error("not_found", "Resource not found", status: :not_found)
  end

  def authenticate_user!
    unless authorized?
      render_error("unauthorized", "Unauthorized", status: :unauthorized)
    end
  end

  def check_is_admin!
    unless current_user&.admin?
      render_error("forbidden", "Forbidden", status: :forbidden)
    end
  end
end
