# frozen_string_literal: true

class AiUsage < ApplicationRecord
  belongs_to :user

  class QuotaExceededError < StandardError
    attr_reader :user_id, :tokens_used, :limit

    def initialize(user_id:, tokens_used:, limit:)
      @user_id = user_id
      @tokens_used = tokens_used
      @limit = limit
      super("quota exceeded: user=#{user_id} used=#{tokens_used}/#{limit}")
    end
  end

  class DraftAttemptsExceededError < QuotaExceededError; end

  def self.charge!(user, input_tokens:, output_tokens:)
    limit  = PlanEntitlements.for(user).ai_daily_token_limit
    delta  = input_tokens.to_i + output_tokens.to_i
    today  = Date.current

    if delta > limit
      raise QuotaExceededError.new(user_id: user.id, tokens_used: delta, limit: limit)
    end

    sql = <<~SQL.squish
      WITH attempted AS (
        INSERT INTO ai_usages (user_id, usage_date, tokens_used, created_at, updated_at)
        VALUES ($1, $2, $3, NOW(), NOW())
        ON CONFLICT (user_id, usage_date)
        DO UPDATE SET
          tokens_used = ai_usages.tokens_used + EXCLUDED.tokens_used,
          updated_at  = NOW()
        WHERE ai_usages.tokens_used + EXCLUDED.tokens_used <= $4
        RETURNING tokens_used, TRUE AS applied
      ),
      existing AS (
        SELECT tokens_used
        FROM ai_usages
        WHERE user_id = $1 AND usage_date = $2
      )
      SELECT
        COALESCE(
          (SELECT tokens_used FROM attempted),
          (SELECT tokens_used + $3 FROM existing),
          $3
        ) AS tokens_used,
        COALESCE((SELECT applied FROM attempted), FALSE) AS applied
    SQL

    # Coerce Float::INFINITY to the max bigint sentinel for the SQL $4 parameter only.
    # Postgres cannot bind a Ruby Float::INFINITY to a bigint comparison column; the
    # Ruby-level `delta > limit` guard above still uses the true Float::INFINITY so
    # admin/unlimited users are never blocked by that check (T-29-09).
    sql_limit = limit == Float::INFINITY ? 9_223_372_036_854_775_807 : limit
    result = connection.exec_query(sql, "AiUsage Charge", [ user.id, today, delta, sql_limit ])
    new_total, applied = result.rows.first
    new_total = new_total.to_i
    applied = ActiveModel::Type::Boolean.new.cast(applied)

    unless applied
      raise QuotaExceededError.new(user_id: user.id, tokens_used: new_total, limit: limit)
    end

    new_total
  end

  def self.current_total(user)
    today  = Date.current

    sql = <<~SQL.squish
      INSERT INTO ai_usages (user_id, usage_date, tokens_used, created_at, updated_at)
      VALUES ($1, $2, 0, NOW(), NOW())
      ON CONFLICT (user_id, usage_date)
      DO UPDATE SET
        tokens_used = ai_usages.tokens_used + 0,
        updated_at = NOW()
      RETURNING tokens_used
    SQL

    result = connection.exec_query(sql, "AiUsage Read", [ user.id, today ])
    result.rows.first&.first.to_i
  end

  def self.refuse_if_exceeded!(user)
    limit = PlanEntitlements.for(user).ai_daily_token_limit
    used  = current_total(user)
    if used >= limit
      raise QuotaExceededError.new(user_id: user.id, tokens_used: used, limit: limit)
    end

    used
  end

  def self.charge_draft!(user)
    limit = PlanEntitlements.for(user).ai_draft_daily_limit
    today = Date.current

    # Pre-check: refuse immediately when one draft would exceed the cap.
    # This mirrors the `delta > limit` upfront guard in charge! and is required
    # for the zero-limit (Free) case — the CTE INSERT path succeeds without the
    # WHERE filter when there is no existing row, so a zero-cap must be caught here.
    if 1 > limit
      used = current_drafts_count(user)
      raise DraftAttemptsExceededError.new(user_id: user.id, tokens_used: used, limit: limit)
    end

    # Coerce Float::INFINITY to the max integer sentinel for the SQL $3 parameter only.
    # scenario_drafts_count is an integer column (max 2_147_483_647); the Ruby-level raise
    # after a non-applied upsert still uses the true limit value so unlimited tiers (admin)
    # are never spuriously blocked (T-30-07).
    sql_limit = limit == Float::INFINITY ? 2_147_483_647 : limit

    sql = <<~SQL.squish
      WITH attempted AS (
        INSERT INTO ai_usages (user_id, usage_date, scenario_drafts_count, created_at, updated_at)
        VALUES ($1, $2, 1, NOW(), NOW())
        ON CONFLICT (user_id, usage_date)
        DO UPDATE SET
          scenario_drafts_count = ai_usages.scenario_drafts_count + 1,
          updated_at            = NOW()
        WHERE ai_usages.scenario_drafts_count + 1 <= $3
        RETURNING scenario_drafts_count, TRUE AS applied
      ),
      existing AS (
        SELECT scenario_drafts_count
        FROM ai_usages
        WHERE user_id = $1 AND usage_date = $2
      )
      SELECT
        COALESCE(
          (SELECT scenario_drafts_count FROM attempted),
          (SELECT scenario_drafts_count + 1 FROM existing),
          1
        ) AS scenario_drafts_count,
        COALESCE((SELECT applied FROM attempted), FALSE) AS applied
    SQL

    result = connection.exec_query(sql, "AiUsage ChargeDraft", [ user.id, today, sql_limit ])
    new_count, applied = result.rows.first
    new_count = new_count.to_i
    applied = ActiveModel::Type::Boolean.new.cast(applied)

    unless applied
      raise DraftAttemptsExceededError.new(user_id: user.id, tokens_used: new_count, limit: limit)
    end

    new_count
  end

  def self.current_drafts_count(user)
    where(user_id: user.id, usage_date: Date.current).pick(:scenario_drafts_count).to_i
  end

  def self.refuse_if_drafts_exceeded!(user)
    limit = PlanEntitlements.for(user).ai_draft_daily_limit
    used  = current_drafts_count(user)
    if used >= limit
      raise DraftAttemptsExceededError.new(user_id: user.id, tokens_used: used, limit: limit)
    end

    used
  end
end
