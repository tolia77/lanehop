require 'rails_helper'

RSpec.describe "Users API", type: :request do
  let(:admin) { create(:user, role: :admin) }
  let(:user) { create(:user) }
  let(:headers) { { 'Authorization' => "Bearer #{access_token}" } }

  # Helper to create session and token manually using model (bypassing auth flow)
  def issue_token_for(u)
    session = Session.create!(user: u, client_type: 'web')
    payload = { sub: u.id, jti: session.jti, session_key: session.session_key, exp: 30.minutes.from_now.to_i }
    JWTUtils.encode_access(payload)
  end

  def with_liqpay_keys
    allow(ENV).to receive(:fetch).and_call_original
    allow(ENV).to receive(:fetch).with("LIQPAY_PUBLIC_KEY").and_return("test_pub")
    allow(ENV).to receive(:fetch).with("LIQPAY_PRIVATE_KEY").and_return("test_priv")
    allow(ENV).to receive(:fetch).with("LIQPAY_SANDBOX", "0").and_return("0")
  end

  describe 'GET /users' do
    context 'as admin' do
      let(:access_token) { issue_token_for(admin) }
      it 'returns all users' do
        user # create regular user
        get '/users', headers: headers
        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data.length).to be >= 2
      end
    end

    context 'as regular user' do
      let(:access_token) { issue_token_for(user) }
      it 'is forbidden' do
        get '/users', headers: headers
        expect(response).to have_http_status(:forbidden)
        expect_error_envelope(code: "forbidden")
      end
    end
  end

  describe 'GET /users/:id' do
    context 'self access' do
      let(:access_token) { issue_token_for(user) }
      it 'returns own data' do
        get "/users/#{user.id}", headers: headers
        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data['id']).to eq(user.id)
      end
    end

    context 'other user access' do
      let(:access_token) { issue_token_for(user) }
      it 'is forbidden' do
        get "/users/#{admin.id}", headers: headers
        expect(response).to have_http_status(:forbidden)
        expect_error_envelope(code: "forbidden")
      end
    end

    context 'admin access other user' do
      let(:access_token) { issue_token_for(admin) }
      it 'returns data' do
        get "/users/#{user.id}", headers: headers
        expect(response).to have_http_status(:ok)
        expect_success_envelope
      end
    end

    context 'user not found' do
      let(:access_token) { issue_token_for(admin) }
      it 'returns 404 envelope' do
        get "/users/00000000-0000-0000-0000-000000000000", headers: headers
        expect(response).to have_http_status(:not_found)
        expect_error_envelope(code: "not_found")
      end
    end
  end

  describe 'POST /users' do
    context 'admin creates user with valid params' do
      let(:access_token) { issue_token_for(admin) }
      it 'creates and returns user' do
        post '/users', params: { user: { username: 'newuser', email: 'newuser@example.com', password: 'password123', role: 'client' } }, headers: headers
        expect(response).to have_http_status(:created)
        data = expect_success_envelope
        expect(data['username']).to eq('newuser')
        expect(data).not_to have_key('password_digest')
      end
    end

    context 'admin creates user with invalid params' do
      let(:access_token) { issue_token_for(admin) }
      it 'returns validation error envelope' do
        post '/users', params: { user: { username: '', email: 'not-an-email', password: '' } }, headers: headers
        expect(response).to have_http_status(:unprocessable_entity)
        error = expect_error_envelope(code: "validation_failed")
        expect(error['details']).to be_present
      end
    end
  end

  describe 'PATCH /users/:id' do
    context 'user updating self' do
      let(:access_token) { issue_token_for(user) }
      it 'updates allowed fields' do
        patch "/users/#{user.id}", params: { user: { username: 'newname' } }, headers: headers
        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data['username']).to eq('newname')
        expect(user.reload.username).to eq('newname')
      end
    end

    context 'user updating role (not allowed)' do
      let(:access_token) { issue_token_for(user) }
      it 'ignores role change' do
        patch "/users/#{user.id}", params: { user: { role: 'admin' } }, headers: headers
        expect(response).to have_http_status(:ok)
        expect_success_envelope
        expect(user.reload.role).not_to eq('admin')
      end
    end

    context 'admin updating other user role' do
      let(:access_token) { issue_token_for(admin) }
      it 'changes role' do
        patch "/users/#{user.id}", params: { user: { role: 'admin' } }, headers: headers
        expect(response).to have_http_status(:ok)
        data = expect_success_envelope
        expect(data['role']).to eq('admin')
        expect(user.reload.role).to eq('admin')
      end
    end

    context 'update with invalid params' do
      let(:access_token) { issue_token_for(user) }
      it 'returns validation error envelope' do
        patch "/users/#{user.id}", params: { user: { email: 'not-an-email' } }, headers: headers
        expect(response).to have_http_status(:unprocessable_entity)
        error = expect_error_envelope(code: "validation_failed")
        expect(error['details']).to be_present
      end
    end
  end

  describe 'DELETE /users/:id' do
    context 'admin deletes user' do
      let(:access_token) { issue_token_for(admin) }
      let(:command_steps) { [ { binary: 'ls', args: [], cwd: '/tmp' } ] }

      it 'deletes' do
        delete "/users/#{user.id}", headers: headers
        expect(response).to have_http_status(:no_content)
        expect(User.find_by(id: user.id)).to be_nil
      end

      it 'deletes the rows that belong to the user' do
        device = create(:device, user: user)
        scenario = Scenario.create!(user: user, pinned_device: device, name: 'Mine', command_steps: command_steps)
        run = ScenarioRun.create!(user: user, device: device, scenario: scenario,
                                  scenario_name_snapshot: 'Mine', step_count: 1, status: 'completed')
        subscription = create(:subscription, user: user)
        group = create(:permissions_group, user: user)
        rows = [
          device, scenario, run, subscription, group,
          ScenarioRunStep.create!(scenario_run: run, step_index: 0, binary_snapshot: 'ls', status: 'success'),
          AiUsage.create!(user: user, usage_date: Date.current),
          create(:ai_session, user: user, device: device),
          create(:session, user: user, device: device),
          create(:subscription_event, subscription: subscription),
          create(:device_share, device: device, permissions_group: group),
          create(:device_share, user: user)
        ]

        delete "/users/#{user.id}", headers: headers

        expect(response).to have_http_status(:no_content)
        expect(rows.select { |row| row.class.exists?(row.id) }).to be_empty
      end

      it "keeps other users' runs of the user's scenario and device" do
        device = create(:device, user: user)
        scenario = Scenario.create!(user: user, name: 'Shared', is_shared: true, command_steps: command_steps)
        run = ScenarioRun.create!(user: admin, device: device, scenario: scenario,
                                  scenario_name_snapshot: 'Shared', step_count: 1, status: 'completed')

        delete "/users/#{user.id}", headers: headers

        expect(response).to have_http_status(:no_content)
        expect(run.reload).to have_attributes(scenario_id: nil, device_id: nil)
      end

      it "revokes shares of other users' devices that use the user's permissions group" do
        share = create(:device_share, permissions_group: create(:permissions_group, user: user))

        delete "/users/#{user.id}", headers: headers

        expect(response).to have_http_status(:no_content)
        expect(DeviceShare.exists?(share.id)).to be(false)
        expect(Device.exists?(share.device_id)).to be(true)
      end

      context 'with a paid subscription' do
        let!(:paid_sub) do
          create(:subscription, :active, user: user, liqpay_order_id: SecureRandom.uuid, liqpay_token: 'tok_test')
        end

        before { with_liqpay_keys }

        %i[active past_due upgrading].each do |state|
          it "unsubscribes from LiqPay before deleting when #{state}" do
            paid_sub.update!(state: state)
            expect_any_instance_of(LiqPayClient).to receive(:api_call)
              .with('unsubscribe', 'order_id' => paid_sub.liqpay_order_id) do
                expect(User.exists?(user.id)).to be(true)
                { 'status' => 'ok' }
              end

            delete "/users/#{user.id}", headers: headers

            expect(response).to have_http_status(:no_content)
            expect(User.exists?(user.id)).to be(false)
            expect(Subscription.exists?(paid_sub.id)).to be(false)
          end
        end

        it 'does not unsubscribe again when already cancelled' do
          paid_sub.cancel!
          expect_any_instance_of(LiqPayClient).not_to receive(:api_call)

          delete "/users/#{user.id}", headers: headers

          expect(response).to have_http_status(:no_content)
          expect(User.exists?(user.id)).to be(false)
        end

        it 'returns 502 and keeps the user when LiqPay is unreachable' do
          allow_any_instance_of(LiqPayClient).to receive(:api_call).and_raise(Faraday::ConnectionFailed, 'down')

          delete "/users/#{user.id}", headers: headers

          expect(response).to have_http_status(:bad_gateway)
          expect_error_envelope(code: 'upstream_unavailable')
          expect(User.exists?(user.id)).to be(true)
          expect(paid_sub.reload.state).to eq('active')
        end
      end

      it 'deletes a user with an unpaid subscription without calling LiqPay' do
        create(:subscription, :active, user: user, liqpay_token: nil)
        expect_any_instance_of(LiqPayClient).not_to receive(:api_call)

        delete "/users/#{user.id}", headers: headers

        expect(response).to have_http_status(:no_content)
        expect(User.exists?(user.id)).to be(false)
      end
    end

    context 'regular user delete self (not allowed)' do
      let(:access_token) { issue_token_for(user) }
      it 'forbidden' do
        delete "/users/#{user.id}", headers: headers
        expect(response).to have_http_status(:forbidden)
        expect_error_envelope(code: "forbidden")
      end
    end
  end
end
