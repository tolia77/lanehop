class UsersController < ApplicationController
  before_action :authenticate_user!
  before_action :set_user, only: [ :show, :update, :destroy ]
  before_action :authorize_admin!, only: [ :index, :create, :destroy ]
  before_action :authorize_access!, only: [ :show, :update ]

  # GET /users
  # Admin only
  def index
    users = User.includes(:plan).all
    render_success(users.map { |u| user_json(u) })
  end

  # GET /users/:id
  # Admin can see anyone; user can see self
  def show
    render_success(user_json(@user))
  end

  # POST /users
  # Admin only
  def create
    user = User.new(user_params_create)
    if user.save
      render_success(user_json(user), status: :created)
    else
      render_error("validation_failed", "Validation failed", details: user.errors, status: :unprocessable_entity)
    end
  end

  # PATCH/PUT /users/:id
  # Admin can update anyone; user can update self
  def update
    permitted = current_user.admin? ? user_params_update_admin : user_params_update_self
    if @user.update(permitted)
      render_success(user_json(@user))
    else
      render_error("validation_failed", "Validation failed", details: @user.errors, status: :unprocessable_entity)
    end
  end

  # DELETE /users/:id
  # Admin only
  def destroy
    # Deleting the rows does not stop LiqPay's recurring charges. Not wrapped in
    # a transaction: an unsubscribe cannot be rolled back, so each cancelled row
    # must stay cancelled if a later step fails.
    @user.subscriptions.where(state: %i[active past_due upgrading]).find_each do |subscription|
      CancelSubscriptionService.call(subscription, immediate: true)
    end

    if @user.destroy
      head :no_content
    else
      render_error("validation_failed", "Failed to delete user", status: :unprocessable_entity)
    end
  rescue Faraday::Error => e
    Rails.logger.error "[Users] LiqPay unsubscribe failed during deletion: #{e.class}: #{e.message}"
    render_error("upstream_unavailable", "LiqPay unreachable", status: :bad_gateway)
  end

  private

  def set_user
    @user = User.find(params[:id])
  end

  def user_json(user)
    user.as_json(except: %i[password_digest plan_id]).merge("plan_name" => user.plan&.name)
  end

  def authorize_admin!
    render_error("forbidden", "Forbidden", status: :forbidden) unless current_user&.admin?
  end

  def authorize_access!
    return if current_user&.admin?
    render_error("forbidden", "Forbidden", status: :forbidden) unless @user.id == current_user&.id
  end

  # Strong params
  def user_params_create
    params.require(:user).permit(:username, :email, :password, :role)
  end

  def user_params_update_admin
    params.require(:user).permit(:username, :email, :password, :role)
  end

  def user_params_update_self
    params.require(:user).permit(:username, :email, :password)
  end
end
