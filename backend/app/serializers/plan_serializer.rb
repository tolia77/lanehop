# frozen_string_literal: true

class PlanSerializer < ActiveModel::Serializer
  attributes :id, :name, :monthly_price, :currency
end
