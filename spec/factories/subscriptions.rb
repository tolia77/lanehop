FactoryBot.define do
  factory :subscription do
    association :user
    plan { Plan.find_by(name: "pro") || create(:plan) }
    state { :pending }
  end
end
