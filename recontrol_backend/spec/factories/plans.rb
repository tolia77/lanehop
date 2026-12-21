FactoryBot.define do
  factory :plan do
    name          { "pro" }
    monthly_price { 19900 }
    currency      { "UAH" }

    trait :free do
      name          { "free" }
      monthly_price { 0 }
    end

    trait :advanced do
      name          { "advanced" }
      monthly_price { 49900 }
    end

    trait :business do
      name          { "business" }
      monthly_price { 149900 }
    end
  end
end
