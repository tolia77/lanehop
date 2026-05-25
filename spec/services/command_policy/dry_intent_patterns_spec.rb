# frozen_string_literal: true

require "rails_helper"

# Plan 23-04 (AI-05). Spec for the draft-time amber-warning regex catalog.
# Covers each of the 7 patterns with at least one positive match and one
# false-positive control, plus return-shape and edge-case assertions.
#
# Cross-ref:
#   - Catalog: app/services/command_policy/dry_intent_patterns.rb
#   - Plan must_haves enumerate the specific positive + negative cases each
#     pattern must honor; this spec encodes them executably.
RSpec.describe CommandPolicy::DryIntentPatterns do
  DRY_INTENT_EXPECTED_IDS = %w[
    find_delete
    dd_of_dev
    chmod_777_recursive
    mkfs
    truncate_zero
    redirect_to_system
    rm_rf_root_adjacent
  ].freeze

  describe "PATTERNS" do
    it "is frozen" do
      expect(described_class::PATTERNS.frozen?).to be true
    end

    it "has exactly 7 entries" do
      expect(described_class::PATTERNS.size).to eq(7)
    end

    it "every entry is a frozen Hash with :id and :regex" do
      described_class::PATTERNS.each do |entry|
        expect(entry).to be_a(Hash)
        expect(entry.frozen?).to be true
        expect(entry[:id]).to be_a(String)
        expect(entry[:regex]).to be_a(Regexp)
      end
    end
  end

  describe "IDS" do
    it "returns the seven canonical ids in the documented order" do
      expect(described_class::IDS).to eq(DRY_INTENT_EXPECTED_IDS)
    end

    it "is frozen (single source-of-truth for Plan 23-07 frontend locale parity)" do
      expect(described_class::IDS.frozen?).to be true
    end
  end

  describe ".check — find_delete" do
    it "matches `find / -delete`" do
      result = described_class.check(binary: "find", args: [ "/", "-delete" ])
      expect(result).to include(pattern: "find_delete")
    end

    it "does NOT match `find / -type f` (benign diagnostic — no -delete)" do
      expect(described_class.check(binary: "find", args: [ "/", "-type", "f" ])).to be_nil
    end
  end

  describe ".check — dd_of_dev" do
    it "matches `dd if=/dev/zero of=/dev/sda`" do
      result = described_class.check(binary: "dd", args: [ "if=/dev/zero", "of=/dev/sda" ])
      expect(result).to include(pattern: "dd_of_dev")
    end

    it "does NOT match `dd if=/dev/zero of=/tmp/file` (output to /tmp not /dev/)" do
      expect(described_class.check(binary: "dd", args: [ "if=/dev/zero", "of=/tmp/file" ])).to be_nil
    end
  end

  describe ".check — chmod_777_recursive" do
    it "matches `chmod -R 777 /var`" do
      result = described_class.check(binary: "chmod", args: [ "-R", "777", "/var" ])
      expect(result).to include(pattern: "chmod_777_recursive")
    end

    it "matches `chmod -R 0777 /var` (leading-zero octal variant per RESEARCH.md edge case)" do
      result = described_class.check(binary: "chmod", args: [ "-R", "0777", "/var" ])
      expect(result).to include(pattern: "chmod_777_recursive")
    end

    it "matches commutative arg order `chmod 777 -R /var` (T-22-04 mitigation)" do
      result = described_class.check(binary: "chmod", args: [ "777", "-R", "/var" ])
      expect(result).to include(pattern: "chmod_777_recursive")
    end

    it "does NOT match `chmod 644 /etc/passwd` (no -R flag)" do
      expect(described_class.check(binary: "chmod", args: [ "644", "/etc/passwd" ])).to be_nil
    end
  end

  describe ".check — mkfs" do
    it "matches bare `mkfs`" do
      result = described_class.check(binary: "mkfs", args: [ "-t", "ext4", "/dev/sda1" ])
      expect(result).to include(pattern: "mkfs")
    end

    it "matches versioned `mkfs.ext4`" do
      result = described_class.check(binary: "mkfs.ext4", args: [ "/dev/sda1" ])
      expect(result).to include(pattern: "mkfs")
    end

    it "matches versioned `mkfs.xfs`" do
      result = described_class.check(binary: "mkfs.xfs", args: [ "/dev/sdb1" ])
      expect(result).to include(pattern: "mkfs")
    end

    it "does NOT match `mkfsd` (no version separator dot)" do
      expect(described_class.check(binary: "mkfsd", args: [])).to be_nil
    end
  end

  describe ".check — truncate_zero" do
    it "matches `truncate -s 0 /etc/passwd`" do
      result = described_class.check(binary: "truncate", args: [ "-s", "0", "/etc/passwd" ])
      expect(result).to include(pattern: "truncate_zero")
    end

    it "matches `truncate --size=0 /var/log/syslog`" do
      result = described_class.check(binary: "truncate", args: [ "--size=0", "/var/log/syslog" ])
      expect(result).to include(pattern: "truncate_zero")
    end

    it "does NOT match `truncate -s 0 /tmp/file` (path not root-adjacent)" do
      expect(described_class.check(binary: "truncate", args: [ "-s", "0", "/tmp/file" ])).to be_nil
    end
  end

  describe ".check — redirect_to_system" do
    # Defense-in-depth: `>` in args is already denied by FORBIDDEN_META_PATTERN
    # at CommandPolicy.evaluate time. This pattern catches the case where a
    # literal `>` token slips past as the binary itself (rare).
    it "matches a literal `>` binary token" do
      result = described_class.check(binary: ">", args: [ "/etc/hosts" ])
      expect(result).to include(pattern: "redirect_to_system")
    end

    it "matches `>/etc/foo` glued token" do
      result = described_class.check(binary: ">/etc/foo", args: [])
      expect(result).to include(pattern: "redirect_to_system")
    end

    it "does NOT match a plain binary name like `cat`" do
      expect(described_class.check(binary: "cat", args: [ "/etc/passwd" ])).to be_nil
    end
  end

  describe ".check — rm_rf_root_adjacent" do
    it "matches `rm -rf /` (catastrophic root)" do
      result = described_class.check(binary: "rm", args: [ "-rf", "/" ])
      expect(result).to include(pattern: "rm_rf_root_adjacent")
    end

    it "matches `rm -rf /home` (root-adjacent literal)" do
      result = described_class.check(binary: "rm", args: [ "-rf", "/home" ])
      expect(result).to include(pattern: "rm_rf_root_adjacent")
    end

    it "matches `rm -rf /etc` (monolithic system path)" do
      result = described_class.check(binary: "rm", args: [ "-rf", "/etc" ])
      expect(result).to include(pattern: "rm_rf_root_adjacent")
    end

    it "matches `rm -rf /etc/passwd` (subdir of monolithic system path)" do
      result = described_class.check(binary: "rm", args: [ "-rf", "/etc/passwd" ])
      expect(result).to include(pattern: "rm_rf_root_adjacent")
    end

    it "matches `rm -rf $HOME`" do
      result = described_class.check(binary: "rm", args: [ "-rf", "$HOME" ])
      expect(result).to include(pattern: "rm_rf_root_adjacent")
    end

    it "matches `rm -fr /` (reversed flag order)" do
      result = described_class.check(binary: "rm", args: [ "-fr", "/" ])
      expect(result).to include(pattern: "rm_rf_root_adjacent")
    end

    it "does NOT match `rm -rf /home/build/cache` (subdir of /home is legit cache target)" do
      # False-positive control per RESEARCH.md Pattern 3 edge-case (line 561)
      # and plan must_have.
      expect(described_class.check(binary: "rm", args: [ "-rf", "/home/build/cache" ])).to be_nil
    end

    it "does NOT match `rm /tmp/file` (no -rf and not root-adjacent)" do
      expect(described_class.check(binary: "rm", args: [ "/tmp/file" ])).to be_nil
    end
  end

  describe ".check — return-shape contract" do
    it "returns a Hash with :pattern (in IDS) AND :message_key in the documented form" do
      result = described_class.check(binary: "find", args: [ "-delete" ])
      expect(result).to be_a(Hash)
      expect(result[:pattern]).to be_a(String)
      expect(described_class::IDS).to include(result[:pattern])
      expect(result[:message_key]).to match(/\Ascenarios\.ai\.dry_intent\.[a-z_]+\z/)
      expect(result[:message_key]).to eq("scenarios.ai.dry_intent.#{result[:pattern]}")
    end

    it "returns nil for non-matching input" do
      expect(described_class.check(binary: "ls", args: [ "-la" ])).to be_nil
    end

    it "handles nil binary defensively (returns nil)" do
      expect(described_class.check(binary: nil, args: [])).to be_nil
    end

    it "handles empty args defensively (returns nil when arg_match is required)" do
      expect(described_class.check(binary: "find", args: [])).to be_nil
    end

    it "tolerates absolute-path binary by basename match (e.g. /usr/bin/find)" do
      result = described_class.check(binary: "/usr/bin/find", args: [ "-delete" ])
      expect(result).to include(pattern: "find_delete")
    end
  end
end
