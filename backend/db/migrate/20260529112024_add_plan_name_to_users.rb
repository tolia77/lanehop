class AddPlanNameToUsers < ActiveRecord::Migration[8.0]
  def change
    add_column :users, :plan_name, :string, null: false, default: "free"
  end
end
