FactoryBot.define do
  factory :subscription do
    association :user
    state { :pending }
    plan  { "pro" }
  end
end
