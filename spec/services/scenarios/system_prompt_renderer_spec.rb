# frozen_string_literal: true

require "rails_helper"

RSpec.describe Scenarios::SystemPromptRenderer do
  describe "LOCALE_NAMES" do
    it "exposes exactly :en and :uk" do
      expect(described_class::LOCALE_NAMES.keys.sort).to eq(%i[en uk])
    end

    it "maps :en to English and :uk to Ukrainian" do
      expect(described_class::LOCALE_NAMES.fetch(:en)).to eq("English")
      expect(described_class::LOCALE_NAMES.fetch(:uk)).to eq("Ukrainian")
    end
  end

  describe ".call(locale:)" do
    it "renders the EN locale directive when locale is :en (D-09)" do
      prompt = described_class.call(locale: :en)

      expect(prompt).to be_a(String)
      expect(prompt).to include("English (en)")
    end

    it "renders the UK locale directive when locale is :uk (D-09)" do
      prompt = described_class.call(locale: :uk)

      expect(prompt).to include("Ukrainian (uk)")
    end

    it "falls back to :en for unknown locales (Pitfall #4 acceptance)" do
      prompt = described_class.call(locale: :fr)

      expect(prompt).to include("English (en)")
      expect(prompt).not_to include("French")
    end

    it "normalizes string locale input (e.g. 'uk' from Accept-Language parser)" do
      prompt = described_class.call(locale: "uk")

      expect(prompt).to include("Ukrainian (uk)")
    end

    it "falls back to :en when locale arg is nil-ish or unrecognized string" do
      prompt = described_class.call(locale: "xx")

      expect(prompt).to include("English (en)")
    end

    it "includes every do-not-use token (D-07 explicit deny list)" do
      prompt = described_class.call(locale: :en)

      %w[rm dd\ of=/dev/ mkfs chmod\ -R\ 777 truncate\ -s\ 0 kill\ -9].each do |needle|
        # The needle uses \ to embed spaces; %w decodes those literally.
        expect(prompt).to include(needle), "expected prompt to mention '#{needle}'"
      end
    end

    it "includes safe diagnostic binary hints (D-07)" do
      prompt = described_class.call(locale: :en)

      %w[ls cat ps df du journalctl].each do |hint|
        expect(prompt).to include(hint), "expected prompt to mention '#{hint}'"
      end
      # systemctl status is multi-token — assert as a phrase.
      expect(prompt).to include("systemctl status")
    end

    it "does NOT dump the canonical CommandPolicy allow-list (PROJECT.md 'AI not allow-list-aware')" do
      prompt = described_class.call(locale: :en)

      # No reference to the canonical constant name + no overly long
      # alphabetized bullet list (proxy for "no allow-list dump").
      expect(prompt).not_to include("BINARY_PATHS")
      expect(prompt).not_to include("ALLOW_LIST")
      expect(prompt).not_to include("CommandPolicy::")

      # Bounded prompt — AI-SPEC §4 budgets 800–1500 tokens; the curated-hint
      # template fits well under 60 LOC.
      expect(prompt.lines.size).to be <= 60
    end

    it "mentions the brevity guidance (≤ 80 char per-step descriptions)" do
      prompt = described_class.call(locale: :en)

      expect(prompt).to match(/80/)
    end

    it "is stable across calls (pure function, no side effects)" do
      a = described_class.call(locale: :uk)
      b = described_class.call(locale: :uk)

      expect(a).to eq(b)
    end
  end
end
