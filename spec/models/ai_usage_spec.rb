# frozen_string_literal: true

require "rails_helper"

RSpec.describe AiUsage, type: :model do
  let(:user) { create(:user, role: :client) }

  describe ".charge!" do
    it "returns cumulative token usage across calls" do
      expect(described_class.charge!(user, input_tokens: 50, output_tokens: 50)).to eq(100)
      expect(described_class.charge!(user, input_tokens: 25, output_tokens: 25)).to eq(150)
    end

    it "raises QuotaExceededError when a single delta exceeds the Free 2000-token cap" do
      expect do
        described_class.charge!(user, input_tokens: 2001, output_tokens: 0)
      end.to raise_error(AiUsage::QuotaExceededError) { |err|
        expect(err.limit).to eq(2000)
      }
    end

    it "succeeds for Free user with exactly 1000 tokens and returns 1000" do
      expect(described_class.charge!(user, input_tokens: 1000, output_tokens: 0)).to eq(1000)
    end

    it "raises QuotaExceededError when cumulative usage crosses the Free 2000-token cap" do
      described_class.create!(user: user, usage_date: Date.current, tokens_used: 1_900)

      expect do
        described_class.charge!(user, input_tokens: 200, output_tokens: 0)
      end.to raise_error(AiUsage::QuotaExceededError) { |err|
        expect(err.tokens_used).to eq(2_100)
        expect(err.limit).to eq(2000)
      }
    end

    it "emits additive upsert sql with returning" do
      captured_sql = []
      callback = lambda do |_name, _started, _finished, _unique_id, payload|
        sql = payload[:sql]
        captured_sql << sql if sql.include?("ai_usages")
      end

      ActiveSupport::Notifications.subscribed(callback, "sql.active_record") do
        described_class.charge!(user, input_tokens: 10, output_tokens: 5)
      end

      merged = captured_sql.join(" ")
      expect(merged).to include("INSERT INTO")
      expect(merged).to include("ON CONFLICT")
      expect(merged).to include("DO UPDATE")
      expect(merged).to include("ai_usages.tokens_used + EXCLUDED.tokens_used")
      expect(merged).to include("RETURNING")
      expect(merged).to include("tokens_used")
    end

    context "with an admin user" do
      let(:admin_user) { create(:user, :admin) }

      it "succeeds for a large token count and is never quota-blocked" do
        # Admin limit is Float::INFINITY via PlanEntitlements; charging well over
        # any paid-tier cap must succeed and return the correct cumulative total.
        result = described_class.charge!(admin_user, input_tokens: 300_000, output_tokens: 0)
        expect(result).to eq(300_000)
      end
    end
  end

  describe ".current_total" do
    it "returns 0 for a new user and current usage after charge" do
      expect(described_class.current_total(user)).to eq(0)
      described_class.charge!(user, input_tokens: 10, output_tokens: 20)
      expect(described_class.current_total(user)).to eq(30)
    end
  end

  describe ".refuse_if_exceeded!" do
    it "raises only when usage is at or over the Free 2000-token limit" do
      expect(described_class.refuse_if_exceeded!(user)).to eq(0)

      described_class.where(user: user, usage_date: Date.current).update_all(tokens_used: 2_000)

      expect do
        described_class.refuse_if_exceeded!(user)
      end.to raise_error(AiUsage::QuotaExceededError)
    end
  end

  describe ".charge_draft!" do
    # Pro users have ai_draft_daily_limit: 30 — use them for cap-boundary tests.
    let(:pro_user) { create(:user, role: :client, plan: Plan.find_by(name: "pro") || create(:plan)) }

    it "inserts a row with scenario_drafts_count: 1 on the first call and returns 1" do
      expect(described_class.charge_draft!(pro_user)).to eq(1)
      row = described_class.find_by(user_id: pro_user.id, usage_date: Date.current)
      expect(row).not_to be_nil
      expect(row.scenario_drafts_count).to eq(1)
    end

    it "increments scenario_drafts_count on subsequent same-day calls" do
      described_class.charge_draft!(pro_user)
      expect(described_class.charge_draft!(pro_user)).to eq(2)
      expect(described_class.find_by(user_id: pro_user.id, usage_date: Date.current).scenario_drafts_count).to eq(2)
    end

    it "returns 30 at the 30th call (cap exactly, Pro limit)" do
      29.times { described_class.charge_draft!(pro_user) }
      expect(described_class.charge_draft!(pro_user)).to eq(30)
    end

    it "raises DraftAttemptsExceededError on the 31st call and the subclass is a QuotaExceededError" do
      30.times { described_class.charge_draft!(pro_user) }

      expect do
        described_class.charge_draft!(pro_user)
      end.to raise_error(AiUsage::DraftAttemptsExceededError) { |err|
        expect(err).to be_a(AiUsage::QuotaExceededError)
        expect(err.limit).to eq(30)
        expect(err.user_id).to eq(pro_user.id)
      }

      # Subclass invariant: controller rescues can disambiguate via is_a?.
      expect(AiUsage::DraftAttemptsExceededError.ancestors).to include(AiUsage::QuotaExceededError)
    end

    context "with a Free user (ai_draft_daily_limit: 0)" do
      it "raises DraftAttemptsExceededError on the first charge attempt with limit 0 (ENF-05)" do
        expect do
          described_class.charge_draft!(user)
        end.to raise_error(AiUsage::DraftAttemptsExceededError) { |err|
          expect(err.limit).to eq(0)
          expect(err.user_id).to eq(user.id)
        }
      end
    end

    context "with an admin user (ai_draft_daily_limit: Float::INFINITY)" do
      let(:admin_user) { create(:user, :admin) }

      it "never raises within a small loop — exercises the INFINITY->integer sentinel SQL bind (T-30-07)" do
        # Admin limit is Float::INFINITY; the sql_limit sentinel must bind cleanly as integer.
        # If the sentinel coercion is missing or wrong, Postgres raises a bind error here.
        expect do
          5.times { described_class.charge_draft!(admin_user) }
        end.not_to raise_error
        expect(described_class.current_drafts_count(admin_user)).to eq(5)
      end
    end

    it "VERIFY-07: caps are independent — exhausting tokens does NOT consume draft slots and vice versa" do
      # Exhaust tokens cap fully for a Pro user (real per-tier cap, read from
      # PlanEntitlements so this stays valid when the tier limit changes).
      pro2 = create(:user, role: :client, plan: Plan.find_by(name: "pro") || create(:plan))
      pro_token_cap = PlanEntitlements.for(pro2).ai_daily_token_limit
      described_class.create!(user: pro2, usage_date: Date.current, tokens_used: pro_token_cap)

      # Tokens are at cap, but drafts are still 0 → charge_draft! succeeds.
      expect(described_class.current_drafts_count(pro2)).to eq(0)
      expect(described_class.charge_draft!(pro2)).to eq(1)
      expect(described_class.find_by(user_id: pro2.id, usage_date: Date.current).tokens_used).to eq(pro_token_cap)

      # Now exhaust drafts cap on a separate Pro user; tokens stay at 0 and charge! still works.
      other = create(:user, role: :client, plan: Plan.find_by(name: "pro") || create(:plan))
      30.times { described_class.charge_draft!(other) }
      expect(described_class.current_drafts_count(other)).to eq(30)
      expect(described_class.find_by(user_id: other.id, usage_date: Date.current).tokens_used).to eq(0)

      # Drafts exhausted MUST NOT raise base QuotaExceededError when calling charge! (tokens are fine).
      expect(described_class.charge!(other, input_tokens: 100, output_tokens: 0)).to eq(100)
      expect(described_class.current_drafts_count(other)).to eq(30) # drafts untouched by charge!
    end

    it "is atomic under concurrent inserts on a fresh user (race / cap exactly hit once)" do
      ActiveRecord::Base.connection_pool.with_connection { } # warm primary connection

      concurrency_level = 8
      gate = Concurrent::CountDownLatch.new(1)
      succeeded = Concurrent::AtomicFixnum.new(0)
      raised    = Concurrent::AtomicFixnum.new(0)

      # Seed at 28 so 2 threads succeed, 6 race for the final slot (Pro cap = 30).
      described_class.create!(user: pro_user, usage_date: Date.current, scenario_drafts_count: 28)

      threads = concurrency_level.times.map do
        Thread.new do
          ActiveRecord::Base.connection_pool.with_connection do
            gate.wait
            begin
              described_class.charge_draft!(pro_user)
              succeeded.increment
            rescue AiUsage::DraftAttemptsExceededError
              raised.increment
            end
          end
        end
      end

      gate.count_down
      threads.each(&:join)

      final = described_class.find_by(user_id: pro_user.id, usage_date: Date.current).scenario_drafts_count
      # Cap MUST be honored: exactly 2 successes, 6 raises.
      expect(succeeded.value).to eq(2)
      expect(raised.value).to eq(6)
      expect(final).to eq(30)
    ensure
      ActiveRecord::Base.connection_pool.disconnect!
    end
  end

  describe ".current_drafts_count" do
    let(:pro_user) { create(:user, role: :client, plan: Plan.find_by(name: "pro") || create(:plan)) }

    it "returns 0 when no row exists for today" do
      expect(described_class.current_drafts_count(user)).to eq(0)
    end

    it "returns the integer scenario_drafts_count for today after charge_draft!" do
      described_class.charge_draft!(pro_user)
      described_class.charge_draft!(pro_user)
      expect(described_class.current_drafts_count(pro_user)).to eq(2)
    end
  end

  describe ".refuse_if_drafts_exceeded!" do
    context "with a Free user (ai_draft_daily_limit: 0, ENF-05)" do
      it "raises DraftAttemptsExceededError immediately (0 used >= 0 limit) with limit 0" do
        expect do
          described_class.refuse_if_drafts_exceeded!(user)
        end.to raise_error(AiUsage::DraftAttemptsExceededError) { |err|
          expect(err.limit).to eq(0)
          expect(err.tokens_used).to eq(0)
        }
      end
    end

    context "with a Pro user (ai_draft_daily_limit: 30)" do
      let(:pro_user) { create(:user, role: :client, plan: Plan.find_by(name: "pro") || create(:plan)) }

      it "raises DraftAttemptsExceededError when current count is already at the Pro cap" do
        described_class.create!(user: pro_user, usage_date: Date.current, scenario_drafts_count: 30)

        expect do
          described_class.refuse_if_drafts_exceeded!(pro_user)
        end.to raise_error(AiUsage::DraftAttemptsExceededError) { |err|
          expect(err.limit).to eq(30)
          expect(err.tokens_used).to eq(30)
        }
      end

      it "returns the current count silently when below cap" do
        expect(described_class.refuse_if_drafts_exceeded!(pro_user)).to eq(0)
        described_class.charge_draft!(pro_user)
        expect(described_class.refuse_if_drafts_exceeded!(pro_user)).to eq(1)
      end
    end
  end

  describe "concurrent load", :concurrent do
    it "never overshoots the Free 2000-token limit under four racing writers" do
      expect(ActiveRecord::Base.connection_pool.size).to be >= 5

      concurrency_level = 4
      delta_per_call = 100
      calls_per_thread = 30
      gate = true

      threads = concurrency_level.times.map do
        Thread.new do
          ActiveRecord::Base.connection_pool.with_connection do
            true while gate

            calls_per_thread.times do
              begin
                described_class.charge!(user, input_tokens: delta_per_call, output_tokens: 0)
              rescue AiUsage::QuotaExceededError
                nil
              end
            end
          end
        end
      end

      gate = false
      threads.each(&:join)

      final_total = described_class.current_total(user)
      expect(final_total).to be <= PlanEntitlements.for(user).ai_daily_token_limit
    ensure
      ActiveRecord::Base.connection_pool.disconnect!
    end

    it "VERIFY-03: 4 concurrent sessions near 80% threshold never observe over-limit usage" do
      # Per CONTEXT D-09 / D-10: VERIFY-03 extends this existing describe in place.
      # Seed the user near 80% of the Free plan limit (2000 tokens) so the race window
      # is at the precise quota boundary.
      described_class.create!(user: user, usage_date: Date.current, tokens_used: 1_600)

      concurrency_level = 4
      delta_per_call    = 100
      calls_per_thread  = 30
      gate              = true

      threads = concurrency_level.times.map do
        Thread.new do
          ActiveRecord::Base.connection_pool.with_connection do
            true while gate
            calls_per_thread.times do
              begin
                described_class.charge!(user, input_tokens: delta_per_call, output_tokens: 0)
              rescue AiUsage::QuotaExceededError
                # Expected once total crosses the plan limit; loop continues so we
                # confirm the post-overflow total still does not exceed the cap.
                nil
              end
            end
          end
        end
      end

      gate = false
      threads.each(&:join)

      final_total = described_class.current_total(user)
      expect(final_total).to be <= PlanEntitlements.for(user).ai_daily_token_limit
    ensure
      ActiveRecord::Base.connection_pool.disconnect!
    end
  end
end
