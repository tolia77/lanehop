# frozen_string_literal: true

class SubscriptionMailer < ApplicationMailer
  # Re-subscribe URL built from the backend-controlled FRONTEND_BASE_URL env var.
  # The path `/subscription` is the cross-phase contract Phase 33 must honor.
  RESUBSCRIBE_PATH = "/subscription"

  def payment_failure(subscription)
    @subscription    = subscription
    @user            = subscription.user
    @resubscribe_url = "#{ENV.fetch("FRONTEND_BASE_URL", "http://localhost:5175")}#{RESUBSCRIBE_PATH}"

    I18n.with_locale(@user.locale || :en) do
      mail(
        to:      @user.email,
        subject: t("subscription_mailer.payment_failure.subject")
      )
    end
  end

  def payment_reminder(subscription)
    @subscription    = subscription
    @user            = subscription.user
    @resubscribe_url = "#{ENV.fetch("FRONTEND_BASE_URL", "http://localhost:5175")}#{RESUBSCRIBE_PATH}"

    I18n.with_locale(@user.locale || :en) do
      mail(
        to:      @user.email,
        subject: t("subscription_mailer.payment_reminder.subject")
      )
    end
  end
end
