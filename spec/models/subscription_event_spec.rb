# frozen_string_literal: true

require "rails_helper"

RSpec.describe SubscriptionEvent, type: :model do
  let(:user)         { create(:user) }
  let(:subscription) { create(:subscription, user: user) }

  describe "immutability guards" do
    let(:event) { create(:subscription_event, subscription: subscription, user: user) }

    it "raises ActiveRecord::ReadOnlyRecord on update!" do
      expect { event.update!(event_type: "changed") }.to raise_error(ActiveRecord::ReadOnlyRecord)
    end

    it "raises ActiveRecord::ReadOnlyRecord on destroy" do
      expect { event.destroy }.to raise_error(ActiveRecord::ReadOnlyRecord)
    end
  end

  describe "validations" do
    it "requires event_type to be present" do
      ev = build(:subscription_event, subscription: subscription, user: user, event_type: nil)
      expect(ev).not_to be_valid
      expect(ev.errors[:event_type]).to be_present
    end
  end

  describe "metadata default" do
    it "defaults metadata to an empty hash" do
      event = create(:subscription_event, subscription: subscription, user: user)
      expect(event.metadata).to eq({})
    end
  end
end
