FactoryBot.define do
  factory :user do
    sequence(:username) { |n| "user#{n}" }
    sequence(:email)    { |n| "user#{n}@example.com" }
    password { "Password123" }
    role { :client }
    plan { Plan.find_by(name: "free") || association(:plan, :free) }

    trait :admin do
      role { :admin }
    end
  end
end
