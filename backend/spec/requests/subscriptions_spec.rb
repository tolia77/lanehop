# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "/subscriptions", type: :request do
  include AuthHelpers

  let(:password) { "Password123" }
  let!(:free_plan)     { Plan.find_by(name: "free")     || create(:plan, :free) }
  let!(:pro_plan)      { Plan.find_by(name: "pro")      || create(:plan) }
  let!(:advanced_plan) { Plan.find_by(name: "advanced") || create(:plan, :advanced) }
  let!(:user)          { create(:user, plan: free_plan, password: password) }

  def auth_for(u)
    signed = sign_in_user(u, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  # Stub LiqPay ENV keys so LiqPayClient.new doesn't raise in checkout tests.
  # Sets both [] and fetch variants so the controller guard and client both work.
  def with_liqpay_keys
    allow(ENV).to receive(:[]).and_call_original
    allow(ENV).to receive(:[]).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
    allow(ENV).to receive(:fetch).and_call_original
    allow(ENV).to receive(:fetch).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
    allow(ENV).to receive(:fetch).with("LIQPAY_PRIVATE_KEY").and_return("test_priv")
    allow(ENV).to receive(:fetch).with("LIQPAY_SANDBOX", "0").and_return("0")
  end

  # POST /subscriptions/checkout

  describe "POST /subscriptions/checkout" do
    context "when LiqPay keys are configured" do
      before { with_liqpay_keys }

      context "with a paid plan" do
        it "returns 200 with data, signature, and action_url" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          expect(response).to have_http_status(:ok)
          data = expect_success_envelope
          expect(data).to have_key("data")
          expect(data).to have_key("signature")
          expect(data).to have_key("action_url")
        end

        it "creates a pending subscription row" do
          headers = auth_for(user)
          expect {
            post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          }.to change(Subscription, :count).by(1)

          sub = user.subscriptions.last
          expect(sub.state).to eq("pending")
        end

        it "sets liqpay_order_id to the subscription's own UUID" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          sub = user.subscriptions.last
          expect(sub.liqpay_order_id).to eq(sub.id)
        end

        it "assigns the subscription to current_user with the chosen plan" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          sub = user.subscriptions.last
          expect(sub.user_id).to eq(user.id)
          expect(sub.plan_id).to eq(pro_plan.id)
        end

        it "never sets the subscription state to active" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          sub = user.subscriptions.last
          expect(sub.state).not_to eq("active")
        end

        it "does not change current_user.plan (sole-activation-path invariant)" do
          headers = auth_for(user)
          original_plan_id = user.plan_id
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          expect(user.reload.plan_id).to eq(original_plan_id)
        end

        it "does not include the private key in the response" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          body = response.body
          expect(body).not_to include("test_priv")
          expect(body).not_to include("LIQPAY_PRIVATE_KEY")
        end

        it "action_url is the LiqPay checkout URL" do
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          data = expect_success_envelope
          expect(data["action_url"]).to eq("https://www.liqpay.ua/api/3/checkout")
        end

        it "sends subscribe_date_start in LiqPay's required 'YYYY-MM-DD HH:MM:SS' format" do
          # LiqPay rejects ISO-8601 with err_code "Wrong date format. Use 2016-12-31 00:00:00".
          headers = auth_for(user)
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
          data = expect_success_envelope
          decoded = JSON.parse(Base64.strict_decode64(data["data"]))
          expect(decoded["subscribe_date_start"]).to match(/\A\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\z/)
        end

        it "returns 401 without auth headers" do
          post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, as: :json
          expect(response).to have_http_status(:unauthorized)
          expect_error_envelope(code: "unauthorized")
        end

        # result_url is attacker-controllable and signed into the blob, so it
        # must be validated against a host allowlist before signing (open-redirect guard).
        context "result_url validation" do
          def signed_result_url(response)
            data = JSON.parse(response.body)["data"]["data"]
            JSON.parse(Base64.decode64(data))["result_url"]
          end

          it "includes an allowlisted-host result_url in the signed blob" do
            headers = auth_for(user)
            post checkout_subscriptions_path,
                 params: { plan_id: pro_plan.id, result_url: "https://app.kokhan.me/billing/done" },
                 headers: headers, as: :json
            expect(signed_result_url(response)).to eq("https://app.kokhan.me/billing/done")
          end

          it "drops a result_url whose host is not allowlisted (open-redirect guard)" do
            headers = auth_for(user)
            post checkout_subscriptions_path,
                 params: { plan_id: pro_plan.id, result_url: "https://evil.example.com/phish" },
                 headers: headers, as: :json
            expect(signed_result_url(response)).to be_nil
          end

          it "drops a malformed result_url" do
            headers = auth_for(user)
            post checkout_subscriptions_path,
                 params: { plan_id: pro_plan.id, result_url: "javascript:alert(1)" },
                 headers: headers, as: :json
            expect(signed_result_url(response)).to be_nil
          end
        end
      end

      context "with the free plan" do
        it "returns 422 and creates no subscription row" do
          headers = auth_for(user)
          expect {
            post checkout_subscriptions_path, params: { plan_id: free_plan.id }, headers: headers, as: :json
          }.not_to change(Subscription, :count)

          expect(response).to have_http_status(:unprocessable_entity)
          expect_error_envelope(code: "validation_failed")
        end
      end
    end

    context "when LiqPay keys are missing" do
      before do
        allow(ENV).to receive(:[]).and_call_original
        allow(ENV).to receive(:[]).with("LIQPAY_PUBLIC_KEY").and_return(nil)
      end

      it "returns 503 service_unavailable" do
        headers = auth_for(user)
        post checkout_subscriptions_path, params: { plan_id: pro_plan.id }, headers: headers, as: :json
        expect(response).to have_http_status(:service_unavailable)
        expect_error_envelope(code: "service_unavailable")
      end
    end
  end

  # GET /subscriptions/status

  describe "GET /subscriptions/status" do
    it "returns 401 without auth headers" do
      get status_subscriptions_path, as: :json
      expect(response).to have_http_status(:unauthorized)
      expect_error_envelope(code: "unauthorized")
    end

    context "when user has no subscription" do
      it "returns 404 with a stable error body" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        expect(response).to have_http_status(:not_found)
        expect_error_envelope(code: "not_found")
      end
    end

    context "when user has only a pending subscription" do
      # A pending row is a checkout-in-progress that has not been paid for. It must never
      # be presented as the user's current plan — the endpoint returns 404 (treated as
      # "on Free / no subscription") until the webhook activates the row.
      let!(:subscription) do
        sub = create(:subscription, user: user, plan: pro_plan, state: :pending)
        sub.update!(liqpay_order_id: sub.id)
        sub
      end

      it "returns 404 (pending checkout is not the current plan)" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        expect(response).to have_http_status(:not_found)
        expect_error_envelope(code: "not_found")
      end
    end

    context "when user has an active subscription with a scheduled downgrade" do
      let!(:subscription) do
        sub = create(:subscription, user: user, plan: pro_plan, state: :active,
                     scheduled_plan: free_plan,
                     period_end: 1.month.from_now)
        sub.update!(liqpay_order_id: sub.id)
        sub
      end

      it "returns the six contract fields" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        data = expect_success_envelope
        expect(data).to have_key("state")
        expect(data).to have_key("plan_name")
        expect(data).to have_key("period_end")
        expect(data).to have_key("scheduled_plan")
        expect(data).to have_key("price")
        expect(data).to have_key("currency")
      end

      it "returns correct values for the active row" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        data = expect_success_envelope
        expect(data["plan_name"]).to eq("pro")
        expect(data["price"]).to eq(19900)
        expect(data["currency"]).to eq("UAH")
      end

      it "returns the scheduled_plan name" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        data = expect_success_envelope
        expect(data["scheduled_plan"]).to eq("free")
        expect(data["state"]).to eq("active")
      end

      it "returns period_end" do
        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        data = expect_success_envelope
        expect(data["period_end"]).to be_present
      end
    end

    context "when user has multiple subscriptions" do
      it "returns the most recently created one" do
        old_sub = create(:subscription, user: user, plan: pro_plan, state: :cancelled,
                         created_at: 2.months.ago)
        old_sub.update!(liqpay_order_id: old_sub.id)

        new_sub = create(:subscription, user: user, plan: advanced_plan, state: :active,
                         created_at: 1.day.ago)
        new_sub.update!(liqpay_order_id: new_sub.id)

        headers = auth_for(user)
        get status_subscriptions_path, headers: headers, as: :json
        data = expect_success_envelope
        expect(data["plan_name"]).to eq("advanced")
        expect(data["state"]).to eq("active")
      end
    end
  end

  # DELETE /subscriptions/cancel

  describe "DELETE /subscriptions/cancel" do
    let!(:active_sub) do
      sub = create(:subscription, user: user, plan: pro_plan, state: :active,
                   period_end: 1.month.from_now)
      sub.update!(liqpay_order_id: sub.id, liqpay_token: "tok_#{SecureRandom.hex(4)}")
      sub
    end

    context "when authenticated with an active subscription" do
      before { with_liqpay_keys }

      it "returns 200 with cancellation_requested status" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        headers = auth_for(user)
        delete cancel_subscriptions_path, headers: headers, as: :json
        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data["status"]).to eq("cancellation_requested")
      end

      it "transitions the subscription to cancelled" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        headers = auth_for(user)
        delete cancel_subscriptions_path, headers: headers, as: :json
        expect(active_sub.reload.state).to eq("cancelled")
      end

      it "does not revert current_user.plan to free (period-end job handles that)" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        original_plan_id = user.plan_id
        headers = auth_for(user)
        delete cancel_subscriptions_path, headers: headers, as: :json
        expect(user.reload.plan_id).to eq(original_plan_id)
      end

      it "calls LiqPay api_call with unsubscribe and the subscription order_id" do
        expect_any_instance_of(LiqPayClient).to receive(:api_call)
          .with("unsubscribe", "order_id" => active_sub.liqpay_order_id)
          .and_return({ "status" => "ok" })
        headers = auth_for(user)
        delete cancel_subscriptions_path, headers: headers, as: :json
      end

      context "when LiqPay API call fails" do
        it "returns 502 bad_gateway" do
          allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::Error)
          headers = auth_for(user)
          delete cancel_subscriptions_path, headers: headers, as: :json
          expect(response).to have_http_status(:bad_gateway)
          expect_error_envelope(code: "upstream_unavailable")
        end

        it "does not transition subscription state (row left untouched)" do
          allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::Error)
          headers = auth_for(user)
          delete cancel_subscriptions_path, headers: headers, as: :json
          expect(active_sub.reload.state).to eq("active")
        end
      end
    end

    context "when the subscription belongs to another user" do
      before { with_liqpay_keys }

      let!(:other_user) { create(:user, plan: free_plan, password: password) }
      let!(:other_sub) do
        sub = create(:subscription, user: other_user, plan: pro_plan, state: :active,
                     period_end: 1.month.from_now)
        sub.update!(liqpay_order_id: sub.id)
        sub
      end

      it "returns 404 for the requesting user (who has no active sub)" do
        # user has an active sub themselves; delete active_sub to simulate no active sub
        active_sub.update!(state: :cancelled)
        expect_any_instance_of(LiqPayClient).not_to receive(:api_call)
        headers = auth_for(user)
        delete cancel_subscriptions_path, headers: headers, as: :json
        expect(response).to have_http_status(:not_found)
      end

      it "does not cancel the other user's subscription" do
        # user has no active sub; other_user has one — other_user's sub must be untouched
        active_sub.update!(state: :cancelled)
        headers = auth_for(user)
        delete cancel_subscriptions_path, headers: headers, as: :json
        expect(other_sub.reload.state).to eq("active")
      end
    end

    context "when user has no active subscription" do
      it "returns 404 with an error body" do
        # active_sub is active by default; put it in cancelled
        active_sub.update!(state: :cancelled)
        headers = auth_for(user)
        delete cancel_subscriptions_path, headers: headers, as: :json
        expect(response).to have_http_status(:not_found)
        expect_error_envelope(code: "not_found")
      end

      it "makes no LiqPay API call" do
        active_sub.update!(state: :cancelled)
        expect_any_instance_of(LiqPayClient).not_to receive(:api_call)
        headers = auth_for(user)
        delete cancel_subscriptions_path, headers: headers, as: :json
      end
    end

    context "when not authenticated" do
      it "returns 401" do
        delete cancel_subscriptions_path, as: :json
        expect(response).to have_http_status(:unauthorized)
        expect_error_envelope(code: "unauthorized")
      end
    end
  end

  # POST /subscriptions/upgrade-downgrade

  describe "POST /subscriptions/upgrade-downgrade" do
    let!(:business_plan) { Plan.find_by(name: "business") || create(:plan, :business) }

    let!(:active_sub) do
      sub = create(:subscription, user: user, plan: pro_plan, state: :active,
                   period_end: 1.month.from_now)
      sub.update!(liqpay_order_id: sub.id)
      sub
    end

    before { with_liqpay_keys }

    # UPGRADE branch (target price > current price)

    context "when upgrading (advanced > pro)" do
      let(:target_plan) { advanced_plan }

      it "returns 200 with a checkout blob" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        allow_any_instance_of(LiqPayClient).to receive(:checkout_params).and_return({
          "data" => "encoded", "signature" => "sig", "action_url" => "https://www.liqpay.ua/api/3/checkout"
        })
        headers = auth_for(user)
        post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
             headers: headers, as: :json
        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data).to have_key("data")
        expect(data).to have_key("signature")
      end

      it "sets the active subscription to upgrading BEFORE calling unsubscribe" do
        call_order = []
        allow_any_instance_of(Subscription).to receive(:mark_upgrading!).and_wrap_original do |method, *args|
          call_order << :mark_upgrading
          method.call(*args)
        end
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_wrap_original do |method, *args|
          call_order << :api_call
          { "status" => "ok" }
        end
        allow_any_instance_of(LiqPayClient).to receive(:checkout_params).and_return({
          "data" => "encoded", "signature" => "sig", "action_url" => "https://www.liqpay.ua/api/3/checkout"
        })
        headers = auth_for(user)
        post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
             headers: headers, as: :json
        expect(call_order).to eq([ :mark_upgrading, :api_call ])
      end

      it "creates a new pending subscription for the target plan" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        allow_any_instance_of(LiqPayClient).to receive(:checkout_params).and_return({
          "data" => "encoded", "signature" => "sig", "action_url" => "https://www.liqpay.ua/api/3/checkout"
        })
        headers = auth_for(user)
        expect {
          post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
               headers: headers, as: :json
        }.to change(Subscription, :count).by(1)
        new_sub = user.subscriptions.where(plan: target_plan, state: "pending").last
        expect(new_sub).to be_present
      end

      context "when LiqPay unsubscribe fails during upgrade" do
        it "returns 502 and changes nothing when LiqPay refuses" do
          allow_any_instance_of(LiqPayClient).to receive(:api_call)
            .and_return({ "status" => "error", "err_code" => "err_access" })
          headers = auth_for(user)
          post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
               headers: headers, as: :json
          expect(response).to have_http_status(:bad_gateway)
          expect(active_sub.reload.state).to eq("active")
          expect(user.subscriptions.where(state: :pending)).to be_empty
        end

        it "returns 502 bad_gateway" do
          allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::Error)
          headers = auth_for(user)
          post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
               headers: headers, as: :json
          expect(response).to have_http_status(:bad_gateway)
          expect_error_envelope(code: "upstream_unavailable")
        end

        it "restores the subscription to active (not left as upgrading)" do
          allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::Error)
          headers = auth_for(user)
          post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
               headers: headers, as: :json
          expect(active_sub.reload.state).to eq("active")
        end

        it "does not create a new pending subscription" do
          allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::Error)
          headers = auth_for(user)
          expect {
            post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
                 headers: headers, as: :json
          }.not_to change(Subscription, :count)
        end
      end
    end

    # DOWNGRADE branch (target price < current price)

    context "when downgrading (free < pro)" do
      let(:target_plan) { free_plan }

      it "returns 200 with downgrade_scheduled status" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        headers = auth_for(user)
        post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
             headers: headers, as: :json
        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data["status"]).to eq("downgrade_scheduled")
        expect(data["scheduled_plan"]).to eq(target_plan.name)
      end

      it "sets scheduled_plan_id on the active subscription" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        headers = auth_for(user)
        post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
             headers: headers, as: :json
        expect(active_sub.reload.scheduled_plan).to eq(target_plan)
      end

      it "does not start a new checkout (no new subscription row)" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        headers = auth_for(user)
        expect {
          post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
               headers: headers, as: :json
        }.not_to change(Subscription, :count)
      end

      it "does not change user.plan (current tier serves until period end)" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        original_plan_id = user.plan_id
        headers = auth_for(user)
        post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
             headers: headers, as: :json
        expect(user.reload.plan_id).to eq(original_plan_id)
      end

      it "does not set the subscription to upgrading state" do
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_return({ "status" => "ok" })
        headers = auth_for(user)
        post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
             headers: headers, as: :json
        expect(active_sub.reload.state).not_to eq("upgrading")
      end

      context "when LiqPay unsubscribe fails during downgrade" do
        it "returns 502 and changes nothing when LiqPay refuses" do
          allow_any_instance_of(LiqPayClient).to receive(:api_call)
            .and_return({ "status" => "error", "err_code" => "err_access" })
          headers = auth_for(user)
          post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
               headers: headers, as: :json
          expect(response).to have_http_status(:bad_gateway)
          expect(active_sub.reload.scheduled_plan).to be_nil
        end

        it "returns 502 bad_gateway" do
          allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::Error)
          headers = auth_for(user)
          post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
               headers: headers, as: :json
          expect(response).to have_http_status(:bad_gateway)
          expect_error_envelope(code: "upstream_unavailable")
        end

        it "reverts scheduled_plan to nil" do
          allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::Error)
          headers = auth_for(user)
          post upgrade_downgrade_subscriptions_path, params: { plan_id: target_plan.id },
               headers: headers, as: :json
          expect(active_sub.reload.scheduled_plan).to be_nil
        end
      end
    end

    # Same-tier rejection

    context "when target plan is the same as current plan" do
      it "returns 422 unprocessable_entity" do
        headers = auth_for(user)
        post upgrade_downgrade_subscriptions_path, params: { plan_id: pro_plan.id },
             headers: headers, as: :json
        expect(response).to have_http_status(:unprocessable_entity)
        expect_error_envelope(code: "validation_failed")
      end
    end

    # Ownership guard

    context "when user has no active subscription" do
      it "returns 404" do
        active_sub.update!(state: :cancelled)
        headers = auth_for(user)
        post upgrade_downgrade_subscriptions_path, params: { plan_id: advanced_plan.id },
             headers: headers, as: :json
        expect(response).to have_http_status(:not_found)
        expect_error_envelope(code: "not_found")
      end
    end

    context "when not authenticated" do
      it "returns 401" do
        post upgrade_downgrade_subscriptions_path, params: { plan_id: advanced_plan.id }, as: :json
        expect(response).to have_http_status(:unauthorized)
        expect_error_envelope(code: "unauthorized")
      end
    end
  end
end
