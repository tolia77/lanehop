# frozen_string_literal: true

require "rails_helper"

RSpec.describe CommandPolicy::IrreversibleScanner do
  describe ".dangerous?" do
    it "is false for a harmless single command" do
      expect(described_class.dangerous?(binary: "ls", args: %w[-la])).to be(false)
    end

    it "is false for a harmless pipeline" do
      expect(described_class.dangerous?(binary: "tasklist", args: %w[| findstr Memory])).to be(false)
    end

    it "catches an irreversible command in the leading position" do
      expect(described_class.dangerous?(binary: "rm", args: %w[-rf /])).to be(true)
    end

    it "catches an irreversible command hidden after a pipe" do
      expect(described_class.dangerous?(binary: "ls", args: %w[| rm -rf /])).to be(true)
    end

    it "catches an irreversible command after a semicolon or &&" do
      expect(described_class.dangerous?(binary: "echo", args: %w[hi ; mkfs.ext4 /dev/sda])).to be(true)
      expect(described_class.dangerous?(binary: "echo", args: %w[hi && dd of=/dev/sda])).to be(true)
    end
  end

  describe ".compound?" do
    it "is false for a single command" do
      expect(described_class.compound?(binary: "ls", args: %w[-la])).to be(false)
    end

    it "is true when a shell operator token is present" do
      expect(described_class.compound?(binary: "tasklist", args: %w[| findstr Memory])).to be(true)
    end
  end
end
