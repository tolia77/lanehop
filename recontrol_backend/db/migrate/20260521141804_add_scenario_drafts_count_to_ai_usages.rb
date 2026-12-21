class AddScenarioDraftsCountToAiUsages < ActiveRecord::Migration[8.0]
  def change
    add_column :ai_usages, :scenario_drafts_count, :integer, null: false, default: 0
  end
end
