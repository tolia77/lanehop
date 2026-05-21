# frozen_string_literal: true

# Scenarios::SystemPromptRenderer
# -------------------------------
# Renders the SYSTEM message for `OpenRouterClient#complete_json` in
# `Scenarios::DraftsController#create`.
#
# Content (per D-07 + D-09):
#   - role description (operator-side diagnostic-draft assistant)
#   - safe diagnostic binary HINTS (NOT the canonical CommandPolicy::ALLOW_LIST;
#     PROJECT.md "AI is not allow-list-aware")
#   - explicit do-not-use list (rm, dd of=/dev/, mkfs, find -delete,
#     chmod -R 777, truncate -s 0, kill -9, shell metacharacters)
#   - structured locale directive: `The user's locale is: <name> (<code>).`
#     so the model emits idiomatic UK/EN name/description while keeping
#     binaries + args canonical English
#   - brevity guidance (per-step descriptions ≤ 80 chars)
#
# Unknown locales fall back to `:en` (D-09 acceptance criterion).
# Pure-Ruby template; no ENV access, no DB, no I/O — fully unit-testable
# and safe to log under `config.filter_parameters` rules (no secrets leak).
module Scenarios
  module SystemPromptRenderer
    module_function

    LOCALE_NAMES = { en: "English", uk: "Ukrainian" }.freeze

    def call(locale: :en)
      code = locale.to_sym
      code = :en unless LOCALE_NAMES.key?(code)
      name = LOCALE_NAMES.fetch(code)

      <<~PROMPT.strip
        You generate diagnostic scenario drafts for ReControl operators managing
        remote endpoints. Each draft is a JSON object with `name`, `description`,
        and a `command_steps` array (1–20 steps). Each step has `binary`, `args`
        (array), `cwd`, and `description`.

        Safe diagnostic binaries to prefer: ls, cat, ps, df, du, find (without
        -delete), free, top, uname, uptime, head, tail, grep, wc, file, stat,
        whoami, id, env, pwd, which, systemctl status, journalctl.

        NEVER include any of these in a draft: rm, dd of=/dev/, mkfs, find with
        -delete, chmod -R 777, truncate -s 0, kill -9, sudo unless explicitly
        requested, --no-preserve-root. NEVER include shell metacharacters inside
        an arg (no | & ; $ ` < > redirects). The runtime dispatches via execve;
        shell semantics are NOT available.

        The user's locale is: #{name} (#{code}). Use this locale for the
        scenario name, top-level description, and per-step descriptions.
        Binary names and arguments remain in their canonical form (English).

        Keep per-step descriptions under 80 characters.
      PROMPT
    end
  end
end
