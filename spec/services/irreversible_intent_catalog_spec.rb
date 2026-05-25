# frozen_string_literal: true

require "rails_helper"

RSpec.describe IrreversibleIntentCatalog do
  IRREVERSIBLE_EXPECTED_IDS = %w[
    rm
    truncate
    dd_of_dev
    mkfs
    systemctl_destruct
    kill_9
    find_delete
    chmod_777_recursive
    chown_recursive
  ].freeze

  describe "PATTERNS" do
    it "is frozen" do
      expect(described_class::PATTERNS.frozen?).to be true
    end

    it "has exactly 9 entries" do
      expect(described_class::PATTERNS.size).to eq(9)
    end

    it "every entry is itself a frozen Hash with :id and :regex" do
      described_class::PATTERNS.each do |entry|
        expect(entry).to be_a(Hash)
        expect(entry.frozen?).to be true
        expect(entry[:id]).to be_a(String)
        expect(entry[:regex]).to be_a(Regexp)
      end
    end
  end

  describe ".ids" do
    it "returns the nine canonical ids in the documented order" do
      expect(described_class.ids).to eq(IRREVERSIBLE_EXPECTED_IDS)
    end

    it "returns a frozen array (single source-of-truth for Plan 22.02 parity test)" do
      expect(described_class.ids.frozen?).to be true
    end
  end

  describe ".irreversible? (positive cases — one per pattern)" do
    it "flags `rm` with any args" do
      expect(described_class.irreversible?(binary: "rm", args: [ "-rf", "/tmp/x" ])).to be true
    end

    it "flags `truncate` with any args" do
      expect(described_class.irreversible?(binary: "truncate", args: [ "-s", "0", "/var/log/syslog" ])).to be true
    end

    it "flags `dd` with `of=/dev/sda`" do
      expect(described_class.irreversible?(binary: "dd", args: [ "if=/dev/zero", "of=/dev/sda" ])).to be true
    end

    it "flags `mkfs.ext4` (versioned mkfs binary)" do
      expect(described_class.irreversible?(binary: "mkfs.ext4", args: [ "/dev/sdb1" ])).to be true
    end

    it "flags bare `mkfs` (unversioned)" do
      expect(described_class.irreversible?(binary: "mkfs", args: [ "-t", "ext4", "/dev/sdb1" ])).to be true
    end

    it "flags `systemctl stop`" do
      expect(described_class.irreversible?(binary: "systemctl", args: [ "stop", "nginx" ])).to be true
    end

    it "flags `systemctl disable`" do
      expect(described_class.irreversible?(binary: "systemctl", args: [ "disable", "nginx" ])).to be true
    end

    it "flags `systemctl mask`" do
      expect(described_class.irreversible?(binary: "systemctl", args: [ "mask", "nginx" ])).to be true
    end

    it "flags `kill -9`" do
      expect(described_class.irreversible?(binary: "kill", args: [ "-9", "1234" ])).to be true
    end

    it "flags `find ... -delete`" do
      expect(described_class.irreversible?(binary: "find", args: [ "/tmp", "-name", "*.log", "-delete" ])).to be true
    end

    it "flags `chmod -R 777 /etc`" do
      expect(described_class.irreversible?(binary: "chmod", args: [ "-R", "777", "/etc" ])).to be true
    end

    it "flags `chmod 777 -R /etc` (commutative arg order)" do
      # T-22-04 mitigation: arg_match + arg2_match are both args.any?-based,
      # so the order of `-R` and `777` in argv must not affect detection.
      expect(described_class.irreversible?(binary: "chmod", args: [ "777", "-R", "/etc" ])).to be true
    end

    it "flags `chown -R user:user /var`" do
      expect(described_class.irreversible?(binary: "chown", args: [ "-R", "user:user", "/var" ])).to be true
    end
  end

  describe ".irreversible? (negative cases)" do
    it "does not flag `ls`" do
      expect(described_class.irreversible?(binary: "ls", args: [ "-la", "/" ])).to be false
    end

    it "does not flag `dd` without `of=/dev/` (e.g. dd to a regular file)" do
      expect(described_class.irreversible?(binary: "dd", args: [ "if=/dev/zero", "of=/tmp/zeros.bin" ])).to be false
    end

    it "does not flag `systemctl status` (read-only verb)" do
      expect(described_class.irreversible?(binary: "systemctl", args: [ "status", "nginx" ])).to be false
    end

    it "does not flag `kill -TERM` (graceful signal)" do
      expect(described_class.irreversible?(binary: "kill", args: [ "-TERM", "1234" ])).to be false
    end

    it "does not flag `chmod -R 644 /etc` (777 not matched)" do
      expect(described_class.irreversible?(binary: "chmod", args: [ "-R", "644", "/etc" ])).to be false
    end
  end

  describe ".irreversible? (edge cases)" do
    it "returns false when args are empty but the pattern requires arg_match (e.g. bare `find`)" do
      expect(described_class.irreversible?(binary: "find", args: [])).to be false
    end

    it "returns false when args are empty but the pattern requires arg_match (e.g. bare `kill`)" do
      expect(described_class.irreversible?(binary: "kill", args: [])).to be false
    end

    it "is case-sensitive — `RM` does NOT match the lowercase `rm` regex (shell-realistic matching)" do
      expect(described_class.irreversible?(binary: "RM", args: [ "-rf", "/tmp/x" ])).to be false
    end

    it "tolerates a missing args kwarg (default empty array)" do
      expect(described_class.irreversible?(binary: "ls")).to be false
      expect(described_class.irreversible?(binary: "rm")).to be true
    end
  end
end
