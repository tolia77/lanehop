# frozen_string_literal: true

# SubscriptionReconciliationJob
# -----------------------------
# Daily Solid Queue sweep that keeps subscription state correct independently of
# LiqPay callbacks.  Five passes per run:
#
#   Pass 1 — apply_scheduled_downgrades (D-01)
#     Active subscriptions past the grace window with a scheduled_plan_id have
#     the downgrade applied: plan flipped, period rolled forward 1 month, event
#     appended.
#
#   Pass 2 — expire_lapsed_active (BILL-01)
#     Active subscriptions past the grace window with no scheduled downgrade
#     are expired and the user reverted to the Free plan.
#
#   Pass 3 — expire_aged_past_due (BILL-02)
#     Past-due subscriptions whose most-recent past_due event is older than
#     PAST_DUE_DAYS are expired and the user reverted to the Free plan.
#
#   Pass 4 — send_dunning_emails (BILL-03)
#     Past-due subscriptions receive a day-0 payment-failure email and, after
#     REMINDER_DELAY, a reminder.  Deduplication is event-based (no re-send if
#     the corresponding dunning event already exists).
#
#   Pass 5 — sweep_stale_pending (PAY-01)
#     Pending subscriptions older than PENDING_TTL are abandoned checkouts: a
#     pending row is created at /checkout but only the LiqPay webhook activates
#     it, so a closed payment page strands the row forever.  These carry no
#     liqpay_token and are never anyone's current plan, so they are deleted
#     outright (no event written — there is no state to transition).
#
# Design invariants
#   - All state mutations go through named transition methods (expire! /
#     extend_period!) — no raw state assignment is used.
#   - Revert-to-Free only flips users.plan_id + subscription state; no user
#     resources are deleted (D-02).
#   - All four passes are scoped to the expected state, so re-runs are naturally
#     idempotent (already-expired / already-emailed rows fall out of scope).
#   - Past-due age is measured from the subscription_events clock anchor written
#     by mark_past_due! — no extra DB column is required (D-04).
class SubscriptionReconciliationJob < ApplicationJob
  queue_as :default

  # ---------------------------------------------------------------------------
  # Tuneable constants
  # ---------------------------------------------------------------------------

  # Grace window after period_end before an active subscription is expired.
  # 36 hours is a conservative assumption — LiqPay has no documented callback
  # SLA.  Adjust here if a tighter or looser window is required.
  GRACE_WINDOW = 36.hours

  # Number of days a subscription may remain in past_due state (from the
  # past_due clock-anchor event) before it is forcibly expired.
  PAST_DUE_DAYS = 7

  # Delay after the initial payment-failure email before a reminder is sent.
  REMINDER_DELAY = 3.days

  # Age after which an unpaid :pending subscription (abandoned checkout) is
  # swept.  Comfortably longer than the ~45s checkout-return poll window (D-07),
  # so a payment still in flight is never deleted out from under the webhook.
  PENDING_TTL = 24.hours

  # event_type string constants shared between write and dedup-read to avoid
  # typo mismatches.
  DUNNING_FAILURE_EVENT  = "dunning_email_failure"
  DUNNING_REMINDER_EVENT = "dunning_email_reminder"

  # ---------------------------------------------------------------------------
  # Entry point
  # ---------------------------------------------------------------------------

  def perform
    apply_scheduled_downgrades
    expire_lapsed_active
    expire_aged_past_due
    send_dunning_emails
    sweep_stale_pending
    sweep_stale_upgrading
    expire_lapsed_cancelled
  end

  private

  # ---------------------------------------------------------------------------
  # Pass 1: apply scheduled downgrades (D-01)
  # ---------------------------------------------------------------------------
  # Active subscriptions whose period_end is past the grace window AND which
  # carry a scheduled_plan_id have their downgrade applied now.  The period is
  # rolled forward one month from the existing period_end (honouring the paid
  # boundary) and an event is appended.
  #
  # extend_period! is safe here because these rows are confirmed :active, not
  # :past_due (Pitfall 2 from research).
  def apply_scheduled_downgrades
    count = 0

    Subscription
      .where(state: :active)
      .where("period_end < ?", GRACE_WINDOW.ago)
      .where.not(scheduled_plan_id: nil)
      .find_each do |sub|
        from_plan = sub.plan_id

        sub.update!(plan_id: sub.scheduled_plan_id, scheduled_plan_id: nil)
        sub.extend_period!(period_end: sub.period_end + 1.month)
        sub.user.update!(plan_id: sub.plan_id)

        sub.subscription_events.create!(
          user_id:    sub.user_id,
          event_type: "downgrade_applied",
          from_state: "active",
          to_state:   "active",
          metadata:   { from_plan_id: from_plan, to_plan_id: sub.plan_id }
        )

        count += 1
      end

    Rails.logger.info "[SubscriptionReconciliation] applied #{count} scheduled downgrades" if count.positive?
  end

  # ---------------------------------------------------------------------------
  # Pass 2: expire lapsed active subscriptions (BILL-01)
  # ---------------------------------------------------------------------------
  # Active subscriptions past the grace window with no scheduled downgrade are
  # expired and their user reverted to Free.  Only plan_id + state are changed
  # — no user resources are deleted (D-02).
  def expire_lapsed_active
    count = 0

    Subscription
      .where(state: :active)
      .where("period_end < ?", GRACE_WINDOW.ago)
      .where(scheduled_plan_id: nil)
      .find_each do |sub|
        from = sub.state

        sub.expire!
        sub.user.update!(plan_id: Plan.free.id)

        sub.subscription_events.create!(
          user_id:    sub.user_id,
          event_type: "expired",
          from_state: from,
          to_state:   "expired",
          metadata:   { reason: "grace_window_elapsed" }
        )

        count += 1
      end

    Rails.logger.info "[SubscriptionReconciliation] expired #{count} lapsed active subscriptions" if count.positive?
  end

  # ---------------------------------------------------------------------------
  # Pass 3: expire aged past-due subscriptions (BILL-02)
  # ---------------------------------------------------------------------------
  # Uses the subscription_events clock anchor written by mark_past_due! to find
  # subscriptions whose most-recent past_due event is older than PAST_DUE_DAYS.
  # No separate column is needed (D-04).
  def expire_aged_past_due
    aged_ids = SubscriptionEvent
                 .where(to_state: "past_due")
                 .group(:subscription_id)
                 .having("MAX(created_at) < ?", PAST_DUE_DAYS.days.ago)
                 .pluck(:subscription_id)

    return if aged_ids.empty?

    count = 0

    Subscription
      .where(id: aged_ids, state: :past_due)
      .find_each do |sub|
        sub.expire!
        sub.user.update!(plan_id: Plan.free.id)

        sub.subscription_events.create!(
          user_id:    sub.user_id,
          event_type: "expired",
          from_state: "past_due",
          to_state:   "expired",
          metadata:   { reason: "7_day_past_due_grace_elapsed" }
        )

        count += 1
      end

    Rails.logger.info "[SubscriptionReconciliation] expired #{count} aged past-due subscriptions" if count.positive?
  end

  # ---------------------------------------------------------------------------
  # Pass 4: send dunning emails (BILL-03)
  # ---------------------------------------------------------------------------
  # For each past-due subscription:
  #   - If no dunning_email_failure event exists → send day-0 failure email +
  #     append the event (inside a transaction so re-runs see the prior send).
  #   - Else if the failure event is >= REMINDER_DELAY old and no reminder event
  #     exists → send reminder + append the event.
  #
  # Event-based dedup (D-07, T-32-09): events are written inside the same
  # transaction as the deliver_later enqueue, so a job retry sees the prior
  # event and skips the send.
  #
  # deliver_later is used (not deliver_now) to decouple SMTP latency from the
  # sweep loop and to avoid surfacing recipient addresses in this job's logs
  # (T-32-12).
  def send_dunning_emails
    count = 0

    Subscription.where(state: :past_due).find_each do |sub|
      ActiveRecord::Base.transaction do
        if !sub.subscription_events.exists?(event_type: DUNNING_FAILURE_EVENT)
          sub.subscription_events.create!(
            user_id:    sub.user_id,
            event_type: DUNNING_FAILURE_EVENT,
            from_state: "past_due",
            to_state:   "past_due",
            metadata:   { sent_at: Time.current.iso8601 }
          )
          SubscriptionMailer.payment_failure(sub).deliver_later
          count += 1

        else
          failure_event = sub.subscription_events
                             .where(event_type: DUNNING_FAILURE_EVENT)
                             .order(:created_at)
                             .first

          if failure_event &&
             failure_event.created_at < REMINDER_DELAY.ago &&
             !sub.subscription_events.exists?(event_type: DUNNING_REMINDER_EVENT)

            sub.subscription_events.create!(
              user_id:    sub.user_id,
              event_type: DUNNING_REMINDER_EVENT,
              from_state: "past_due",
              to_state:   "past_due",
              metadata:   { sent_at: Time.current.iso8601 }
            )
            SubscriptionMailer.payment_reminder(sub).deliver_later
            count += 1
          end
        end
      end
    end

    Rails.logger.info "[SubscriptionReconciliation] sent #{count} dunning emails" if count.positive?
  end

  # ---------------------------------------------------------------------------
  # Pass 5: sweep stale pending subscriptions (PAY-01)
  # ---------------------------------------------------------------------------
  # Pending rows are checkout-in-progress: created at /checkout, activated only
  # by the LiqPay webhook.  A row older than PENDING_TTL is an abandoned
  # checkout — it has no liqpay_token, is never presented as a current plan,
  # and references no live LiqPay subscription, so it is deleted outright.
  #
  # delete_all (not destroy_all) is intentional: there is no state transition to
  # record and no dependent rows to cascade (a pending row never accrues
  # subscription_events).  Scoping to :pending keeps re-runs idempotent.
  def sweep_stale_pending
    count = Subscription
              .where(state: :pending)
              .where("created_at < ?", PENDING_TTL.ago)
              .delete_all

    Rails.logger.info "[SubscriptionReconciliation] swept #{count} stale pending subscriptions" if count.positive?
  end

  # ---------------------------------------------------------------------------
  # Pass 6: cancel stale upgrading subscriptions (REL-05)
  # ---------------------------------------------------------------------------
  # An :upgrading subscription is a previously ACTIVE, PAID subscription whose
  # owner started an upgrade checkout (perform_upgrade calls mark_upgrading! on
  # the active row).  The current period on the old plan is already paid through
  # period_end.  If the LiqPay unsubscribe callback never arrives (abandoned
  # checkout tab + webhook loss) the row is stuck in :upgrading indefinitely.
  #
  # Convergence target: the SAME state the missed unsubscribe callback would
  # have produced — :cancelled, with the user's plan retained until period_end
  # (D-13 / Pitfall 3, ProcessLiqPayCallback#handle_unsubscribe).  DO NOT touch
  # user.plan_id here: reverting to Free immediately would destroy paid time.
  # Lapsed cancelled rows are reverted to Free by expire_lapsed_cancelled
  # (Pass 7) only after period_end + GRACE_WINDOW has passed.
  #
  # GRACE_WINDOW (36h) is applied to updated_at rather than period_end because
  # upgrading rows may not have a valid period_end yet.  36h is far beyond any
  # real LiqPay callback latency (minutes), so no valid in-flight upgrade can be
  # swept by this pass (Pitfall 5).
  def sweep_stale_upgrading
    count = 0

    Subscription
      .where(state: :upgrading)
      .where("updated_at < ?", GRACE_WINDOW.ago)
      .find_each do |sub|
        sub.cancel!

        sub.subscription_events.create!(
          user_id:    sub.user_id,
          event_type: "cancelled_from_upgrading",
          from_state: "upgrading",
          to_state:   "cancelled",
          metadata:   { reason: "upgrading_grace_window_elapsed" }
        )

        count += 1
      end

    Rails.logger.info "[SubscriptionReconciliation] cancelled #{count} stale upgrading subscriptions" if count.positive?
  end

  # ---------------------------------------------------------------------------
  # Pass 7: expire lapsed cancelled subscriptions
  # ---------------------------------------------------------------------------
  # Cancelled rows keep the user's paid plan until period_end (D-13):
  # handle_unsubscribe's comment defers the Free revert to "the period-end job",
  # but Pass 2 only sweeps :active rows, so nothing ever reverted a cancelled
  # row.  This pass closes that gap — once period_end + GRACE_WINDOW has
  # passed, the paid time is fully consumed and the row is expired.  It never
  # fires before period_end, so no paid time is ever destroyed.
  #
  # The Free revert is skipped when the user holds another live subscription
  # (active / upgrading / past_due): upgrade flows leave a cancelled old row
  # behind while a NEW subscription carries the user's current plan, and that
  # plan must not be clobbered when the old row lapses.
  def expire_lapsed_cancelled
    count = 0

    Subscription
      .where(state: :cancelled)
      .where("period_end < ?", GRACE_WINDOW.ago)
      .find_each do |sub|
        has_live_replacement = Subscription
                                 .where(user_id: sub.user_id, state: [ :active, :upgrading, :past_due ])
                                 .where.not(id: sub.id)
                                 .exists?

        sub.expire!
        sub.user.update!(plan_id: Plan.free.id) unless has_live_replacement

        sub.subscription_events.create!(
          user_id:    sub.user_id,
          event_type: "expired",
          from_state: "cancelled",
          to_state:   "expired",
          metadata:   { reason: "cancelled_period_end_elapsed", reverted_to_free: !has_live_replacement }
        )

        count += 1
      end

    Rails.logger.info "[SubscriptionReconciliation] expired #{count} lapsed cancelled subscriptions" if count.positive?
  end
end
