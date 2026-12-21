# frozen_string_literal: true

require "rails_helper"

RSpec.describe SubscriptionMailer, type: :mailer do
  let(:user)         { create(:user) }
  let(:subscription) { create(:subscription, :past_due, user: user) }

  describe "#payment_failure" do
    let(:mail) { described_class.payment_failure(subscription) }

    it "sends to the subscriber's email" do
      expect(mail.to).to eq([user.email])
    end

    it "renders a non-blank subject" do
      expect(mail.subject).to be_present
    end

    it "subject matches the en.yml i18n key" do
      expect(mail.subject).to eq(I18n.t("subscription_mailer.payment_failure.subject", locale: :en))
    end

    it "body includes the re-subscribe link path" do
      expect(mail.body.encoded).to include("/subscription")
    end
  end

  describe "#payment_reminder" do
    let(:mail) { described_class.payment_reminder(subscription) }

    it "sends to the subscriber's email" do
      expect(mail.to).to eq([user.email])
    end

    it "renders a non-blank subject" do
      expect(mail.subject).to be_present
    end

    it "body includes the re-subscribe link path" do
      expect(mail.body.encoded).to include("/subscription")
    end
  end

  describe "locale handling" do
    context "when user locale is 'uk'" do
      let(:uk_user)         { create(:user, locale: "uk") }
      let(:uk_subscription) { create(:subscription, :past_due, user: uk_user) }

      it "renders the payment_failure subject in Ukrainian" do
        mail = described_class.payment_failure(uk_subscription)
        expect(mail.subject).to eq(I18n.t("subscription_mailer.payment_failure.subject", locale: :uk))
      end
    end

    context "when user locale is nil (fallback to :en)" do
      it "does not raise and renders an en subject" do
        # The DB enforces not-null on locale, but the || :en guard in the mailer
        # protects against in-memory nil (e.g., object built without locale).
        # Simulate by building a subscription with a regular user then stub locale.
        sub   = create(:subscription, :past_due, user: user)
        allow(user).to receive(:locale).and_return(nil)
        mail  = described_class.payment_failure(sub)
        expect(mail.subject).to eq(I18n.t("subscription_mailer.payment_failure.subject", locale: :en))
      end
    end
  end
end
