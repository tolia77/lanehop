# frozen_string_literal: true

module Admin
  class ApplicationController < ::ApplicationController
    before_action :authenticate_user!
    before_action :authorize_admin!

    private

    def authorize_admin!
      render_error("forbidden", "Forbidden", status: :forbidden) unless current_user&.admin?
    end
  end
end
