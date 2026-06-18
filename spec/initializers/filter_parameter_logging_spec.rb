require "rails_helper"

# Regression guard.
#
# Asserts that `config/initializers/filter_parameter_logging.rb` retains
# the `:prompt`, `:draft`, and `:command_steps` keys in
# `Rails.application.config.filter_parameters`. These three keys scrub
# operator prompts, AI-drafted scenarios, and per-step command details
# from Rails request logs — a future refactor MUST NOT silently drop them.
RSpec.describe "config.filter_parameters" do
  # Snapshot the raw config array at describe-block evaluation time (file
  # load), before any request spec can trigger Rails.application.env_config,
  # which calls config.filter_parameters.replace(...) to compile the symbols
  # into a single Regexp in-place.  Using a closure-local dup here keeps this
  # spec isolated from that shared-state mutation.
  snapshot = Rails.application.config.filter_parameters.dup
  let(:filters) { snapshot }

  it "scrubs operator-supplied prompt content" do
    expect(filters).to include(:prompt)
  end

  it "scrubs AI-drafted scenario payloads" do
    expect(filters).to include(:draft)
  end

  it "scrubs per-step command details" do
    expect(filters).to include(:command_steps)
  end
end
