# frozen_string_literal: true

require "dry-schema"

# AiTools is the umbrella module for the LLM-callable tools (run_command,
# list_processes, kill_process). Each concrete tool subclasses
# AiTools::Base; the Base.const_added(:NAME) hook auto-registers the subclass
# under its NAME so `AiTools.fetch("run_command")` returns the class object.
#
# Layout mirrors CommandPolicy: this file defines the namespace, the sibling
# app/services/ai_tools/ directory holds its members. app/services is a
# default Rails autoload root, so Zeitwerk maps
# app/services/ai_tools/base.rb -> AiTools::Base with no configuration.
module AiTools
  TOOLS_DIR = "app/services/ai_tools"

  # Process-global registry: tool name (string) -> AiTools::Base subclass.
  # One Ruby class per tool: declaring `class NewTool < AiTools::Base` is
  # enough -- no manual registration call needed.
  REGISTRY = {}

  module_function

  # Register a tool class under its NAME constant. Called automatically from
  # the Base.const_added(:NAME) hook (see Base). Subclasses without a
  # NAME constant (i.e. abstract intermediates or test stubs created via
  # `Class.new(Base)`) are skipped so they do not pollute the registry.
  def register(klass)
    return unless klass.const_defined?(:NAME, false) && klass::NAME
    REGISTRY[klass::NAME] = klass
  end

  # AgentRunner calls this to look up the class for an emitted
  # tool_call. Raises ArgumentError on unknown name; AgentRunner converts
  # that into a `{error: "unknown_tool"}` tool result and lets the loop
  # iterate one turn.
  def fetch(name)
    load_tools!
    REGISTRY.fetch(name) { raise ArgumentError, "Unknown AI tool: #{name}" }
  end

  # OpenRouterClient (via AgentRunner) consumes this for the `tools:` field
  # of every request. The dry-schema -> JSON Schema conversion is the single
  # source of truth for each tool's parameter shape.
  def all_definitions
    load_tools!
    REGISTRY.values.map(&:to_openrouter_definition)
  end

  # Resolve every tool constant so REGISTRY is fully populated before a
  # lookup. Rails' eager_load is false in dev/test, so without this the tools
  # would only register on first explicit const reference and
  # `AiTools.fetch("run_command")` from a fresh runner would miss.
  #
  # Called on every fetch/all_definitions rather than once at boot: const_get
  # goes through the autoloader, so after a dev reload it returns the freshly
  # loaded class and `register` overwrites the stale REGISTRY entry.
  def load_tools!
    Dir.glob(Rails.root.join(TOOLS_DIR, "*.rb")).sort.each do |path|
      const_name = File.basename(path, ".rb").camelize
      next if const_name == "Base"
      const_get(const_name)
    end
  end
end
