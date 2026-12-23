# frozen_string_literal: true

module AiTools
  # Terminate a process by integer PID. Wire payload maps to the
  # existing `terminal.killProcess` desktop command. `Dry::Schema.JSON`
  # (not `.Params`) is used so a string `"1234"` from a confused LLM is
  # REJECTED as invalid_arguments rather than silently coerced to integer
  # 1234 -- which would defeat the type contract that this tool is supposed
  # to express to the model.
  class KillProcess < Base
    NAME        = "kill_process"
    DESCRIPTION = "Terminate a process on the operator's connected desktop by integer PID. " \
                  "Always classified as destructive."
    HUMAN_LABEL = "Kill process"

    SCHEMA = Dry::Schema.JSON do
      required(:pid).filled(:integer, gt?: 0)
    end

    private

    def policy_verdict(_args)
      CommandPolicy::Verdict.new(
        decision: :needs_confirm,
        reason: :destructive_tool,
        resolved_binary: nil
      )
    end

    def build_payload(args)
      { command: "terminal.killProcess", payload: { pid: args[:pid] } }
    end

    # kill_process has no binary/args/cwd -- just a pid. Render the confirmation
    # and tool cards as `$ kill <pid>` rather than the empty `$` the default
    # run_command-shaped display would produce.
    def confirmation_display(args)
      { command: "kill", args: [ args[:pid] ] }
    end

    # A failed kill is an error reply without a result.
    def parse_response(response)
      {
        killed: response[:error] ? false : response.dig(:result, :success),
        error:  response[:error]
      }.compact
    end
  end
end
