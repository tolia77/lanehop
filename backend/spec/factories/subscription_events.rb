FactoryBot.define do
  factory :subscription_event do
    association :subscription
    user       { subscription.user }
    event_type { "subscribed" }
  end
end
