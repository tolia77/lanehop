# frozen_string_literal: true

require_relative "../irreversible_intent_catalog"

# CommandPolicy::IrreversibleScanner
# Splits a flat command token list ([binary, *args]) into sub-commands on
# shell operator tokens and asks IrreversibleIntentCatalog whether ANY
# sub-command is irreversible. This is what lets us allow pipes while still
# hard-denying `ls | rm -rf /` — the dangerous segment is checked regardless
# of its position in the pipeline.
module CommandPolicy
  module IrreversibleScanner
    module_function

    # Standalone operator tokens that separate sub-commands. AI-generated argv
    # arrays carry these as their own elements (e.g. ["|","findstr","Memory"]).
    OPERATOR_TOKENS = %w[| || && ; &].freeze

    def dangerous?(binary:, args: [])
      segments(binary, args).any? do |seg|
        head, *rest = seg
        next false if head.nil? || head.empty?
        bare = head.split(%r{[/\\]}).last.to_s
        IrreversibleIntentCatalog.irreversible?(binary: bare, args: rest)
      end
    end

    def compound?(binary:, args: [])
      tokens(binary, args).any? { |t| OPERATOR_TOKENS.include?(t) }
    end

    def tokens(binary, args)
      [binary.to_s, *Array(args).map(&:to_s)].reject(&:empty?)
    end

    # => [[seg1 tokens...], [seg2 tokens...], ...]
    def segments(binary, args)
      tokens(binary, args).each_with_object([[]]) do |tok, acc|
        if OPERATOR_TOKENS.include?(tok)
          acc << []
        else
          acc.last << tok
        end
      end.reject(&:empty?)
    end
  end
end
