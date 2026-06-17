# frozen_string_literal: true

require_relative "../support/auth_helpers"
require "rails_helper"

RSpec.describe "/scenarios", type: :request do
  include AuthHelpers

  let!(:owner)     { create(:user) }
  let!(:other)     { create(:user) }
  let!(:recipient) { create(:user) }
  let!(:admin)     { create(:user, :admin) }

  let(:owner_headers)     { headers_for(owner) }
  let(:other_headers)     { headers_for(other) }
  let(:recipient_headers) { headers_for(recipient) }
  let(:admin_headers)     { headers_for(admin) }

  def headers_for(user)
    signed = sign_in_user(user, client_type: "web")
    auth_headers(signed[:access_token], signed[:refresh_token])
  end

  def valid_step(binary: "ls", args: ["-la"], cwd: "/tmp", description: nil)
    step = { binary: binary, args: args, cwd: cwd }
    step[:description] = description if description
    step
  end

  def valid_scenario_params(name: "My scenario", steps: [valid_step], **extras)
    { scenario: { name: name, description: "desc", command_steps: steps }.merge(extras) }
  end

  describe "POST /scenarios" do
    it "creates with valid steps and returns 201 with verdict_at_save + classified_intent_at_save per step" do
      post "/scenarios", headers: owner_headers, params: valid_scenario_params, as: :json
      expect(response).to have_http_status(:created)
      data = expect_success_envelope
      scenario = data["scenario"]
      steps = scenario["command_steps"]
      expect(steps.length).to eq(1)
      expect(steps[0]).to have_key("verdict_at_save")
      expect(steps[0]["verdict_at_save"]["decision"]).to eq("allow")
      expect(steps[0]).to have_key("classified_intent_at_save")
      expect(steps[0]["classified_intent_at_save"]["policy_version"]).to eq(CommandPolicy::VERSION)
    end

    it "returns 422 and does NOT persist when any step is deny (irreversible)" do
      # v2.0.0 intent-based policy: the only save-time hard deny is irreversible.
      bad = valid_step(binary: "rm", args: ["-rf", "/"], cwd: "/")
      expect {
        post "/scenarios", headers: owner_headers, params: valid_scenario_params(steps: [bad]), as: :json
      }.not_to change(Scenario, :count)
      expect(response).to have_http_status(:unprocessable_entity)
      error = expect_error_envelope(code: "validation_failed")
      expect(error["details"]["command_steps"]).to be_an(Array)
      expect(error["details"]["command_steps"][0]).to include("step_index" => 0, "decision" => "deny", "reason" => "irreversible")
    end

    it "saves a scenario whose step contains a harmless pipe (needs_confirm, not deny)" do
      # v2.0.0: a piped step (tasklist | findstr) is :needs_confirm — it persists.
      piped = valid_step(binary: "tasklist", args: ["|", "findstr", "Memory"], cwd: "C:\\")
      expect {
        post "/scenarios", headers: owner_headers, params: valid_scenario_params(steps: [piped]), as: :json
      }.to change(Scenario, :count).by(1)
      expect(response).to have_http_status(:created)
      data = expect_success_envelope
      step = data["scenario"]["command_steps"][0]
      expect(step["verdict_at_save"]["decision"]).to eq("needs_confirm")
      expect(step["classified_intent_at_save"]["decision"]).to eq("needs_confirm")
    end

    it "returns 422 with command_steps error when 0 steps (EDIT-05)" do
      post "/scenarios", headers: owner_headers, params: valid_scenario_params(steps: []), as: :json
      expect(response).to have_http_status(:unprocessable_entity)
      error = expect_error_envelope(code: "validation_failed")
      expect(error["details"]).to have_key("command_steps")
    end

    it "returns 422 when more than 20 steps (EDIT-05)" do
      twenty_one = Array.new(21) { valid_step }
      post "/scenarios", headers: owner_headers, params: valid_scenario_params(steps: twenty_one), as: :json
      expect(response).to have_http_status(:unprocessable_entity)
      error = expect_error_envelope(code: "validation_failed")
      expect(error["details"]).to have_key("command_steps")
    end

    it "returns 422 on duplicate name for same user (LIB-01)" do
      post "/scenarios", headers: owner_headers, params: valid_scenario_params(name: "DupName"), as: :json
      expect(response).to have_http_status(:created)
      post "/scenarios", headers: owner_headers, params: valid_scenario_params(name: "DupName"), as: :json
      expect(response).to have_http_status(:unprocessable_entity)
      error = expect_error_envelope(code: "validation_failed")
      expect(error["details"]).to have_key("name")
    end

    it "allows same name across different users (LIB-01 per-user uniqueness)" do
      post "/scenarios", headers: owner_headers, params: valid_scenario_params(name: "SharedName"), as: :json
      expect(response).to have_http_status(:created)
      post "/scenarios", headers: other_headers, params: valid_scenario_params(name: "SharedName"), as: :json
      expect(response).to have_http_status(:created)
    end

    it "returns 422 when is_shared=true without pinned_device_id (SHARE-03)" do
      post "/scenarios", headers: owner_headers,
           params: valid_scenario_params(is_shared: true), as: :json
      expect(response).to have_http_status(:unprocessable_entity)
      error = expect_error_envelope(code: "validation_failed")
      expect(error["details"]).to have_key("is_shared")
    end
  end

  describe "GET /scenarios" do
    let!(:device) { create(:device, user: owner) }
    let!(:share)  { create(:device_share, device: device, user: recipient) }

    let!(:owner_scenario)  { Scenario.create!(user: owner, name: "Owner-Only", command_steps: [valid_step]) }
    let!(:shared_scenario) { Scenario.create!(user: owner, name: "SharedToRecipient", command_steps: [valid_step], is_shared: true, pinned_device_id: device.id) }
    let!(:other_scenario)  { Scenario.create!(user: other, name: "OtherUserScenario", command_steps: [valid_step]) }

    it "returns owner's scenarios + shared scenarios for recipient" do
      get "/scenarios", headers: recipient_headers
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      names = data.map { |s| s["name"] }
      expect(names).to include("SharedToRecipient")
      expect(names).not_to include("Owner-Only")
      expect(names).not_to include("OtherUserScenario")
    end

    it "admin sees all scenarios" do
      get "/scenarios", headers: admin_headers
      data = expect_success_envelope
      names = data.map { |s| s["name"] }
      expect(names).to include("Owner-Only", "SharedToRecipient", "OtherUserScenario")
    end

    it "filters by case-insensitive substring (LIB-03)" do
      get "/scenarios?q=OWNER", headers: owner_headers
      data = expect_success_envelope
      names = data.map { |s| s["name"] }
      expect(names).to include("Owner-Only")
      expect(names).not_to include("SharedToRecipient")
    end

    it "filters by pinned_device_id (LIB-03)" do
      get "/scenarios?pinned_device_id=#{device.id}", headers: owner_headers
      data = expect_success_envelope
      names = data.map { |s| s["name"] }
      expect(names).to eq(["SharedToRecipient"])
    end
  end

  describe "GET /scenarios/:id" do
    let!(:scenario) { Scenario.create!(user: owner, name: "ShowMe", description: "a desc", command_steps: [valid_step]) }

    it "returns 200 with the success envelope and serializer fields for the owner" do
      get "/scenarios/#{scenario.id}", headers: owner_headers
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      expect(data["id"]).to eq(scenario.id)
      expect(data).to include("owner_email", "command_steps")
      expect(data["owner_email"]).to eq(owner.email)
      expect(data["command_steps"]).to be_an(Array)
    end

    it "returns 404 when the scenario does not exist" do
      get "/scenarios/#{SecureRandom.uuid}", headers: owner_headers
      expect(response).to have_http_status(:not_found)
      expect_error_envelope(code: "not_found")
    end

    it "returns 404 when the scenario belongs to another user and is not shared" do
      other_scenario = Scenario.create!(user: other, name: "Private", command_steps: [valid_step])
      get "/scenarios/#{other_scenario.id}", headers: owner_headers
      expect(response).to have_http_status(:not_found)
      expect_error_envelope(code: "not_found")
    end
  end

  describe "PATCH /scenarios/:id" do
    let!(:device) { create(:device, user: owner) }
    let!(:share)  { create(:device_share, device: device, user: recipient) }
    let!(:scenario_a) { Scenario.create!(user: owner, name: "EditMe", command_steps: [valid_step]) }
    let!(:scenario_b) { Scenario.create!(user: owner, name: "TakenName", command_steps: [valid_step]) }
    let!(:shared)     { Scenario.create!(user: owner, name: "SharedEdit", command_steps: [valid_step], is_shared: true, pinned_device_id: device.id) }

    it "owner can update name and gets verdict_at_save in response" do
      patch "/scenarios/#{scenario_a.id}", headers: owner_headers,
            params: { scenario: { name: "Renamed" } }, as: :json
      expect(response).to have_http_status(:ok)
      data = expect_success_envelope
      expect(data["scenario"]["name"]).to eq("Renamed")
      expect(data["scenario"]["command_steps"][0]).to have_key("verdict_at_save")
    end

    it "recipient gets 403 on update (SHARE-06)" do
      patch "/scenarios/#{shared.id}", headers: recipient_headers,
            params: { scenario: { name: "RecipientRename" } }, as: :json
      expect(response).to have_http_status(:forbidden)
      expect_error_envelope(code: "forbidden")
    end

    it "returns 422 on rename collision (LIB-04)" do
      patch "/scenarios/#{scenario_a.id}", headers: owner_headers,
            params: { scenario: { name: "TakenName" } }, as: :json
      expect(response).to have_http_status(:unprocessable_entity)
      error = expect_error_envelope(code: "validation_failed")
      expect(error["details"]).to have_key("name")
    end
  end

  describe "DELETE /scenarios/:id" do
    let!(:scenario_x) { Scenario.create!(user: owner, name: "DelMe", command_steps: [valid_step]) }
    let!(:run) {
      ScenarioRun.create!(
        user: owner,
        scenario: scenario_x,
        scenario_name_snapshot: scenario_x.name,
        step_count: 1,
        started_at: 1.hour.ago,
        status: "completed"
      )
    }

    it "hard-deletes scenario and nullifies scenario_id on runs while preserving name snapshot (LIB-06)" do
      delete "/scenarios/#{scenario_x.id}", headers: owner_headers
      expect(response).to have_http_status(:no_content)
      expect(Scenario.exists?(scenario_x.id)).to be false
      run.reload
      expect(run.scenario_id).to be_nil
      expect(run.scenario_name_snapshot).to eq("DelMe")
    end
  end

  # Scenario cap enforcement (ENF-02, ROADMAP success 2)

  describe "POST /scenarios — scenario cap (ENF-02)" do
    let!(:free_owner) { create(:user) }
    let(:free_headers) { headers_for(free_owner) }

    before do
      # Pre-populate 3 scenarios so the user is at the Free limit (scenario_limit = 3)
      3.times { |i| Scenario.create!(user: free_owner, name: "Existing #{i}", command_steps: [valid_step]) }
    end

    context "Free user at scenario limit on #create" do
      before do
        post "/scenarios", headers: free_headers, params: valid_scenario_params(name: "Over Limit"), as: :json
      end

      it "returns 402 Payment Required" do
        expect(response).to have_http_status(:payment_required)
      end

      it "sets error code to plan_limit_reached" do
        error = expect_error_envelope(code: "plan_limit_reached")
        expect(error["code"]).to eq("plan_limit_reached")
      end

      it "sets limit_name to scenario_limit" do
        error = expect_error_envelope(code: "plan_limit_reached")
        expect(error["details"]["limit_name"]).to eq("scenario_limit")
      end

      it "sets limit to 3 (Free tier cap)" do
        error = expect_error_envelope(code: "plan_limit_reached")
        expect(error["details"]["limit"]).to eq(3)
      end

      it "sets current to 3" do
        error = expect_error_envelope(code: "plan_limit_reached")
        expect(error["details"]["current"]).to eq(3)
      end

      it "omits reset_at (count limit, not AI daily)" do
        error = expect_error_envelope(code: "plan_limit_reached")
        expect(error["details"]).not_to have_key("reset_at")
      end

      it "does not persist a new scenario" do
        expect(Scenario.where(user_id: free_owner.id).count).to eq(3)
      end
    end

    context "Free user at scenario limit on #duplicate (ENF-02 — both create paths gated)" do
      let!(:src) { Scenario.create!(user: free_owner, name: "Fourth", command_steps: [valid_step]) }

      before do
        # src was inserted bypassing the gate (we're now at 4); try to duplicate
        post "/scenarios/#{src.id}/duplicate", headers: free_headers
      end

      it "returns 402 Payment Required" do
        expect(response).to have_http_status(:payment_required)
      end

      it "sets limit_name to scenario_limit" do
        error = expect_error_envelope(code: "plan_limit_reached")
        expect(error["details"]["limit_name"]).to eq("scenario_limit")
      end

      it "omits reset_at" do
        error = expect_error_envelope(code: "plan_limit_reached")
        expect(error["details"]).not_to have_key("reset_at")
      end
    end
  end

  describe "POST /scenarios/:id/duplicate" do
    # Use a pro user so the scenario_limit (25) doesn't interfere with naming tests.
    let!(:owner) { create(:user, plan: Plan.find_by(name: "pro") || create(:plan)) }
    let!(:src) { Scenario.create!(user: owner, name: "Original", command_steps: [valid_step]) }

    it "first copy is named '<name> (copy)'; subsequent are '(copy 2)' and '(copy 3)' (LIB-05)" do
      post "/scenarios/#{src.id}/duplicate", headers: owner_headers
      expect(response).to have_http_status(:created)
      data1 = expect_success_envelope
      expect(data1["scenario"]["name"]).to eq("Original (copy)")

      post "/scenarios/#{src.id}/duplicate", headers: owner_headers
      data2 = expect_success_envelope
      expect(data2["scenario"]["name"]).to eq("Original (copy 2)")

      post "/scenarios/#{src.id}/duplicate", headers: owner_headers
      data3 = expect_success_envelope
      expect(data3["scenario"]["name"]).to eq("Original (copy 3)")
    end

    it "generates fresh step UUIDs on copy (LIB-07)" do
      src.reload
      original_ids = src.command_steps.map { |s| s["id"] || s[:id] }
      post "/scenarios/#{src.id}/duplicate", headers: owner_headers
      data = expect_success_envelope
      copy_ids = data["scenario"]["command_steps"].map { |s| s["id"] }
      expect(copy_ids).not_to include(*original_ids)
      copy_ids.each { |id| expect(id).to match(/\A[0-9a-f-]{36}\z/i) }
    end
  end
end
