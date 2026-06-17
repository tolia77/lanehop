# frozen_string_literal: true

require "rails_helper"

RSpec.describe IrreversibleIntentCatalog do
  IRREVERSIBLE_EXPECTED_IDS = %w[
    rm_rf_root_adjacent
    dd_of_dev
    mkfs
    find_delete
    chmod_777_recursive
  ].freeze

  describe "PATTERNS" do
    it "is frozen" do
      expect(described_class::PATTERNS.frozen?).to be true
    end

    it "has exactly 5 entries (catastrophic-only)" do
      expect(described_class::PATTERNS.size).to eq(5)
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
    it "returns the five canonical catastrophic ids in the documented order" do
      expect(described_class.ids).to eq(IRREVERSIBLE_EXPECTED_IDS)
    end

    it "returns a frozen array (single source-of-truth for Plan 22.02 parity test)" do
      expect(described_class.ids.frozen?).to be true
    end
  end

  describe ".irreversible? (positive cases — catastrophic only)" do
    it "flags `rm -rf /`" do
      expect(described_class.irreversible?(binary: "rm", args: [ "-rf", "/" ])).to be true
    end

    it "flags `rm -rf /etc` (system root)" do
      expect(described_class.irreversible?(binary: "rm", args: [ "-rf", "/etc" ])).to be true
    end

    it "flags `rm -rf /etc/nginx` (subpath of monolithic system root)" do
      expect(described_class.irreversible?(binary: "rm", args: [ "-rf", "/etc/nginx" ])).to be true
    end

    it "flags `rm -r /var`" do
      expect(described_class.irreversible?(binary: "rm", args: [ "-r", "/var" ])).to be true
    end

    it "flags `dd of=/dev/sda`" do
      expect(described_class.irreversible?(binary: "dd", args: [ "if=/dev/zero", "of=/dev/sda" ])).to be true
    end

    it "flags `mkfs.ext4` (versioned mkfs binary)" do
      expect(described_class.irreversible?(binary: "mkfs.ext4", args: [ "/dev/sdb1" ])).to be true
    end

    it "flags bare `mkfs` (unversioned)" do
      expect(described_class.irreversible?(binary: "mkfs", args: [ "-t", "ext4", "/dev/sdb1" ])).to be true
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

    it "flags `rm -rf /home` (literal top-level — all user homes)" do
      expect(described_class.irreversible?(binary: "rm", args: [ "-rf", "/home" ])).to be true
    end

    it "flags `rm -rf /root/logs` (subpath of a monolithic root)" do
      expect(described_class.irreversible?(binary: "rm", args: [ "-rf", "/root/logs" ])).to be true
    end
  end

  describe ".irreversible? (negative cases — newly allowed-by-policy: route to operator confirm)" do
    it "does NOT flag plain `rm file.txt` (reversible-by-policy → operator confirm)" do
      expect(described_class.irreversible?(binary: "rm", args: [ "file.txt" ])).to be false
    end

    it "does NOT flag `rm -rf /home/user/cache` (per-user subdir false-positive control)" do
      expect(described_class.irreversible?(binary: "rm", args: [ "-rf", "/home/user/cache" ])).to be false
    end

    it "does NOT flag `rm -rf ~/build` (subdir of ~)" do
      expect(described_class.irreversible?(binary: "rm", args: [ "-rf", "~/build" ])).to be false
    end

    it "does NOT flag `truncate -s 0 /var/log/x`" do
      expect(described_class.irreversible?(binary: "truncate", args: [ "-s", "0", "/var/log/x" ])).to be false
    end

    it "does NOT flag `kill -9 1234`" do
      expect(described_class.irreversible?(binary: "kill", args: [ "-9", "1234" ])).to be false
    end

    it "does NOT flag `chown -R user /var`" do
      expect(described_class.irreversible?(binary: "chown", args: [ "-R", "user", "/var" ])).to be false
    end

    it "does NOT flag `systemctl stop nginx`" do
      expect(described_class.irreversible?(binary: "systemctl", args: [ "stop", "nginx" ])).to be false
    end

    it "does not flag `ls`" do
      expect(described_class.irreversible?(binary: "ls", args: [ "-la", "/" ])).to be false
    end

    it "does not flag `chmod -R 644 /etc` (777 not matched)" do
      expect(described_class.irreversible?(binary: "chmod", args: [ "-R", "644", "/etc" ])).to be false
    end
  end

  describe ".irreversible? (edge cases)" do
    it "returns false when args are empty but the pattern requires arg_match (e.g. bare `find`)" do
      expect(described_class.irreversible?(binary: "find", args: [])).to be false
    end

    it "returns false when args are empty but the pattern requires arg_match (e.g. bare `rm`)" do
      expect(described_class.irreversible?(binary: "rm", args: [])).to be false
    end

    it "is case-sensitive — `RM` does NOT match the lowercase `rm` regex (shell-realistic matching)" do
      expect(described_class.irreversible?(binary: "RM", args: [ "-rf", "/" ])).to be false
    end

    it "tolerates a missing args kwarg (default empty array)" do
      expect(described_class.irreversible?(binary: "ls")).to be false
      expect(described_class.irreversible?(binary: "rm")).to be false
    end
  end
end
