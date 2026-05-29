FactoryBot.define do
  factory :subscription do
    association :user
    plan { Plan.find_by(name: "pro") || create(:plan) }
    state { :pending }

    trait :active do
      state { :active }
      period_start { 1.month.ago }
      period_end   { 1.month.from_now }
    end

    trait :past_due do
      state { :past_due }
      period_end { 1.month.ago }
    end
  end
end
