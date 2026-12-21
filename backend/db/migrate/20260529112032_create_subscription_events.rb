class CreateSubscriptionEvents < ActiveRecord::Migration[8.0]
  def change
    create_table :subscription_events, id: :uuid, default: 'gen_random_uuid()' do |t|
      t.references :subscription, type: :uuid, null: false, foreign_key: true
      t.references :user,         type: :uuid, null: false, foreign_key: true
      t.string     :event_type,   null: false
      t.string     :from_state
      t.string     :to_state
      t.jsonb      :metadata,     null: false, default: {}
      t.datetime   :created_at,   null: false
    end
  end
end
