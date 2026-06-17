# frozen_string_literal: true

require "rails_helper"
require "digest"
require "json"

# SAFETY-04: hash-snapshot test. Asserts the SHA-256 of the policy inputs
# matches the checked-in `command_policy_snapshot.txt`. Bumping READ_ONLY or
# IrreversibleIntentCatalog.ids without ALSO bumping CommandPolicy::VERSION
# and regenerating the snapshot fails this test.
RSpec.describe "CommandPolicy snapshot" do
  SNAPSHOT_PATH = Rails.root.join("command_policy_snapshot.txt").freeze

  def self.compute_hash
    payload = CommandPolicy::READ_ONLY.sort.to_json +
              IrreversibleIntentCatalog.ids.sort.to_json
    Digest::SHA256.hexdigest(payload)
  end

  it "matches the checked-in snapshot for CommandPolicy::VERSION = #{CommandPolicy::VERSION}" do
    expect(File.exist?(SNAPSHOT_PATH)).to be(true), "missing #{SNAPSHOT_PATH}; regenerate with `rake command_policy:snapshot` or hand-update"
    expected = File.read(SNAPSHOT_PATH).strip
    actual = "#{CommandPolicy::VERSION} #{self.class.compute_hash}"
    expect(actual).to eq(expected), <<~MSG
      CommandPolicy inputs changed without bumping VERSION + snapshot.
      Expected: #{expected}
      Actual:   #{actual}
      Fix: bump CommandPolicy::VERSION and rewrite #{SNAPSHOT_PATH} with the line above.
    MSG
  end
end
