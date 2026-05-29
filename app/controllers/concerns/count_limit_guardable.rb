# frozen_string_literal: true

require "zlib"

module CountLimitGuardable
  extend ActiveSupport::Concern

  # Distinct second-arg lock keys for device and scenario create paths (D-05).
  # Different values ensure the two resource types never contend with each other.
  RESOURCE_KEYS = { "device" => 1, "scenario" => 2 }.freeze

  private

  # Wraps the caller's block in a transaction holding a per-(user, resource_type)
  # transaction-scoped advisory lock (D-05, ENF-07).
  #
  # The lock is acquired via pg_advisory_xact_lock (transaction-scoped), which
  # is automatically released at commit or rollback — no leak risk (T-30-02).
  #
  # Usage:
  #   with_count_limit_lock(user_id: owner.id, resource_type: "device") do
  #     # count-check + .save live here — the TOCTOU window is closed
  #   end
  #
  # Returns the block's return value.
  def with_count_limit_lock(user_id:, resource_type:, &block)
    ApplicationRecord.transaction do
      ActiveRecord::Base.connection.exec_query(
        "SELECT pg_advisory_xact_lock($1, $2)",
        "PlanLimit Lock",
        [ advisory_int4(user_id), RESOURCE_KEYS.fetch(resource_type) ]
      )
      yield
    end
  end

  # Derives a stable signed int4 from a UUID string for use as the first
  # pg_advisory_xact_lock key (two-arg form requires int4 keys).
  # Zlib.crc32 collisions across distinct UUIDs only cause harmless
  # over-serialization, never a cap bypass (T-30-03 — accepted risk).
  def advisory_int4(uuid)
    [ Zlib.crc32(uuid.to_s) ].pack("L").unpack1("l")
  end
end
