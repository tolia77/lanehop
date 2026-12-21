# frozen_string_literal: true

class SubscriptionEvent < ApplicationRecord
  belongs_to :subscription
  belongs_to :user

  validates :event_type, presence: true

  # Append-only: no updates, no destroy
  before_update  { raise ActiveRecord::ReadOnlyRecord }
  before_destroy { raise ActiveRecord::ReadOnlyRecord }
end
