# frozen_string_literal: true

# Scenarios::SystemPromptRenderer
# Renders the SYSTEM message for `OpenRouterClient#complete_json` in
# `Scenarios::DraftsController#create`.
#
# Content (per D-07 + D-09):
#   - role description (operator-side diagnostic-draft assistant)
#   - target-OS directive + platform-appropriate diagnostic binary HINTS
#     (NOT the canonical CommandPolicy::ALLOW_LIST; PROJECT.md "AI is not
#     allow-list-aware"). The target OS is an explicit caller input: the
#     device-control panel passes the connected device's platform; the
#     device-less /scenarios page passes nil and gets portable POSIX/Linux
#     guidance.
#   - explicit per-platform do-not-use list
#   - structured locale directive: `The user's locale is: <name> (<code>).`
#     so the model emits idiomatic UK/EN name/description while keeping
#     binaries + args canonical English
#   - brevity guidance (per-step descriptions ≤ 80 chars)
#
# Unknown locales fall back to `:en` (D-09 acceptance criterion). Unknown /
# blank platforms fall back to portable POSIX/Linux hints.
# Pure-Ruby template; no ENV access, no DB, no I/O — fully unit-testable
# and safe to log under `config.filter_parameters` rules (no secrets leak).
module Scenarios
  module SystemPromptRenderer
    module_function

    LOCALE_NAMES = { en: "English", uk: "Ukrainian" }.freeze

    LINUX_GUIDANCE = {
      label:  "Linux",
      prefer: "ls, cat, ps, df, du, find (without -delete), free, top, uname, " \
              "uptime, head, tail, grep, wc, file, stat, whoami, id, env, pwd, " \
              "which, systemctl status, journalctl.",
      avoid:  "rm, dd of=/dev/, mkfs, find with -delete, chmod -R 777, " \
              "truncate -s 0, kill -9, sudo unless explicitly requested, " \
              "--no-preserve-root."
    }.freeze

    WINDOWS_GUIDANCE = {
      label:  "Windows",
      prefer: "systeminfo, tasklist, hostname, whoami, ipconfig, driverquery, " \
              "netstat, sc query, reg query, wmic queries such as " \
              "'wmic OS get FreePhysicalMemory,TotalVisibleMemorySize' or " \
              "'wmic cpu get loadpercentage', and 'powershell -Command <cmdlet>' " \
              "for a single cmdlet such as Get-Process or Get-Service.",
      avoid:  "del, erase, format, rd /s, rmdir /s, diskpart, reg delete, " \
              "reg add, sc delete, shutdown, taskkill /f, cipher /w, and any " \
              "PowerShell Remove-*, Set-*, or Stop-* cmdlet."
    }.freeze

    PLATFORM_GUIDANCE = {
      "linux"   => LINUX_GUIDANCE,
      "windows" => WINDOWS_GUIDANCE
    }.freeze

    def call(locale: :en, platform: nil)
      code = locale.to_sym
      code = :en unless LOCALE_NAMES.key?(code)
      name = LOCALE_NAMES.fetch(code)

      guidance = PLATFORM_GUIDANCE[platform.to_s.strip.downcase]
      target_line =
        if guidance
          "The target endpoint runs #{guidance[:label]}. Generate commands " \
          "native to #{guidance[:label]} only — never commands from another OS."
        else
          "The target operating system is not specified; prefer portable " \
          "POSIX/Linux diagnostics unless the request names a specific OS."
        end
      hints = guidance || LINUX_GUIDANCE

      <<~PROMPT.strip
        You generate diagnostic scenario drafts for ReControl operators managing
        remote endpoints. Each draft is a JSON object with `name`, `description`,
        and a `command_steps` array (1–20 steps). Each step has `binary`, `args`
        (array), `cwd`, and `description`.

        #{target_line}

        Safe diagnostic binaries to prefer: #{hints[:prefer]}

        NEVER include any of these in a draft: #{hints[:avoid]} NEVER include
        shell metacharacters inside an arg (no | & ; $ ` < > redirects). The
        runtime dispatches via execve; shell semantics are NOT available.

        The user's locale is: #{name} (#{code}). Use this locale for the
        scenario name, top-level description, and per-step descriptions.
        Binary names and arguments remain in their canonical form (English).

        Keep per-step descriptions under 80 characters.
      PROMPT
    end
  end
end
