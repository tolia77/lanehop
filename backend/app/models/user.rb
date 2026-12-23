class User < ApplicationRecord
  # A share cannot exist without its permissions group, and an admin's group can
  # be used on another user's device. Declared first so it runs before the
  # dependent: callbacks below delete the groups.
  before_destroy :revoke_shares_using_own_permissions_groups
  has_many :sessions, dependent: :destroy
  has_many :devices, dependent: :destroy
  has_many :device_shares, dependent: :destroy
  has_many :shared_devices, through: :device_shares, source: :device
  has_many :permissions_groups, dependent: :delete_all
  has_many :subscriptions, dependent: :destroy
  has_many :scenario_runs, dependent: :delete_all
  has_many :scenarios, dependent: :delete_all
  has_many :ai_sessions, dependent: :delete_all
  has_many :ai_usages, dependent: :delete_all
  belongs_to :plan
  before_validation :assign_default_plan, on: :create
  has_secure_password validations: false
  validates :username, uniqueness: true, presence: true, length: { minimum: 3, maximum: 20 }
  validates :email, uniqueness: true, presence: true, format: { with: URI::MailTo::EMAIL_REGEXP, message: "Invalid email format" }
  validates :password, presence: true, length: { minimum: 8 }, on: :create
  enum :role, %i[client admin]
  attribute :role, default: 0

  private

  # New users default to the free tier. Resolving by name (not the schema's
  # hardcoded plan_id default) keeps user creation valid in any environment
  # where the plans reference data exists.
  def assign_default_plan
    self.plan ||= Plan.free
  end

  def revoke_shares_using_own_permissions_groups
    DeviceShare.where(permissions_group: permissions_groups).destroy_all
  end
end
