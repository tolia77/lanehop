# frozen_string_literal: true

require_relative "../../support/auth_helpers"
require "rails_helper"

RSpec.describe "Admin subscriptions", type: :request do
  include AuthHelpers

  let!(:free_plan)    { Plan.find_by(name: "free") || create(:plan, :free) }
  let!(:pro_plan)     { Plan.find_by(name: "pro")  || create(:plan) }
  let!(:admin)        { create(:user, :admin) }
  let!(:client_user)  { create(:user, plan: free_plan) }
  let!(:target_user)  { create(:user, plan: free_plan) }

  def headers_for(u)
    signed = sign_in_user(u, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  def with_liqpay_keys
    allow(ENV).to receive(:[]).and_call_original
    allow(ENV).to receive(:[]).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
    allow(ENV).to receive(:fetch).and_call_original
    allow(ENV).to receive(:fetch).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
    allow(ENV).to receive(:fetch).with("LIQPAY_PRIVATE_KEY").and_return("test_priv")
    allow(ENV).to receive(:fetch).with("LIQPAY_SANDBOX", "0").and_return("0")
  end

  # GET /admin/subscriptions

  describe "GET /admin/subscriptions" do
    it "returns 401 without JWT headers" do
      get "/admin/subscriptions"
      expect(response).to have_http_status(:unauthorized)
      expect_error_envelope(code: "unauthorized")
    end

    it "returns 403 for non-admin users" do
      get "/admin/subscriptions", headers: headers_for(client_user)
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end

    it "returns 200 with a paginated subscription list for admin" do
      create(:subscription, :active, user: target_user, plan: pro_plan)
      get "/admin/subscriptions", headers: headers_for(admin)
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      expect(data).to be_an(Array)
    end

    it "narrows results by state filter" do
      create(:subscription, :active, user: target_user, plan: pro_plan)
      create(:subscription, user: client_user, plan: pro_plan, state: :cancelled)

      get "/admin/subscriptions", params: { state: "active" }, headers: headers_for(admin)
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      states = data.map { |s| s["state"] }
      expect(states).to all(eq("active"))
      expect(states).not_to include("cancelled")
    end

    it "narrows results by plan_id filter" do
      advanced_plan = Plan.find_by(name: "advanced") || create(:plan, :advanced)
      other_user    = create(:user, plan: free_plan)

      create(:subscription, :active, user: target_user, plan: pro_plan)
      create(:subscription, :active, user: other_user,  plan: advanced_plan)

      get "/admin/subscriptions", params: { plan_id: pro_plan.id }, headers: headers_for(admin)
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      expect(data).to be_an(Array)
      plan_names = data.map { |s| s["plan_name"] }
      expect(plan_names).to all(eq("pro"))
      expect(plan_names).not_to include("advanced")
    end

    it "returns subscriptions sorted by period_end ascending when sort_by=period_end&sort_dir=asc" do
      other_user = create(:user, plan: free_plan)
      early_sub  = create(:subscription, :active, user: target_user, plan: pro_plan,
                          period_end: 10.days.from_now)
      late_sub   = create(:subscription, :active, user: other_user,  plan: pro_plan,
                          period_end: 30.days.from_now)

      get "/admin/subscriptions",
          params: { sort_by: "period_end", sort_dir: "asc" },
          headers: headers_for(admin)
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      ids = data.map { |s| s["id"] }
      expect(ids.index(early_sub.id)).to be < ids.index(late_sub.id)
    end

    it "returns pagination meta with page, per_page, and total keys" do
      create(:subscription, :active, user: target_user, plan: pro_plan)

      get "/admin/subscriptions", params: { page: 1, per_page: 10 }, headers: headers_for(admin)
      expect(response).to have_http_status(:ok)
      body = JSON.parse(response.body)
      meta = body["meta"]
      expect(meta).to include("page", "per_page", "total")
      expect(meta["page"]).to eq(1)
      expect(meta["per_page"]).to eq(10)
      expect(meta["total"]).to be_a(Integer)
    end
  end

  # GET /admin/subscriptions/:id/billing-history

  describe "GET /admin/subscriptions/:id/billing-history" do
    let!(:subscription) do
      create(:subscription, :active, user: target_user, plan: pro_plan)
    end

    it "returns 403 for non-admin users" do
      get "/admin/subscriptions/#{subscription.id}/billing-history",
          headers: headers_for(client_user)
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end

    it "returns an ordered array of event objects with the required keys" do
      create(:subscription_event, subscription: subscription, user: target_user,
             event_type: "subscribed", from_state: nil, to_state: "active")
      create(:subscription_event, subscription: subscription, user: target_user,
             event_type: "admin_override", from_state: "active", to_state: "active")

      get "/admin/subscriptions/#{subscription.id}/billing-history",
          headers: headers_for(admin)
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      expect(data).to be_an(Array)
      expect(data.length).to eq(2)
      # newest-first ordering
      expect(data.first["event_type"]).to eq("admin_override")
      data.each do |event|
        expect(event.keys).to include("event_type", "from_state", "to_state", "created_at")
      end
    end

    it "returns 404 for an unknown subscription id" do
      get "/admin/subscriptions/00000000-0000-0000-0000-000000000000/billing-history",
          headers: headers_for(admin)
      expect(response).to have_http_status(:not_found)
      expect_error_envelope(code: "not_found")
    end
  end

  # PATCH /admin/subscriptions/:id (override)

  describe "PATCH /admin/subscriptions/:id" do
    # The :id route param is unused by override — target user is found via user_id param.
    # We pass a placeholder UUID as :id (the route requires it) and the real user_id in params.
    let(:placeholder_id) { "00000000-0000-0000-0000-000000000001" }

    it "returns 403 for non-admin users" do
      patch "/admin/subscriptions/#{placeholder_id}",
            params: { user_id: target_user.id, plan_id: pro_plan.id },
            headers: headers_for(client_user), as: :json
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end

    context "when target user has no existing active subscription" do
      it "creates an active comp row with nil liqpay_token and ~30 day period_end" do
        with_liqpay_keys
        expect {
          patch "/admin/subscriptions/#{placeholder_id}",
                params: { user_id: target_user.id, plan_id: pro_plan.id },
                headers: headers_for(admin), as: :json
        }.to change { target_user.subscriptions.where(state: :active).count }.by(1)

        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data["status"]).to eq("overridden")

        comp = target_user.subscriptions.find_by(state: :active)
        expect(comp.liqpay_token).to be_nil
        expect(comp.period_end).to be_within(5.seconds).of(30.days.from_now)
      end

      it "updates target_user.plan_id to the comp plan" do
        with_liqpay_keys
        patch "/admin/subscriptions/#{placeholder_id}",
              params: { user_id: target_user.id, plan_id: pro_plan.id },
              headers: headers_for(admin), as: :json
        expect(target_user.reload.plan_id).to eq(pro_plan.id)
      end

      it "appends an admin_override SubscriptionEvent" do
        with_liqpay_keys
        patch "/admin/subscriptions/#{placeholder_id}",
              params: { user_id: target_user.id, plan_id: pro_plan.id },
              headers: headers_for(admin), as: :json
        comp = target_user.subscriptions.find_by(state: :active)
        event = comp.subscription_events.find_by(event_type: "admin_override")
        expect(event).to be_present
        expect(event.from_state).to be_nil
        expect(event.to_state).to eq("active")
      end
    end

    context "when target user has an existing PAID active subscription" do
      let!(:paid_sub) do
        sub = create(:subscription, :active, user: target_user, plan: pro_plan)
        sub.update!(liqpay_order_id: sub.id, liqpay_token: "tok_#{SecureRandom.hex(4)}")
        sub
      end

      it "calls LiqPay api_call(unsubscribe) and supersedes the paid row with a comp row" do
        with_liqpay_keys
        expect_any_instance_of(LiqPayClient).to receive(:api_call)
          .with("unsubscribe", "order_id" => paid_sub.liqpay_order_id)
          .and_return({ "status" => "ok" })

        patch "/admin/subscriptions/#{placeholder_id}",
              params: { user_id: target_user.id, plan_id: pro_plan.id },
              headers: headers_for(admin), as: :json

        expect(response).to have_http_status(:ok)
        # old paid row no longer active
        expect(paid_sub.reload.state).to eq("cancelled")
        # exactly one active row remains (the new comp)
        active_subs = target_user.subscriptions.where(state: :active)
        expect(active_subs.count).to eq(1)
        expect(active_subs.first.liqpay_token).to be_nil
      end
    end

    context "when target user has an existing COMP active subscription" do
      let!(:comp_sub) do
        create(:subscription, :active, user: target_user, plan: pro_plan, liqpay_token: nil)
      end

      it "does NOT call LiqPay api_call and creates a new comp row" do
        with_liqpay_keys
        expect_any_instance_of(LiqPayClient).not_to receive(:api_call)

        expect {
          patch "/admin/subscriptions/#{placeholder_id}",
                params: { user_id: target_user.id, plan_id: pro_plan.id },
                headers: headers_for(admin), as: :json
        }.to change { target_user.subscriptions.count }.by(1)

        expect(response).to have_http_status(:ok)
        # the newest active comp row has nil liqpay_token
        new_comp = target_user.subscriptions.where(state: :active).order(created_at: :desc).first
        expect(new_comp.liqpay_token).to be_nil
      end
    end

    context "when LiqPay fails during a paid override (transaction rollback)" do
      let!(:paid_sub) do
        sub = create(:subscription, :active, user: target_user, plan: pro_plan)
        sub.update!(liqpay_order_id: sub.id, liqpay_token: "tok_#{SecureRandom.hex(4)}")
        sub
      end

      it "returns 502 upstream_unavailable and leaves the old paid row active" do
        with_liqpay_keys
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::Error)

        patch "/admin/subscriptions/#{placeholder_id}",
              params: { user_id: target_user.id, plan_id: pro_plan.id },
              headers: headers_for(admin), as: :json

        expect(response).to have_http_status(:bad_gateway)
        expect_error_envelope(code: "upstream_unavailable")
        # transaction rolled back — old paid row must still be active
        expect(paid_sub.reload.state).to eq("active")
        # no new comp row was created
        expect(target_user.subscriptions.where(state: :active).count).to eq(1)
      end
    end

    context "when plan_id does not resolve to a real plan (CR-02)" do
      let!(:paid_sub) do
        sub = create(:subscription, :active, user: target_user, plan: pro_plan)
        sub.update!(liqpay_order_id: sub.id, liqpay_token: "tok_#{SecureRandom.hex(4)}")
        sub
      end

      it "returns 404 BEFORE any LiqPay side effect and creates no comp row" do
        with_liqpay_keys
        # Plan is resolved up front, before the transaction — LiqPay must never be touched.
        expect_any_instance_of(LiqPayClient).not_to receive(:api_call)

        expect {
          patch "/admin/subscriptions/#{placeholder_id}",
                params: { user_id: target_user.id,
                          plan_id: "00000000-0000-0000-0000-000000000099" },
                headers: headers_for(admin), as: :json
        }.not_to change { target_user.subscriptions.count }

        expect(response).to have_http_status(:not_found)
        expect_error_envelope(code: "not_found")
        # existing paid row untouched — never cancelled upstream or locally
        expect(paid_sub.reload.state).to eq("active")
      end
    end
  end

  # DELETE /admin/subscriptions/:id (cancel)

  describe "DELETE /admin/subscriptions/:id" do
    it "returns 403 for non-admin users" do
      sub = create(:subscription, :active, user: target_user, plan: pro_plan)
      delete "/admin/subscriptions/#{sub.id}",
             headers: headers_for(client_user), as: :json
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end

    context "when cancelling a PAID subscription" do
      let!(:paid_sub) do
        sub = create(:subscription, :active, user: target_user, plan: pro_plan)
        sub.update!(liqpay_order_id: sub.id, liqpay_token: "tok_#{SecureRandom.hex(4)}")
        sub
      end

      it "calls LiqPay api_call(unsubscribe) and transitions the row to cancelled" do
        with_liqpay_keys
        expect_any_instance_of(LiqPayClient).to receive(:api_call)
          .with("unsubscribe", "order_id" => paid_sub.liqpay_order_id)
          .and_return({ "status" => "ok" })

        delete "/admin/subscriptions/#{paid_sub.id}",
               headers: headers_for(admin), as: :json

        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data["status"]).to eq("cancellation_requested")
        expect(paid_sub.reload.state).to eq("cancelled")
      end
    end

    context "when cancelling a COMP subscription (no liqpay_token)" do
      let!(:comp_sub) do
        create(:subscription, :active, user: target_user, plan: pro_plan, liqpay_token: nil)
      end

      it "does NOT call LiqPay api_call and transitions the row to cancelled" do
        with_liqpay_keys
        expect_any_instance_of(LiqPayClient).not_to receive(:api_call)

        delete "/admin/subscriptions/#{comp_sub.id}",
               headers: headers_for(admin), as: :json

        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data["status"]).to eq("cancellation_requested")
        expect(comp_sub.reload.state).to eq("cancelled")
      end
    end

    context "when LiqPay fails during cancel" do
      let!(:paid_sub) do
        sub = create(:subscription, :active, user: target_user, plan: pro_plan)
        sub.update!(liqpay_order_id: sub.id, liqpay_token: "tok_#{SecureRandom.hex(4)}")
        sub
      end

      it "returns 502 upstream_unavailable and leaves row state unchanged" do
        with_liqpay_keys
        allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::Error)

        delete "/admin/subscriptions/#{paid_sub.id}",
               headers: headers_for(admin), as: :json

        expect(response).to have_http_status(:bad_gateway)
        expect_error_envelope(code: "upstream_unavailable")
        expect(paid_sub.reload.state).to eq("active")
      end
    end

    it "returns 404 for an unknown subscription id" do
      delete "/admin/subscriptions/00000000-0000-0000-0000-000000000000",
             headers: headers_for(admin), as: :json
      expect(response).to have_http_status(:not_found)
      expect_error_envelope(code: "not_found")
    end

    context "when the subscription is already in a terminal state (CR-01)" do
      let!(:dead_paid_sub) do
        sub = create(:subscription, :active, user: target_user, plan: pro_plan)
        sub.update!(liqpay_order_id: sub.id, liqpay_token: "tok_#{SecureRandom.hex(4)}",
                    state: :cancelled)
        sub
      end

      it "returns 409 conflict and does NOT re-fire LiqPay unsubscribe" do
        with_liqpay_keys
        # A dead paid row still carries a liqpay_token — without the guard this would
        # re-issue a live, non-idempotent LiqPay unsubscribe.
        expect_any_instance_of(LiqPayClient).not_to receive(:api_call)

        delete "/admin/subscriptions/#{dead_paid_sub.id}",
               headers: headers_for(admin), as: :json

        expect(response).to have_http_status(:conflict)
        expect_error_envelope(code: "conflict")
        expect(dead_paid_sub.reload.state).to eq("cancelled")
      end
    end
  end
end
