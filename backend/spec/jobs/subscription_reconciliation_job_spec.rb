# frozen_string_literal: true

require "rails_helper"

RSpec.describe SubscriptionReconciliationJob, type: :job do
  # Helpers

  def free_plan
    Plan.find_by(name: "free") || create(:plan, :free)
  end

  def pro_plan
    Plan.find_by(name: "pro") || create(:plan)
  end

  def advanced_plan
    Plan.find_by(name: "advanced") || create(:plan, :advanced)
  end

  # Create a subscription AND set the subscription owner's plan to match the
  # subscription's plan (simulating how a real activation would work).
  def subscribed_user_with(traits, plan: nil)
    p = plan || pro_plan
    user = create(:user, plan: p)
    sub  = create(:subscription, *traits, user: user, plan: p)
    [ user, sub ]
  end

  # Build a past_due clock-anchor event (the event mark_past_due! writes).
  def past_due_event_for(sub, created_at:)
    ev = create(:subscription_event,
                subscription: sub,
                user:         sub.user,
                event_type:   "state_transitioned",
                to_state:     "past_due",
                created_at:   created_at)
    SubscriptionEvent.where(id: ev.id).update_all(created_at: created_at)
    ev
  end

  # Build a dunning-guard event.
  def dunning_event_for(sub, event_type:, created_at:)
    ev = create(:subscription_event,
                subscription: sub,
                user:         sub.user,
                event_type:   event_type,
                created_at:   created_at)
    SubscriptionEvent.where(id: ev.id).update_all(created_at: created_at)
    ev
  end

  # Constant checks

  describe "named constants" do
    it "GRACE_WINDOW is 36 hours" do
      expect(described_class::GRACE_WINDOW).to eq(36.hours)
    end

    it "PAST_DUE_DAYS is 7" do
      expect(described_class::PAST_DUE_DAYS).to eq(7)
    end

    it "REMINDER_DELAY is 3 days" do
      expect(described_class::REMINDER_DELAY).to eq(3.days)
    end

    it "DUNNING_FAILURE_EVENT is a non-empty string" do
      expect(described_class::DUNNING_FAILURE_EVENT).to be_a(String).and(be_present)
    end

    it "DUNNING_REMINDER_EVENT is a non-empty string" do
      expect(described_class::DUNNING_REMINDER_EVENT).to be_a(String).and(be_present)
    end
  end

  # Pass 1 — apply_scheduled_downgrades

  describe "Pass 1: apply_scheduled_downgrades" do
    it "applies the scheduled downgrade when period_end is past the grace window" do
      adv = advanced_plan
      user = create(:user, plan: adv)
      sub  = create(:subscription, :active,
                    user:              user,
                    plan:              adv,
                    scheduled_plan_id: pro_plan.id,
                    period_end:        48.hours.ago)

      described_class.new.perform

      sub.reload
      expect(sub.plan_id).to eq(pro_plan.id)
      expect(sub.scheduled_plan_id).to be_nil
      expect(sub.period_end).to be > Time.current   # rolled ~1 month forward
      expect(sub.state).to eq("active")
      user.reload
      expect(user.plan_id).to eq(pro_plan.id)

      ev = sub.subscription_events.find_by(event_type: "downgrade_applied")
      expect(ev).to be_present
      expect(ev.metadata["to_plan_id"]).to eq(pro_plan.id)
    end

    it "does not apply the downgrade if period_end is inside the grace window" do
      adv = advanced_plan
      user = create(:user, plan: adv)
      sub  = create(:subscription, :active,
                    user:              user,
                    plan:              adv,
                    scheduled_plan_id: pro_plan.id,
                    period_end:        12.hours.ago)

      described_class.new.perform

      sub.reload
      expect(sub.scheduled_plan_id).to eq(pro_plan.id)  # unchanged
      expect(sub.state).to eq("active")
    end
  end

  # Pass 2 — expire_lapsed_active

  describe "Pass 2: expire_lapsed_active" do
    it "expires an active sub whose period_end is beyond the grace window" do
      user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      # Force period_end outside grace window
      Subscription.where(id: sub.id).update_all(period_end: 48.hours.ago)

      described_class.new.perform

      expect(sub.reload.state).to eq("expired")
      expect(user.reload.plan.name).to eq("free")
    end

    it "leaves an active sub inside the grace window untouched" do
      user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      Subscription.where(id: sub.id).update_all(period_end: 12.hours.ago)

      described_class.new.perform

      expect(sub.reload.state).to eq("active")
      expect(user.reload.plan.name).to eq("pro")
    end

    it "appends an expired event with reason grace_window_elapsed" do
      _user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      Subscription.where(id: sub.id).update_all(period_end: 48.hours.ago)

      described_class.new.perform

      ev = sub.subscription_events.find_by(event_type: "expired")
      expect(ev).to be_present
      expect(ev.metadata["reason"]).to eq("grace_window_elapsed")
    end
  end

  # Pass 3 — expire_aged_past_due

  describe "Pass 3: expire_aged_past_due" do
    it "expires a past_due sub whose past_due event is older than 7 days" do
      user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)
      past_due_event_for(sub, created_at: 8.days.ago)

      described_class.new.perform

      expect(sub.reload.state).to eq("expired")
      expect(user.reload.plan.name).to eq("free")
    end

    it "leaves a past_due sub whose past_due event is only 2 days old untouched" do
      user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)
      past_due_event_for(sub, created_at: 2.days.ago)

      described_class.new.perform

      expect(sub.reload.state).to eq("past_due")
      expect(user.reload.plan.name).to eq("pro")
    end

    it "appends an expired event with reason 7_day_past_due_grace_elapsed" do
      _user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)
      past_due_event_for(sub, created_at: 8.days.ago)

      described_class.new.perform

      ev = sub.subscription_events.find_by(event_type: "expired", from_state: "past_due")
      expect(ev).to be_present
      expect(ev.metadata["reason"]).to eq("7_day_past_due_grace_elapsed")
    end

    it "does not expire a past_due sub with no past_due event (clock not yet anchored)" do
      _user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)
      # deliberately add no past_due clock event

      described_class.new.perform

      expect(sub.reload.state).to eq("past_due")
    end
  end

  describe "unsubscribing from LiqPay before expiry" do
    before do
      allow(ENV).to receive(:fetch).and_call_original
      allow(ENV).to receive(:fetch).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
      allow(ENV).to receive(:fetch).with("LIQPAY_PRIVATE_KEY").and_return("test_priv")
    end

    def lapsed_sub(state, token: "tok_test")
      user, sub = subscribed_user_with([ state ], plan: pro_plan)
      sub.update!(liqpay_order_id: SecureRandom.uuid, liqpay_token: token, period_end: 48.hours.ago)
      past_due_event_for(sub, created_at: 8.days.ago) if state == :past_due
      [ user, sub ]
    end

    # Answers each unsubscribe by order_id and returns the list of orders asked for.
    def stub_liqpay(failing: {})
      requested = []
      stub_request(:post, LiqPayClient::LIQPAY_API_URL).to_return do |request|
        data  = URI.decode_www_form(request.body).to_h.fetch("data")
        order = JSON.parse(Base64.strict_decode64(data)).fetch("order_id")
        requested << order
        raise failing[order] if failing[order].is_a?(Class)

        { status: 200, body: (failing[order] || { "result" => "ok", "status" => "unsubscribed" }).to_json }
      end
      requested
    end

    %i[active past_due].each do |state|
      it "unsubscribes a lapsed paid #{state} sub and expires it" do
        user, sub = lapsed_sub(state)
        requested = stub_liqpay

        described_class.new.perform

        expect(requested).to eq([ sub.liqpay_order_id ])
        expect(sub.reload.state).to eq("expired")
        expect(user.reload.plan.name).to eq("free")
      end

      [ Faraday::ConnectionFailed, { "status" => "error", "err_code" => "err_access" } ].each do |failure|
        it "keeps a #{state} sub on #{failure} but still expires the others" do
          user, sub = lapsed_sub(state)
          _other_user, other = lapsed_sub(state)
          stub_liqpay(failing: { sub.liqpay_order_id => failure })

          described_class.new.perform

          expect(sub.reload.state).to eq(state.to_s)
          expect(user.reload.plan.name).to eq("pro")
          expect(sub.subscription_events.where(event_type: "expired")).to be_empty
          expect(other.reload.state).to eq("expired")
        end
      end
    end

    it "retries on the next run" do
      _user, sub = lapsed_sub(:active)
      stub_liqpay(failing: { sub.liqpay_order_id => Faraday::ConnectionFailed })
      described_class.new.perform
      expect(sub.reload.state).to eq("active")
      stub_liqpay

      described_class.new.perform

      expect(sub.reload.state).to eq("expired")
    end

    it "still runs the other passes when LiqPay keys are missing" do
      _user, sub = lapsed_sub(:active)
      _comp_user, comp = lapsed_sub(:active, token: nil)
      allow(ENV).to receive(:fetch).with("LIQPAY_PUBLIC_KEY").and_raise(KeyError)

      described_class.new.perform

      expect(sub.reload.state).to eq("active")
      expect(comp.reload.state).to eq("expired")
    end
  end

  # Pass 4 — send_dunning_emails

  describe "Pass 4: send_dunning_emails" do
    before { ActionMailer::Base.delivery_method = :test }

    it "enqueues a payment_failure email and writes a dunning_email_failure event when no prior failure event" do
      _user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)
      # No dunning events yet

      expect {
        described_class.new.perform
      }.to have_enqueued_mail(SubscriptionMailer, :payment_failure).with(sub)

      ev = sub.subscription_events.find_by(event_type: described_class::DUNNING_FAILURE_EVENT)
      expect(ev).to be_present
    end

    it "enqueues a payment_reminder when the failure event is >= 3 days old and no reminder yet" do
      _user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)
      dunning_event_for(sub,
                        event_type: described_class::DUNNING_FAILURE_EVENT,
                        created_at: 4.days.ago)

      expect {
        described_class.new.perform
      }.to have_enqueued_mail(SubscriptionMailer, :payment_reminder).with(sub)

      ev = sub.subscription_events.find_by(event_type: described_class::DUNNING_REMINDER_EVENT)
      expect(ev).to be_present
    end

    it "does NOT enqueue any mail when the failure event is only 1 hour old" do
      _user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)
      dunning_event_for(sub,
                        event_type: described_class::DUNNING_FAILURE_EVENT,
                        created_at: 1.hour.ago)

      expect {
        described_class.new.perform
      }.not_to have_enqueued_mail(SubscriptionMailer)
    end

    it "does NOT send a duplicate failure email when one already exists" do
      _user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)
      dunning_event_for(sub,
                        event_type: described_class::DUNNING_FAILURE_EVENT,
                        created_at: 1.hour.ago)

      described_class.new.perform

      expect(
        sub.subscription_events.where(event_type: described_class::DUNNING_FAILURE_EVENT).count
      ).to eq(1)
    end

    it "does NOT send a duplicate reminder when one already exists" do
      _user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)
      dunning_event_for(sub,
                        event_type: described_class::DUNNING_FAILURE_EVENT,
                        created_at: 4.days.ago)
      dunning_event_for(sub,
                        event_type: described_class::DUNNING_REMINDER_EVENT,
                        created_at: 1.hour.ago)

      expect {
        described_class.new.perform
      }.not_to have_enqueued_mail(SubscriptionMailer)
    end

    it "exercises the localized dunning path (uk locale)" do
      user = create(:user, plan: pro_plan, locale: "uk")
      sub  = create(:subscription, :past_due, user: user, plan: pro_plan)

      expect {
        described_class.new.perform
      }.to have_enqueued_mail(SubscriptionMailer, :payment_failure).with(sub)
    end
  end

  # Idempotency

  describe "idempotency" do
    it "processes lapsed active rows on first run and zero on second run" do
      _user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      Subscription.where(id: sub.id).update_all(period_end: 48.hours.ago)

      first_result  = described_class.new.perform
      second_result = described_class.new.perform

      expect(sub.reload.state).to eq("expired")
      # Second run is a no-op (already expired — excluded by state scope)
      expect(
        SubscriptionEvent.where(subscription: sub, event_type: "expired").count
      ).to eq(1)
    end

    it "sends dunning email once and does not double-send on repeated runs" do
      _user, sub = subscribed_user_with([ :past_due ], plan: pro_plan)

      described_class.new.perform
      described_class.new.perform

      expect(
        sub.subscription_events.where(event_type: described_class::DUNNING_FAILURE_EVENT).count
      ).to eq(1)
    end
  end

  # non-destructive revert

  describe "non-destructive revert to Free" do
    it "expires the subscription but does NOT delete the user's devices" do
      user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      device = create(:device, user: user)
      Subscription.where(id: sub.id).update_all(period_end: 48.hours.ago)

      described_class.new.perform

      expect(sub.reload.state).to eq("expired")
      expect(user.reload.plan.name).to eq("free")
      expect(Device.exists?(device.id)).to be(true)
    end

    it "does not delete the user record itself" do
      user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      Subscription.where(id: sub.id).update_all(period_end: 48.hours.ago)

      described_class.new.perform

      expect(User.exists?(user.id)).to be(true)
    end
  end

  # Pass 5: sweep_stale_pending

  describe "Pass 5: sweep_stale_pending" do
    it "deletes a pending sub older than PENDING_TTL" do
      user = create(:user, plan: pro_plan)
      sub  = create(:subscription, user: user, plan: pro_plan, state: :pending)
      Subscription.where(id: sub.id).update_all(created_at: 48.hours.ago)

      described_class.new.perform

      expect(Subscription.exists?(sub.id)).to be(false)
    end

    it "leaves a pending sub younger than PENDING_TTL untouched" do
      user = create(:user, plan: pro_plan)
      sub  = create(:subscription, user: user, plan: pro_plan, state: :pending)
      Subscription.where(id: sub.id).update_all(created_at: 1.hour.ago)

      described_class.new.perform

      expect(Subscription.exists?(sub.id)).to be(true)
    end

    it "does NOT delete an aged active sub (only :pending is in scope)" do
      _user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      Subscription.where(id: sub.id).update_all(created_at: 48.hours.ago)

      described_class.new.perform

      expect(Subscription.exists?(sub.id)).to be(true)
    end
  end

  # Pass 6 — sweep_stale_upgrading

  describe "Pass 6: sweep_stale_upgrading" do
    it "cancels an :upgrading row whose updated_at is beyond the grace window" do
      user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      sub.mark_upgrading!
      Subscription.where(id: sub.id).update_all(updated_at: 48.hours.ago)

      described_class.new.perform

      expect(sub.reload.state).to eq("cancelled")
    end

    it "does NOT revert user.plan_id to Free (paid time preserved)" do
      user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      sub.mark_upgrading!
      Subscription.where(id: sub.id).update_all(updated_at: 48.hours.ago)

      described_class.new.perform

      user.reload
      expect(user.plan_id).to eq(pro_plan.id)
      expect(user.plan.name).to eq("pro")
    end

    it "appends a cancelled_from_upgrading event with reason upgrading_grace_window_elapsed" do
      _user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      sub.mark_upgrading!
      Subscription.where(id: sub.id).update_all(updated_at: 48.hours.ago)

      described_class.new.perform

      ev = sub.subscription_events.find_by(event_type: "cancelled_from_upgrading")
      expect(ev).to be_present
      expect(ev.from_state).to eq("upgrading")
      expect(ev.to_state).to eq("cancelled")
      expect(ev.metadata["reason"]).to eq("upgrading_grace_window_elapsed")
    end

    it "leaves a recent :upgrading row (inside grace window) untouched" do
      user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      sub.mark_upgrading!
      Subscription.where(id: sub.id).update_all(updated_at: 1.hour.ago)

      described_class.new.perform

      expect(sub.reload.state).to eq("upgrading")
      expect(user.reload.plan_id).to eq(pro_plan.id)
    end
  end

  # Pass 7 — expire_lapsed_cancelled

  describe "Pass 7: expire_lapsed_cancelled" do
    it "expires a lapsed :cancelled row with no live replacement and reverts user to Free" do
      user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      sub.cancel!
      Subscription.where(id: sub.id).update_all(period_end: 48.hours.ago)

      described_class.new.perform

      expect(sub.reload.state).to eq("expired")
      expect(user.reload.plan.name).to eq("free")
    end

    it "writes an expired event with reason cancelled_period_end_elapsed and reverted_to_free: true when no replacement" do
      _user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      sub.cancel!
      Subscription.where(id: sub.id).update_all(period_end: 48.hours.ago)

      described_class.new.perform

      ev = sub.subscription_events.find_by(event_type: "expired", from_state: "cancelled")
      expect(ev).to be_present
      expect(ev.metadata["reason"]).to eq("cancelled_period_end_elapsed")
      expect(ev.metadata["reverted_to_free"]).to be(true)
    end

    it "expires a lapsed :cancelled row but does NOT revert user.plan_id when a live replacement exists" do
      adv = advanced_plan
      user = create(:user, plan: adv)
      # old cancelled row (lapsed)
      old_sub = create(:subscription, :active, user: user, plan: pro_plan)
      old_sub.cancel!
      Subscription.where(id: old_sub.id).update_all(period_end: 48.hours.ago)
      # live replacement subscription
      _new_sub = create(:subscription, :active, user: user, plan: adv)

      described_class.new.perform

      expect(old_sub.reload.state).to eq("expired")
      user.reload
      expect(user.plan_id).to eq(adv.id)
    end

    it "writes reverted_to_free: false on the event when a live replacement exists" do
      adv = advanced_plan
      user = create(:user, plan: adv)
      old_sub = create(:subscription, :active, user: user, plan: pro_plan)
      old_sub.cancel!
      Subscription.where(id: old_sub.id).update_all(period_end: 48.hours.ago)
      _new_sub = create(:subscription, :active, user: user, plan: adv)

      described_class.new.perform

      ev = old_sub.subscription_events.find_by(event_type: "expired", from_state: "cancelled")
      expect(ev).to be_present
      expect(ev.metadata["reverted_to_free"]).to be(false)
    end

    it "does not expire a :cancelled row whose period_end is still in the future" do
      user, sub = subscribed_user_with([ :active ], plan: pro_plan)
      sub.cancel!
      # period_end is 1.month.from_now (set by the :active trait) — well inside window

      described_class.new.perform

      expect(sub.reload.state).to eq("cancelled")
      expect(user.reload.plan_id).to eq(pro_plan.id)
    end
  end

  # Comp expiry via Pass 2

  describe "Comp expiry via Pass 2: expire_lapsed_active" do
    it "expires a comp subscription (nil liqpay_token) when period_end lapses" do
      user = create(:user, plan: pro_plan)
      comp_sub = create(:subscription, :active,
                        user:         user,
                        plan:         pro_plan,
                        liqpay_token: nil)
      Subscription.where(id: comp_sub.id).update_all(period_end: 48.hours.ago)

      described_class.new.perform

      expect(comp_sub.reload.state).to eq("expired")
    end

    it "reverts the user to Free after comp subscription expires" do
      user = create(:user, plan: pro_plan)
      comp_sub = create(:subscription, :active,
                        user:         user,
                        plan:         pro_plan,
                        liqpay_token: nil)
      Subscription.where(id: comp_sub.id).update_all(period_end: 48.hours.ago)

      described_class.new.perform

      expect(user.reload.plan.name).to eq("free")
    end

    it "appends an expired event with reason grace_window_elapsed for a comp row" do
      user = create(:user, plan: pro_plan)
      comp_sub = create(:subscription, :active,
                        user:         user,
                        plan:         pro_plan,
                        liqpay_token: nil)
      Subscription.where(id: comp_sub.id).update_all(period_end: 48.hours.ago)

      described_class.new.perform

      ev = comp_sub.subscription_events.find_by(event_type: "expired")
      expect(ev).to be_present
      expect(ev.metadata["reason"]).to eq("grace_window_elapsed")
    end
  end
end
