class CreateSubscriptions < ActiveRecord::Migration[8.0]
  def change
    create_table :subscriptions, id: :uuid, default: 'gen_random_uuid()' do |t|
      t.references :user, type: :uuid, null: false, foreign_key: true
      t.integer    :state,          null: false
      t.string     :plan,           null: false
      t.datetime   :period_start
      t.datetime   :period_end
      t.string     :liqpay_order_id
      t.string     :liqpay_token
      t.timestamps
    end

    add_index :subscriptions, :liqpay_order_id, unique: true,
              name: "index_subscriptions_on_liqpay_order_id",
              where: "liqpay_order_id IS NOT NULL"
  end
end
