# This file should ensure the existence of records required to run the application in every environment (production,
# development, test). The code here should be idempotent so that it can be executed at any point in every environment.
# The data can then be loaded with the bin/rails db:seed command (or created alongside the database with db:setup).

# Plan tiers — names are lowercase and must match PlanEntitlements::PLAN_LIMITS keys exactly (Pitfall 5).
# Prices are stored in kopiyky (integer minor-units); divide by 100.0 at the LiqPay API boundary.
[
  { name: "free",     monthly_price: 0,      currency: "UAH" },
  { name: "pro",      monthly_price: 19900,  currency: "UAH" },
  { name: "advanced", monthly_price: 49900,  currency: "UAH" },
  { name: "business", monthly_price: 149900, currency: "UAH" }
].each do |attrs|
  Plan.find_or_create_by!(name: attrs[:name]) do |plan|
    plan.monthly_price = attrs[:monthly_price]
    plan.currency      = attrs[:currency]
  end
end
